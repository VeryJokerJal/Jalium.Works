using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public enum WorksheetValidationKind { Whole, Decimal, TextLength, List, Date, Time }
public enum WorksheetValidationOperator { Between, NotBetween, Equal, NotEqual, Greater, GreaterOrEqual, Less, LessOrEqual }
public enum WorksheetValidationAlert { Stop, Warning, Information }

public sealed record WorksheetValidation(Guid Id, CellRange Range, WorksheetValidationKind Kind,
    WorksheetValidationOperator Operator = WorksheetValidationOperator.Between, double? First = null, double? Second = null)
{
    public ImmutableArray<string> Choices { get; init; } = [];
    public bool AllowBlank { get; init; } = true;
    public WorksheetValidationAlert Alert { get; init; } = WorksheetValidationAlert.Stop;
    public bool ShowError { get; init; } = true;
    public bool ShowPrompt { get; init; }
    public bool ShowDropDown { get; init; } = true;
    public string? PromptTitle { get; init; }
    public string? Prompt { get; init; }
    public string? ErrorTitle { get; init; }
    public string? Error { get; init; }
}

public sealed class WorksheetValidationException(CellAddress address, Guid ruleId, string message)
    : InvalidOperationException($"{address} · {message}")
{
    public CellAddress Address { get; } = address;
    public Guid RuleId { get; } = ruleId;
}

public sealed record SetWorksheetValidation(Guid SheetId, WorksheetValidation Rule) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Rule is null ? [SheetId] : [SheetId, Rule.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        ArgumentNullException.ThrowIfNull(Rule);
        int index = DocumentValidation.IndexOf(workbook.Sheets, item => item.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var existing = sheet.Validations.FirstOrDefault(rule => rule.Id == Rule.Id);
        if (existing == Rule) return workbook;
        var rules = existing is null ? sheet.Validations.Add(Rule) : sheet.Validations.Replace(existing, Rule);
        WorksheetValidationRules.Validate(rules);
        return workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { Validations = rules }) };
    }
}

public sealed record DeleteWorksheetValidation(Guid SheetId, Guid RuleId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, RuleId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, item => item.Id == SheetId);
        var sheet = workbook.Sheets[index];
        int position = DocumentValidation.IndexOf(sheet.Validations, rule => rule.Id == RuleId);
        return workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { Validations = sheet.Validations.RemoveAt(position) }) };
    }
}

internal static class WorksheetValidationRules
{
    internal const int MaximumRules = 2048;

    internal static bool Valid(WorksheetValidation rule)
    {
        if (rule.Id == Guid.Empty || !rule.Range.Start.IsValid || !rule.Range.End.IsValid || !Enum.IsDefined(rule.Kind) ||
            !Enum.IsDefined(rule.Alert) || !Enum.IsDefined(rule.Operator) || rule.PromptTitle?.Length > 32 || rule.ErrorTitle?.Length > 32 ||
            rule.Prompt?.Length > 255 || rule.Error?.Length > 225 || rule.Choices.IsDefault)
            return false;
        if (rule.Kind == WorksheetValidationKind.List)
            return rule.Operator == WorksheetValidationOperator.Between && rule.First is null && rule.Second is null && !rule.Choices.IsEmpty &&
                rule.Choices.All(choice => !string.IsNullOrEmpty(choice) && !choice.Any(character => character is ',' or '"' or '\r' or '\n')) &&
                rule.Choices.Sum(choice => choice.Length + 1L) <= 256;
        if (!rule.Choices.IsEmpty || !Finite(rule.First, rule.Kind)) return false;
        return rule.Operator is WorksheetValidationOperator.Between or WorksheetValidationOperator.NotBetween
            ? Finite(rule.Second, rule.Kind) && rule.First <= rule.Second
            : rule.Second is null;
    }

    private static bool Finite(double? number, WorksheetValidationKind kind)
    {
        if (number is not { } value || !double.IsFinite(value)) return false;
        return kind switch
        {
            WorksheetValidationKind.Whole => value == Math.Truncate(value),
            WorksheetValidationKind.TextLength => value >= 0 && value == Math.Truncate(value),
            WorksheetValidationKind.Date => WorkbookCalendar.IsDateSerial(value, WorkbookDateSystem.Excel1900),
            WorksheetValidationKind.Time => value is >= 0 and < 1,
            _ => true
        };
    }

