using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>A literal replacement for one of a scenario's changing cells.</summary>
public sealed record WorksheetScenarioInput(CellAddress Address, FormulaValue Value)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? NativeNumberFormatId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Deleted { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Undone { get; init; }

    /// <summary>Parses a literal using the conventions of an Excel scenario value.</summary>
    public static FormulaValue Parse(string text, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0) return FormulaValue.Blank;
        if (bool.TryParse(text, out bool flag)) return FormulaValue.Boolean(flag);
        if (double.TryParse(text, NumberStyles.Float, culture ?? CultureInfo.InvariantCulture, out double number) &&
            double.IsFinite(number)) return FormulaValue.Numeric(number);
        if (WorkbookScenarios.IsError(text)) return FormulaValue.Error(text);
        return FormulaValue.String(text);
    }

    public string GetInputText(CultureInfo? culture = null) => Value.Kind == FormulaValueKind.Number
        ? Value.Number.ToString("R", culture ?? CultureInfo.InvariantCulture)
        : Value.Display();
}

/// <summary>A named set of literal values on one worksheet.</summary>
public sealed record WorksheetScenario(Guid Id, string Name, ImmutableArray<WorksheetScenarioInput> Inputs)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Comment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Author { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Locked { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Hidden { get; init; }
}

/// <summary>Worksheet-scoped scenarios and the selections remembered by the native workbook.</summary>
public sealed record WorksheetScenarioSet(ImmutableArray<WorksheetScenario> Items, Guid? CurrentId = null, Guid? ShownId = null)
{
    private readonly ImmutableArray<CellRange> _summaryRanges = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<CellRange> SummaryRanges
    {
        get => _summaryRanges;
        init => _summaryRanges = value.IsDefault ? [] : value;
    }
}

public sealed record SetWorksheetScenario(Guid SheetId, WorksheetScenario Scenario) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var book = WorksheetManagement.Workbook(document);
        int index = WorksheetManagement.Index(book, SheetId);
        var sheet = book.Sheets[index];
        ArgumentNullException.ThrowIfNull(Scenario);
        var state = sheet.ScenarioSet ?? new WorksheetScenarioSet([]);
        var old = state.Items.FirstOrDefault(scenario => scenario.Id == Scenario.Id);
        if (old is not null &&
            old == (Scenario with { Inputs = old.Inputs }) && old.Inputs.AsSpan().SequenceEqual(Scenario.Inputs.AsSpan()))
            return book;
        var items = old is null ? state.Items.Add(Scenario) : state.Items.Replace(old, Scenario);
        var sheets = book.Sheets.SetItem(index, sheet with { ScenarioSet = state with { Items = items, CurrentId = Scenario.Id } });
        WorkbookScenarios.Validate(sheets);
        var updated = book with { Sheets = sheets };
        WorkbookCellEdits.KeepStructuralBase(book, updated);
        return updated;
    }
}

public sealed record DeleteWorksheetScenario(Guid SheetId, Guid ScenarioId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var book = WorksheetManagement.Workbook(document);
        int index = WorksheetManagement.Index(book, SheetId);
        var sheet = book.Sheets[index];
        var state = sheet.ScenarioSet;
        var scenario = WorkbookScenarios.Find(sheet, ScenarioId);
        var updated = WorkbookScenarios.WithItems(state!, state!.Items.Remove(scenario));
        var result = book with { Sheets = book.Sheets.SetItem(index, sheet with { ScenarioSet = updated }) };
        WorkbookCellEdits.KeepStructuralBase(book, result);
        return result;
    }
}

/// <summary>Writes the scenario inputs and updates the last shown scenario as one edit.</summary>
public sealed record ApplyWorksheetScenario(Guid SheetId, Guid ScenarioId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var book = WorksheetManagement.Workbook(document);
        int index = WorksheetManagement.Index(book, SheetId);
        var sheet = book.Sheets[index];
        var scenario = WorkbookScenarios.Find(sheet, ScenarioId);
        var change = WorkbookScenarios.InputEdit(sheet, scenario);
        var edited = change.ApplyTo(book);
        var current = edited.Sheets[index];
        var state = current.ScenarioSet!;
        if (state.CurrentId == ScenarioId && state.ShownId == ScenarioId) return edited;
        var updated = edited with { Sheets = edited.Sheets.SetItem(index,
            current with { ScenarioSet = state with { CurrentId = ScenarioId, ShownId = ScenarioId } }) };
        if (ReferenceEquals(book, edited)) WorkbookCellEdits.KeepStructuralBase(book, updated);
        else WorkbookCellEdits.CarryForward(edited, updated);
        WorkbookStructureEdits.CarryForward(edited, updated);
        return updated;
    }
}

