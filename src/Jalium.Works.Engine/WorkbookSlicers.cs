using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorkbookSlicerKind { Members, Timeline }
public enum WorkbookSlicerTargetKind { PivotTable, Table }
public enum WorkbookTimelineUnit { Year, Quarter, Month, Day }

/// <summary>A report or table whose rows are filtered by a slicer.</summary>
public sealed record WorkbookSlicerConnection(Guid SheetId, Guid TableId, WorkbookSlicerTargetKind Kind);

/// <summary>Inclusive calendar dates in the workbook's date system.</summary>
public sealed record WorkbookTimelineRange(DateOnly Start, DateOnly End);

/// <summary>A placed view of a workbook filter. Multiple views can share one selection.</summary>
public sealed record WorksheetSlicerView(Guid Id, Guid SheetId, string Name, string Caption, WorksheetChartAnchor Anchor)
{
    public string? Style { get; init; }
    public int Columns { get; init; } = 1;
    public bool ShowHeader { get; init; } = true;
    public WorkbookTimelineUnit Unit { get; init; } = WorkbookTimelineUnit.Month;
}

/// <summary>A worksheet-source slicer or timeline and its report connections.</summary>
public sealed record WorkbookSlicer(Guid Id, string Name, string Field, WorkbookSlicerKind Kind,
    ImmutableArray<WorkbookSlicerConnection> Connections)
{
    /// <summary>An empty array includes all members.</summary>
    public ImmutableArray<FormulaValue> SelectedItems { get; init; } = [];
    public WorkbookTimelineRange? DateRange { get; init; }
    public ImmutableArray<WorksheetSlicerView> Views { get; init; } = [];
    [JsonIgnore]
    public bool IsFiltered => !SelectedItems.IsEmpty || DateRange is not null;
}

public sealed record WorkbookSlicerItem(FormulaValue Value, bool IsSelected, bool HasData);
public sealed record WorkbookSlicerState(WorkbookSlicer Slicer, ImmutableArray<WorkbookSlicerItem> Items,
    WorkbookTimelineRange? AvailableDates);

internal sealed record WorkbookSlicerCriterion(string Field, ImmutableArray<FormulaValue> Items, WorkbookTimelineRange? Dates);

/// <summary>Creates, changes or removes a slicer and updates its connected reports in one edit.</summary>
public sealed record SetWorkbookSlicer(Guid Id, WorkbookSlicer? Slicer) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Slicer is null ? [Id] :
        [Id, .. Slicer.Views.Select(view => view.SheetId), .. Slicer.Connections.SelectMany(link => new[] { link.SheetId, link.TableId })];

    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? WorkbookSlicers.Set(workbook, Id, Slicer) : throw new InvalidOperationException("当前文档不是工作簿。");
}

public static partial class WorkbookSlicers
{
    internal const int MaximumSlicers = 64;
    internal const int MaximumViews = 128;
    internal const int MaximumMembers = 50_000;
    private static readonly WorkbookPivots.MemberComparer MemberEquality = new();

    internal sealed record SlicerTarget(WorkbookSlicerConnection Connection, Worksheet Sheet, WorkbookPivotTable? Pivot, WorkbookTable? Table);

    internal static SlicerTarget? Resolve(WorkbookDocument workbook, WorkbookSlicerConnection link)
    {
        if (workbook.Sheets.FirstOrDefault(sheet => sheet.Id == link.SheetId && !sheet.IsChartSheet) is not { } sheet) return null;
        if (link.Kind == WorkbookSlicerTargetKind.PivotTable)
            return sheet.PivotTables.FirstOrDefault(item => item.Definition.Id == link.TableId) is { } pivot
                ? new(link, sheet, pivot, null) : null;
        return link.Kind == WorkbookSlicerTargetKind.Table && sheet.Tables.FirstOrDefault(item => item.Id == link.TableId) is { } table
            ? new(link, sheet, null, table) : null;
    }

