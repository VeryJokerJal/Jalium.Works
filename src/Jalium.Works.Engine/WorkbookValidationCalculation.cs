using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private const int MaximumValidationListValues = 32_767;
    private readonly Dictionary<(Guid SheetId, CellRange Range), WorksheetValidationList> _validationLists = [];
    private int _cachedValidationValues;

    internal static bool ValidValidationFormulas(WorksheetValidation rule)
    {
        try
        {
            if (rule.FirstFormula is { } first) _ = new FormulaParser(first[1..]).Parse();
            if (rule.SecondFormula is { } second) _ = new FormulaParser(second[1..]).Parse();
            return true;
        }
        catch (FormulaSyntaxException) { return false; }
    }

    /// <summary>Resolves the valid list values for the cell against the current workbook snapshot.</summary>
    public WorksheetValidationList GetValidationList(Guid sheetId, CellAddress address)
    {
        var sheet = ValidationSheet(sheetId, address);
        var rule = sheet.Validations.FirstOrDefault(item => item.Kind == WorksheetValidationKind.List && item.Range.Contains(address));
        if (rule is null) return new([]);
        lock (_gate)
        {
            EnsureSpillPlan();
            _remaining = EvaluationBudget;
            return ReadValidationList(sheet, address, rule);
        }
    }

    /// <summary>Checks a cell even if the rule suppresses editing alerts or the cell is empty.</summary>
    public WorksheetValidationIssue? ValidateCell(Guid sheetId, CellAddress address)
    {
        var sheet = ValidationSheet(sheetId, address);
        var rule = sheet.Validations.FirstOrDefault(item => item.Range.Contains(address));
        return rule is null ? null : ValidateCell(sheet, address, rule);
    }

    /// <summary>Finds invalid populated cells and calculated destinations in worksheet order.</summary>
    public WorksheetValidationAudit AuditValidation(Guid sheetId, CellRange? range = null, int maximumIssues = 1024,
        CancellationToken cancellationToken = default)
    {
        var sheet = ValidationSheet(sheetId, range?.Start ?? default);
        if (range?.End.IsValid == false) throw new ArgumentOutOfRangeException(nameof(range));
        if (maximumIssues is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(maximumIssues));
        if (sheet.Validations.IsEmpty) return new([], false);
        cancellationToken.ThrowIfCancellationRequested();
        CellAddress[] addresses;
        lock (_gate)
        {
            EnsureSpillPlan();
            addresses = sheet.Cells.Keys.Concat(CalculatedDestinations(sheetId))
                .Where(address => range?.Contains(address) != false).Distinct().Order().ToArray();
        }
        var issues = ImmutableArray.CreateBuilder<WorksheetValidationIssue>();
        foreach (var (address, rule) in WorksheetValidationRules.MatchingRules(sheet.Validations, addresses, cancellationToken))
        {
            if (ValidateCell(sheet, address, rule) is not { } issue) continue;
            if (issues.Count == maximumIssues) return new(issues.ToImmutable(), true);
            issues.Add(issue);
        }
        return new(issues.ToImmutable(), false);
    }

    internal WorksheetValidationIssue? ValidateCell(Worksheet sheet, CellAddress address, WorksheetValidation rule)
    {
        if (rule.Kind == WorksheetValidationKind.Any) return null;
        lock (_gate)
        {
            EnsureSpillPlan();
            _remaining = EvaluationBudget;
            var value = EvaluateCell(sheet, address);
            var failure = CheckValidation(sheet, address, rule, value);
            return failure.Accepted ? null : new(sheet.Id, address, rule.Id, rule.Alert, rule.ShowError, rule.ErrorTitle,
                rule.Error ?? "此值不符合单元格的数据验证条件。", failure.Error);
        }
    }

    private (bool Accepted, string? Error) CheckValidation(Worksheet sheet, CellAddress address, WorksheetValidation rule, FormulaValue value)
    {
        bool blank = IsValidationBlank(value);
        if (blank && rule.AllowBlank) return (true, null);
        if (rule.Kind == WorksheetValidationKind.Custom)
        {
            var result = EvaluateValidationFormula(sheet, address, rule.Range, rule.FirstFormula!);
            return (result.Kind is FormulaValueKind.Boolean or FormulaValueKind.Number && result.Number != 0,
                result.Kind == FormulaValueKind.Error ? result.Text : null);
        }
        if (blank || value.Kind == FormulaValueKind.Error) return (false, value.Kind == FormulaValueKind.Error ? value.Text : null);
        if (rule.Kind == WorksheetValidationKind.List)
        {
            var list = ReadValidationList(sheet, address, rule);
            string text = ValidationDisplay(value);
            return (list.CalculationError is null && list.Values.Any(choice =>
                string.Equals(ValidationDisplay(choice), text, StringComparison.OrdinalIgnoreCase)), list.CalculationError);
        }
        if (rule.Kind != WorksheetValidationKind.TextLength && value.Kind != FormulaValueKind.Number)
            return (false, null);
        double numeric = rule.Kind == WorksheetValidationKind.TextLength ? ValidationDisplay(value).EnumerateRunes().Count() : value.Number;
        if (!double.IsFinite(numeric) || rule.Kind == WorksheetValidationKind.Whole && Math.Truncate(numeric) != numeric ||
            rule.Kind == WorksheetValidationKind.Date && !WorkbookCalendar.IsDateSerial(numeric, DateSystem) ||
            rule.Kind == WorksheetValidationKind.Time && numeric is < 0 or >= 1)
            return (false, null);
        var first = rule.FirstFormula is { } minimum
            ? EvaluateValidationFormula(sheet, address, rule.Range, minimum) : FormulaValue.Numeric(rule.First!.Value);
        if (first.Kind != FormulaValueKind.Number) return (false, first.Text ?? "#VALUE!");
        double? second = rule.Second;
        if (rule.SecondFormula is { } maximum)
        {
            var upper = EvaluateValidationFormula(sheet, address, rule.Range, maximum);
            if (upper.Kind != FormulaValueKind.Number) return (false, upper.Text ?? "#VALUE!");
            second = upper.Number;
        }
        return (WorksheetNumberComparison.Matches(numeric, rule.Operator, first.Number, second), null);
    }

    private WorksheetValidationList ReadValidationList(Worksheet sheet, CellAddress address, WorksheetValidation rule)
    {
        if (rule.FirstFormula is not { } formula)
            return new([.. rule.Choices.Select(FormulaValue.String)]);
        try
        {
            var expression = ParseValidationFormula(formula, rule.Range, address);
            var context = new Evaluation(this, sheet, address);
            var reference = Function.ResolveArea(expression, context);
            if (reference.Area is not { } area) return new([], reference.Error.Text ?? "#REF!");
            if (!area.IsVector) return new([], "#VALUE!");
            var source = area.Sheet is null ? sheet : _names.GetValueOrDefault(area.Sheet);
            if (source is null) return new([], "#REF!");
            var key = (source.Id, area.Range);
            if (_validationLists.TryGetValue(key, out var cached)) return cached;
            var values = ImmutableArray.CreateBuilder<FormulaValue>();
            foreach (var value in RangeValues(source, area.Range))
            {
                if (IsValidationBlank(value)) continue;
                if (value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" } || values.Count >= MaximumValidationListValues)
                    return new([], "#LIMIT!");
                if (value.Kind != FormulaValueKind.Error) values.Add(value);
            }
            var result = new WorksheetValidationList(values.ToImmutable());
            if (_validationLists.Count < 128 && _cachedValidationValues + values.Count <= 100_000)
            {
                _validationLists.Add(key, result);
                _cachedValidationValues += values.Count;
            }
            return result;
        }
        catch (FormulaSyntaxException) { return new([], "#PARSE!"); }
    }

    private FormulaValue EvaluateValidationFormula(Worksheet sheet, CellAddress address, CellRange range, string formula)
    {
        try { return ParseValidationFormula(formula, range, address).Evaluate(new Evaluation(this, sheet, address)); }
        catch (FormulaSyntaxException) { return FormulaValue.Error("#PARSE!"); }
    }

    private static Expression ParseValidationFormula(string formula, CellRange range, CellAddress address) =>
        new FormulaParser(WorkbookReferences.Relocate(formula, address.Row - range.Top, address.Column - range.Left)[1..]).Parse();

    private Worksheet ValidationSheet(Guid sheetId, CellAddress address)
    {
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        return _sheets.TryGetValue(sheetId, out var sheet) ? sheet : throw new ArgumentException("找不到工作表。", nameof(sheetId));
    }

    private static bool IsValidationBlank(FormulaValue value) => value.Kind == FormulaValueKind.Blank ||
        value.Kind == FormulaValueKind.Text && string.IsNullOrEmpty(value.Text);

    private static string ValidationDisplay(FormulaValue value) => value.Display(culture: CultureInfo.InvariantCulture);
}