internal static class WorkbookScenarios
{
    internal const int MaximumInputs = 32;
    internal const int MaximumScenarios = 2048;
    internal const int MaximumInputLength = 255;

    internal static bool IsError(string value) => value is "#NULL!" or "#DIV/0!" or "#VALUE!" or "#REF!" or
        "#NAME?" or "#NUM!" or "#N/A" or "#GETTING_DATA" or "#SPILL!" or "#CALC!" or "#REFRESH!" or
        "#FIELD!" or "#BLOCKED!" or "#CONNECT!" or "#UNKNOWN!" or "#BUSY!" or "#LIMIT!" or "#PARSE!" or "#CYCLE!";

    internal static bool CanSee(Worksheet sheet, WorksheetScenario scenario) => sheet.Protection is null || !scenario.Hidden;

    internal static WorksheetScenario Find(Worksheet sheet, Guid id) =>
        sheet.ScenarioSet?.Items.FirstOrDefault(item => item.Id == id && CanSee(sheet, item))
        ?? throw new InvalidOperationException("找不到可访问的方案。");

    internal static SetCells InputEdit(Worksheet sheet, WorksheetScenario scenario)
    {
        var values = scenario.Inputs.Where(input => !input.Deleted).ToImmutableDictionary(input => input.Address,
            input => input.Value.ToCell(sheet.Cells.GetValueOrDefault(input.Address)?.Style));
        if (values.IsEmpty) throw new InvalidOperationException($"方案「{scenario.Name}」没有可用的输入格。");
        return new(sheet.Id, values);
    }

    internal static bool ValidDefinition(WorksheetScenario? scenario) =>
        scenario is { Id: var id, Name: { Length: > 0 and <= 255 }, Inputs.IsDefaultOrEmpty: false } &&
        id != Guid.Empty && !string.IsNullOrWhiteSpace(scenario.Name) && !scenario.Name.Any(char.IsControl) &&
        scenario.Comment is not { Length: > 255 } && scenario.Author is not { Length: > 255 } &&
        scenario.Inputs.Length <= MaximumInputs &&
        scenario.Inputs.All(input => input is { Address.IsValid: true } && ValidInput(input.Value)) &&
        scenario.Inputs.Where(input => !input.Deleted).Select(input => input.Address).Distinct().Count() ==
            scenario.Inputs.Count(input => !input.Deleted);

    private static bool ValidInput(FormulaValue value) => value.Kind switch
    {
        FormulaValueKind.Blank => value == FormulaValue.Blank,
        FormulaValueKind.Number => double.IsFinite(value.Number) && value.Text is null,
        FormulaValueKind.Boolean => value.Number is 0 or 1 && value.Text is null,
        FormulaValueKind.Text => value.Text is { Length: <= MaximumInputLength } && value.Number == 0,
        FormulaValueKind.Error => value.Text is { } error && IsError(error) && value.Number == 0,
        _ => false
    };

    internal static void Validate(ImmutableArray<Worksheet> sheets)
    {
        var ids = new HashSet<Guid>();
        foreach (var sheet in sheets)
        {
            if (sheet.ScenarioSet is not { } set) continue;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (sheet.IsChartSheet || set.Items.IsDefaultOrEmpty || set.Items.Length > MaximumScenarios ||
                set.SummaryRanges.Length > WorkbookScenarioAnalysis.MaximumResultCells ||
                set.SummaryRanges.Any(range => !WorksheetAdvancedFilters.ValidRange(range)) ||
                set.Items.Any(item => !ValidDefinition(item) || !ids.Add(item.Id) || !names.Add(item.Name)) ||
                ids.Count > MaximumScenarios ||
                set.CurrentId is { } selected && !set.Items.Any(scenario => scenario.Id == selected) ||
                set.ShownId is { } shown && !set.Items.Any(scenario => scenario.Id == shown))
                throw new InvalidDataException("工作表方案的名称、输入格或摘要范围无效。每个方案最多可包含 32 个输入格。");
        }
    }

    internal static WorksheetScenarioSet? WithItems(WorksheetScenarioSet old, ImmutableArray<WorksheetScenario> items) =>
        items.IsEmpty ? null : old with
        {
            Items = items,
            CurrentId = items.Any(scenario => scenario.Id == old.CurrentId) ? old.CurrentId : null,
            ShownId = items.Any(scenario => scenario.Id == old.ShownId) ? old.ShownId : null
        };

