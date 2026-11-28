using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorksheetValidationKind { Whole, Decimal, TextLength, List, Date, Time, Custom, Any }
public enum WorksheetValidationOperator { Between, NotBetween, Equal, NotEqual, Greater, GreaterOrEqual, Less, LessOrEqual }
public enum WorksheetValidationAlert { Stop, Warning, Information }

public sealed record WorksheetValidation(Guid Id, CellRange Range, WorksheetValidationKind Kind,
    WorksheetValidationOperator Operator = WorksheetValidationOperator.Between, double? First = null, double? Second = null)
{
    public ImmutableArray<string> Choices { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FirstFormula { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecondFormula { get; init; }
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
    public Guid? SheetId { get; init; }
}

public sealed record WorksheetValidationIssue(Guid SheetId, CellAddress Address, Guid RuleId, WorksheetValidationAlert Alert,
    bool ShowError, string? Title, string Message, string? CalculationError);

public sealed record WorksheetValidationAudit(ImmutableArray<WorksheetValidationIssue> Issues, bool HasMore);

public sealed record WorksheetValidationList(ImmutableArray<FormulaValue> Values, string? CalculationError = null);

public sealed record SetWorksheetValidation(Guid SheetId, WorksheetValidation Rule) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Rule is null ? [SheetId] : [SheetId, Rule.Id];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        ArgumentNullException.ThrowIfNull(Rule);
        if (!WorksheetValidationRules.Valid(Rule) || !WorkbookCalculation.ValidValidationFormulas(Rule))
            throw new ArgumentException("数据验证范围、公式或提示无效。", nameof(Rule));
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
            return rule.Operator == WorksheetValidationOperator.Between && rule.First is null && rule.Second is null && rule.SecondFormula is null &&
                (rule.FirstFormula is not null ? rule.Choices.IsEmpty && Formula(rule.FirstFormula) :
                    !rule.Choices.IsEmpty && rule.Choices.All(choice => !string.IsNullOrEmpty(choice) &&
                        !choice.Any(character => character is ',' or '"' or '\r' or '\n')) && rule.Choices.Sum(choice => choice.Length + 1L) <= 256);
        if (!rule.Choices.IsEmpty) return false;
        if (rule.Kind is WorksheetValidationKind.Custom or WorksheetValidationKind.Any)
            return rule.Operator == WorksheetValidationOperator.Between && rule.First is null && rule.Second is null && rule.SecondFormula is null &&
                (rule.Kind == WorksheetValidationKind.Custom ? Formula(rule.FirstFormula) : rule.FirstFormula is null);
        if (!Bound(rule.First, rule.FirstFormula, rule.Kind)) return false;
        return rule.Operator is WorksheetValidationOperator.Between or WorksheetValidationOperator.NotBetween
            ? Bound(rule.Second, rule.SecondFormula, rule.Kind) && (rule.First is null || rule.Second is null || rule.First <= rule.Second)
            : rule.Second is null && rule.SecondFormula is null;
    }

    private static bool Formula(string? formula) => formula is { Length: >= 2 and <= 8193 } && formula[0] == '=' &&
        !string.IsNullOrWhiteSpace(formula[1..]) && !formula.Contains('\0');

    private static bool Bound(double? number, string? formula, WorksheetValidationKind kind) =>
        formula is null ? Finite(number, kind) : number is null && Formula(formula);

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

    internal static WorksheetValidation Rewrite(WorksheetValidation rule, Func<string, string> rewrite)
    {
        string? first = rule.FirstFormula is { } firstFormula ? rewrite(firstFormula) : null;
        string? second = rule.SecondFormula is { } secondFormula ? rewrite(secondFormula) : null;
        return first == rule.FirstFormula && second == rule.SecondFormula ? rule : rule with { FirstFormula = first, SecondFormula = second };
    }

    internal static ImmutableArray<WorksheetValidationIssue> Preview(WorkbookDocument source, DocumentEdit edit)
    {
        var issues = new List<WorksheetValidationIssue>();
        Apply(source, edit);
        return [.. issues.OrderBy(issue => issue.SheetId).ThenBy(issue => issue.Address)];

        WorkbookDocument Apply(WorkbookDocument workbook, DocumentEdit pending)
        {
            if (pending is SetCells cells) return cells.ApplyTo(workbook, issues);
            if (pending is SetWorkbookCells group) return SetCells.ApplyAll(workbook, group.Sheets, issues);
            if (pending is AutoFillWorksheetRange fill) return fill.ApplyTo(workbook, issues);
            if (pending is MoveWorksheetRange move) return move.ApplyTo(workbook, issues);
            if (pending is EditBatch batch)
            {
                foreach (var item in batch.Edits) workbook = Apply(workbook, item);
                return workbook;
            }
            return (WorkbookDocument)pending.ApplyChecked(workbook);
        }
    }

    internal static void CheckEdits(WorkbookDocument candidate, Worksheet prior, ImmutableDictionary<CellAddress, Cell?> changes,
        ICollection<WorksheetValidationIssue>? preview = null)
    {
        WorkbookCalculation? calculation = null;
        CheckEdits(candidate, prior, changes, preview, ref calculation);
    }

    internal static void CheckEdits(WorkbookDocument candidate, Worksheet prior, ImmutableDictionary<CellAddress, Cell?> changes,
        ICollection<WorksheetValidationIssue>? preview, ref WorkbookCalculation? calculation)
    {
        if (prior.Validations.IsEmpty || !prior.Validations.Any(rule => rule.ShowError &&
                (rule.Alert == WorksheetValidationAlert.Stop || preview is not null))) return;
        var target = candidate.Sheets.First(sheet => sheet.Id == prior.Id);
        foreach (var (address, rule) in MatchingRules(target.Validations, changes.Keys.Order()))
        {
            var previous = prior.Cells.GetValueOrDefault(address);
            if (!Cell.ContentChanged(previous, changes[address]) || !rule.ShowError ||
                rule.Alert != WorksheetValidationAlert.Stop && preview is null) continue;
            var issue = (calculation ??= new WorkbookCalculation(candidate)).ValidateCell(target, address, rule);
            if (issue is null) continue;
            if (preview is not null) preview.Add(issue);
            else
                throw new WorksheetValidationException(address, rule.Id,
                    issue.CalculationError is { } error ? $"{issue.Message}（{error}）" : issue.Message) { SheetId = target.Id };
        }
    }

    internal static IEnumerable<(CellAddress Address, WorksheetValidation Rule)> MatchingRules(ImmutableArray<WorksheetValidation> rules,
        IEnumerable<CellAddress> orderedAddresses, CancellationToken token = default)
    {
        var startOrder = rules.OrderBy(rule => rule.Range.Top).ToArray();
        var active = new List<WorksheetValidation>();
        int next = 0, firstToExpire = -1;
        foreach (var address in orderedAddresses)
        {
            token.ThrowIfCancellationRequested();
            if (address.Row > firstToExpire || next < startOrder.Length && startOrder[next].Range.Top <= address.Row)
            {
                active.RemoveAll(rule => rule.Range.Bottom < address.Row);
                while (next < startOrder.Length && startOrder[next].Range.Top <= address.Row)
                {
                    var rule = startOrder[next++];
                    if (rule.Range.Bottom >= address.Row) active.Add(rule);
                }
                active.Sort((left, right) => left.Range.Left.CompareTo(right.Range.Left));
                firstToExpire = active.Count == 0 ? int.MaxValue : active.Min(rule => rule.Range.Bottom);
            }
            int low = 0, high = active.Count - 1;
            while (low <= high)
            {
                int middle = low + (high - low) / 2;
                var rule = active[middle];
                if (address.Column < rule.Range.Left) high = middle - 1;
                else if (address.Column > rule.Range.Right) low = middle + 1;
                else { yield return (address, rule); break; }
            }
        }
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