    internal static void Validate(ImmutableArray<WorksheetValidation> rules)
    {
        if (rules.IsDefault || rules.Length > MaximumRules)
            throw new InvalidDataException("数据验证规则超出数量预算。");
        var ids = new HashSet<Guid>();
        for (int index = 0; index < rules.Length; index++)
        {
            var rule = rules[index];
            if (rule is null || !Valid(rule) || !ids.Add(rule.Id))
                throw new InvalidDataException("数据验证范围、条件或提示无效。");
            for (int earlier = 0; earlier < index; earlier++)
                if (rule.Range.Intersects(rules[earlier].Range))
                    throw new InvalidDataException("此区域已有数据验证。请选择现有规则进行修改。");
        }
    }

    internal static void CheckEdits(WorkbookDocument candidate, Worksheet prior, ImmutableDictionary<CellAddress, Cell?> changes)
    {
        if (prior.Validations.IsEmpty || !prior.Validations.Any(rule => rule.ShowError && rule.Alert == WorksheetValidationAlert.Stop))
            return;
        WorkbookCalculation? calculation = null;
        foreach (var (address, cell) in changes)
        {
            var previous = prior.Cells.GetValueOrDefault(address);
            if (!Cell.ContentChanged(previous, cell)) continue;
            var rule = prior.Validations.FirstOrDefault(item => item.Range.Contains(address));
            if (rule is not { ShowError: true, Alert: WorksheetValidationAlert.Stop }) continue;
            var value = cell is { IsFormula: true }
                ? (calculation ??= new WorkbookCalculation(candidate)).Value(prior.Id, address)
                : cell is null ? FormulaValue.Blank : FormulaValue.FromCell(cell);
            if (!Accepts(rule, value, candidate.DateSystem))
                throw new WorksheetValidationException(address, rule.Id, rule.Error ?? "此值不符合单元格的数据验证条件。");
        }
    }

    private static bool Accepts(WorksheetValidation rule, FormulaValue value, WorkbookDateSystem dateSystem)
    {
        if (value.Kind == FormulaValueKind.Blank || value.Kind == FormulaValueKind.Text && string.IsNullOrEmpty(value.Text))
            return rule.AllowBlank;
        if (value.Kind == FormulaValueKind.Error) return false;
        if (rule.Kind == WorksheetValidationKind.List)
            return rule.Choices.Contains(value.Display(culture: CultureInfo.InvariantCulture), StringComparer.OrdinalIgnoreCase);
        if (rule.Kind != WorksheetValidationKind.TextLength && value.Kind != FormulaValueKind.Number)
            return false;
        double numeric = rule.Kind == WorksheetValidationKind.TextLength
            ? value.Display(culture: CultureInfo.InvariantCulture).EnumerateRunes().Count() : value.Number;
        if (!double.IsFinite(numeric) || rule.Kind == WorksheetValidationKind.Whole && Math.Truncate(numeric) != numeric) return false;
        if (rule.Kind == WorksheetValidationKind.Date && !WorkbookCalendar.IsDateSerial(numeric, dateSystem) ||
            rule.Kind == WorksheetValidationKind.Time && numeric is < 0 or >= 1)
            return false;
        return WorksheetNumberComparison.Matches(numeric, rule.Operator, rule.First!.Value, rule.Second);
    }
}

internal static class WorksheetNumberComparison
{
    internal static bool Matches(double numeric, WorksheetValidationOperator comparison, double first, double? second)
        => comparison switch
        {
            WorksheetValidationOperator.Between => numeric >= first && numeric <= second,
            WorksheetValidationOperator.NotBetween => numeric < first || numeric > second,
            WorksheetValidationOperator.Equal => numeric == first,
            WorksheetValidationOperator.NotEqual => numeric != first,
            WorksheetValidationOperator.Greater => numeric > first,
            WorksheetValidationOperator.GreaterOrEqual => numeric >= first,
            WorksheetValidationOperator.Less => numeric < first,
            WorksheetValidationOperator.LessOrEqual => numeric <= first,
            _ => false
        };
}