    internal static Worksheet Rebase(Worksheet sheet, WorksheetStructureChange change)
    {
        if (sheet.ScenarioSet is not { } state) return sheet;
        var items = ImmutableArray.CreateBuilder<WorksheetScenario>(state.Items.Length);
        foreach (var scenario in state.Items)
        {
            var inputs = ImmutableArray.CreateBuilder<WorksheetScenarioInput>(scenario.Inputs.Length);
            foreach (var input in scenario.Inputs)
            {
                if (input.Deleted || input.Undone) inputs.Add(input);
                else if (change.MoveCoordinate(change.Coordinate(input.Address)) is { } coordinate)
                    inputs.Add(input with { Address = change.At(input.Address, coordinate) });
            }
            if (inputs.Count != 0) items.Add(scenario.Inputs.AsSpan().SequenceEqual(inputs.ToArray()) ? scenario : scenario with { Inputs = inputs.ToImmutable() });
        }
        var ranges = ImmutableArray.CreateBuilder<CellRange>(state.SummaryRanges.Length);
        foreach (var range in state.SummaryRanges)
        {
            if (change.MoveRange(change.Coordinate(range.Start), change.Coordinate(range.End)) is { } moved)
                ranges.Add(new(change.At(range.Start, moved.First), change.At(range.End, moved.Last)));
        }
        if (state.Items.AsSpan().SequenceEqual(items.ToArray()) && state.SummaryRanges.AsSpan().SequenceEqual(ranges.ToArray()))
            return sheet;
        var updated = WithItems(state, items.ToImmutable());
        return sheet with { ScenarioSet = updated is null ? null : updated with { SummaryRanges = ranges.ToImmutable() } };
    }

    internal static Worksheet MoveInputs(Worksheet sheet, WorksheetRangeTranslation move)
    {
        if (sheet.Id != move.SourceId || sheet.ScenarioSet is not { } state) return sheet;
        var items = ImmutableArray.CreateBuilder<WorksheetScenario>(state.Items.Length);
        foreach (var scenario in state.Items)
        {
            var moved = scenario.Inputs.Where(Moves).ToArray();
            if (moved.Length == 0)
            {
                items.Add(scenario);
                continue;
            }
            var destinations = move.SameSheet ? moved.Select(input => move.AtDestination(input.Address)).ToHashSet() : [];
            var inputs = ImmutableArray.CreateBuilder<WorksheetScenarioInput>(scenario.Inputs.Length);
            foreach (var input in scenario.Inputs)
            {
                if (Moves(input))
                {
                    if (move.SameSheet) inputs.Add(input with { Address = move.AtDestination(input.Address) });
                }
                else if (input.Deleted || !destinations.Contains(input.Address)) inputs.Add(input);
            }
            if (inputs.Count != 0) items.Add(scenario with { Inputs = inputs.ToImmutable() });
        }
        var ranges = state.SummaryRanges.SelectMany(MoveRange).Distinct()
            .Take(WorkbookScenarioAnalysis.MaximumResultCells + 1).ToImmutableArray();
        if (ranges.Length > WorkbookScenarioAnalysis.MaximumResultCells) ranges = [];
        var movedItems = items.ToImmutable();
        if (state.Items.AsSpan().SequenceEqual(movedItems.AsSpan()) && state.SummaryRanges.AsSpan().SequenceEqual(ranges.AsSpan()))
            return sheet;
        var updated = WithItems(state, movedItems);
        return sheet with { ScenarioSet = updated is null ? null : updated with { SummaryRanges = ranges } };

        bool Moves(WorksheetScenarioInput input) => !input.Deleted && !input.Undone && move.Source.Contains(input.Address);

        IEnumerable<CellRange> MoveRange(CellRange range)
        {
            foreach (var remaining in CopyWorksheetConditionalFormats.Except(range, move.Source)) yield return remaining;
            if (move.SameSheet && CopyWorksheetConditionalFormats.Intersection(range, move.Source) is { } translated)
                yield return move.AtDestination(translated);
        }
    }

    internal static void ReportMaterialization(WorkbookDocument workbook, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (workbook.Sheets.Any(sheet => sheet.ScenarioSet is not null))
            notices.Add(new("XLS-SCENARIO-FORMAT", "方案", CompatibilityImpact.PotentialLoss,
                "当前格式保存工作表数值，但无法保存命名方案。请使用 XLSX 或 JWORK 保留方案。"));
    }
}