    internal static IEnumerable<SlicerTarget> Targets(WorkbookDocument workbook) =>
        workbook.Sheets.Where(sheet => !sheet.IsChartSheet).SelectMany(sheet =>
            sheet.PivotTables.Select(pivot => new SlicerTarget(new(sheet.Id, pivot.Definition.Id, WorkbookSlicerTargetKind.PivotTable), sheet, pivot, null))
                .Concat(sheet.Tables.Select(table => new SlicerTarget(new(sheet.Id, table.Id, WorkbookSlicerTargetKind.Table), sheet, null, table))));

    public static ImmutableArray<string> SourceFields(WorkbookDocument workbook, WorkbookSlicerConnection target, WorkbookSlicerKind kind)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        if (Resolve(workbook, target) is not { } resolved) throw new WorksheetPivotException("找不到切片器连接的报表或表格。");
        return SourceFields(resolved, kind);
    }

    internal static ImmutableArray<string> SourceFields(SlicerTarget target, WorkbookSlicerKind kind)
    {
        if (target.Pivot is { } pivot)
        {
            if (kind == WorkbookSlicerKind.Timeline) return [.. pivot.Cache.DateFields.Select(index => pivot.Cache.Fields[index])];
            return [.. pivot.Cache.Fields.Concat(pivot.Definition.DateGroups.Where(group => !group.InSourceField).Select(group => group.Name))];
        }
        var table = target.Table!;
        if (kind == WorkbookSlicerKind.Members) return [.. table.Columns.Select(column => column.Title)];
        var dateColumns = target.Sheet.Cells.Where(pair => pair.Key.Row >= table.FirstDataRow && pair.Key.Row <= table.LastDataRow &&
            pair.Key.Column >= table.Range.Left && pair.Key.Column <= table.Range.Right &&
            WorksheetNumberFormatting.UsesCalendarDate(FormulaValue.FromCell(pair.Value), pair.Value.Style))
            .Select(pair => pair.Key.Column - table.Range.Left).Distinct().Order();
        return [.. dateColumns.Select(index => table.Columns[index].Title)];
    }

    internal static int FieldIndex(ImmutableArray<string> fields, string field) => fields.IndexOf(field, StringComparer.OrdinalIgnoreCase);

    public static ImmutableArray<WorkbookSlicerConnection> CompatibleConnections(WorkbookDocument workbook, WorkbookSlicerConnection target,
        string field, WorkbookSlicerKind kind)
    {
        if (Resolve(workbook, target) is not { } source) return [];
        return [.. Targets(workbook).Where(candidate => CanConnect(source, candidate) &&
            FieldIndex(SourceFields(candidate, kind), field) >= 0).Select(candidate => candidate.Connection)];
    }

    private static bool CanConnect(SlicerTarget left, SlicerTarget right)
    {
        if (left.Pivot is { } first && right.Pivot is { } second) return first.Definition.Source == second.Definition.Source;
        if (left.Table is not null && right.Table is not null) return true;
        var pivot = left.Pivot ?? right.Pivot!;
        var tableTarget = left.Table is not null ? left : right;
        return pivot.Definition.Source.SheetId == tableTarget.Sheet.Id &&
            pivot.Definition.Source.Range == tableTarget.Table!.FilterRange;
    }

    internal static ImmutableArray<WorkbookSlicerCriterion> Criteria(WorkbookDocument workbook, WorkbookSlicerConnection link, Guid? except = null) =>
        [.. workbook.Slicers.Where(slicer => slicer.Id != except && slicer.IsFiltered && slicer.Connections.Contains(link))
            .Select(slicer => new WorkbookSlicerCriterion(slicer.Field, slicer.SelectedItems, slicer.DateRange))];

    internal static bool Equal(ImmutableArray<WorkbookSlicerCriterion> left, ImmutableArray<WorkbookSlicerCriterion> right) =>
        left.Length == right.Length && left.Zip(right).All(pair => SameField(pair.First.Field, pair.Second.Field) &&
            pair.First.Dates == pair.Second.Dates && pair.First.Items.SequenceEqual(pair.Second.Items, MemberEquality));

    internal static bool SameField(string left, string right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);

    internal static Func<FormulaValue, bool> Compile(WorkbookSlicerCriterion criterion, WorkbookDateSystem system)
    {
        if (criterion.Dates is { } range)
            return value => CalendarDate(value, system) is { } day && day >= range.Start && day <= range.End;
        var accepted = criterion.Items.ToHashSet(MemberEquality);
        return accepted.Contains;
    }

    internal static DateOnly? CalendarDate(FormulaValue value, WorkbookDateSystem system) =>
        value.Kind == FormulaValueKind.Number && WorkbookPivots.TryPivotDate(value.Number, system, out var date)
            ? DateOnly.FromDateTime(date) : null;

    internal static void Validate(WorkbookDocument workbook)
    {
        if (workbook.Slicers.IsDefault || workbook.Slicers.Length > MaximumSlicers)
            throw new InvalidDataException("切片器数量超出工作簿预算。");
        if (workbook.Slicers.IsEmpty) return;
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var viewIds = new HashSet<Guid>();
        var viewNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int viewCount = 0;
        foreach (var slicer in workbook.Slicers)
        {
            if (slicer is null || slicer.Id == Guid.Empty || !ids.Add(slicer.Id) || !ValidLabel(slicer.Name) || !names.Add(slicer.Name) ||
                !ValidLabel(slicer.Field) || !Enum.IsDefined(slicer.Kind) || slicer.Connections.IsDefaultOrEmpty ||
                slicer.Connections.Distinct().Count() != slicer.Connections.Length || slicer.SelectedItems.IsDefault || slicer.Views.IsDefault ||
                slicer.SelectedItems.Length > MaximumMembers || slicer.SelectedItems.Distinct(MemberEquality).Count() != slicer.SelectedItems.Length ||
                slicer.SelectedItems.Any(item => !ValidMember(item)) ||
                slicer.Kind == WorkbookSlicerKind.Members && slicer.DateRange is not null ||
                slicer.Kind == WorkbookSlicerKind.Timeline && (!slicer.SelectedItems.IsEmpty ||
                    slicer.DateRange is { } range && range.Start > range.End))
                throw new InvalidDataException("切片器的名称、字段或选择无效。");
            var targets = slicer.Connections.Select(link => link is null ? null : Resolve(workbook, link)).ToArray();
            if (targets.Any(target => target is null || FieldIndex(SourceFields(target, slicer.Kind), slicer.Field) < 0))
                throw new InvalidDataException("切片器连接的报表中找不到所选字段。");
            var pivotSource = targets.FirstOrDefault(target => target!.Pivot is not null);
            if (pivotSource is not null && targets.Any(target => !CanConnect(pivotSource, target!)))
                throw new InvalidDataException("连接的透视表需要使用相同的源区域。");
            foreach (var view in slicer.Views)
            {
                if (++viewCount > MaximumViews || view is null || view.Id == Guid.Empty || !viewIds.Add(view.Id) ||
                    !ValidLabel(view.Name) || !viewNames.Add(view.Name) || !ValidLabel(view.Caption) ||
                    !workbook.Sheets.Any(sheet => sheet.Id == view.SheetId && !sheet.IsChartSheet) ||
                    !WorkbookCharts.ValidAnchor(view.Anchor) || view.Style is { } style && !ValidLabel(style) ||
                    view.Columns is < 1 or > 12 || !Enum.IsDefined(view.Unit))
                    throw new InvalidDataException("切片器的工作表位置或显示样式无效。");
            }
        }
    }

    internal static bool ValidLabel(string? text) => text is { Length: > 0 and <= 255 } && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl);

    private static bool ValidMember(FormulaValue item) => item.Kind switch
    {
        FormulaValueKind.Number => double.IsFinite(item.Number) && item.Text is null,
        FormulaValueKind.Text or FormulaValueKind.Error => item.Text is { Length: <= 32_767 } && item.Number == 0,
        FormulaValueKind.Boolean => item.Number is 0 or 1 && item.Text is null,
        FormulaValueKind.Blank => item == FormulaValue.Blank,
        _ => false
    };
}
