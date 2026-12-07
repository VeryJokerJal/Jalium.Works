using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorkbookPivotAggregate { Sum, Count, Average }

public sealed record WorkbookPivotSource(Guid SheetId, CellRange Range);

/// <summary>The calculation shown for a pivot value field after aggregation.</summary>
public enum WorkbookPivotValueDisplay
{
    Normal,
    PercentOfGrandTotal,
    PercentOfRowTotal,
    PercentOfColumnTotal,
    PercentOfParentRowTotal,
    PercentOfParentColumnTotal,
    PercentOfParentTotal
}

public sealed record WorkbookPivotMeasure(int Field, WorkbookPivotAggregate Aggregate, string? Caption = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorkbookPivotValueDisplay ValueDisplay { get; init; }

    /// <summary>The source field on the row or column axis for <see cref="WorkbookPivotValueDisplay.PercentOfParentTotal"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BaseField { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NumberFormatCode { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BuiltInNumberFormatId { get; init; }

    internal bool IsPercentage => ValueDisplay != WorkbookPivotValueDisplay.Normal;

    internal bool HasValueNumberFormat => IsPercentage || NumberFormatCode is not null || BuiltInNumberFormatId is not null;

    internal WorkbookPivotMeasure ShowValuesAs(WorkbookPivotValueDisplay display, int? baseField)
    {
        bool keepFormat = IsPercentage == (display != WorkbookPivotValueDisplay.Normal);
        return this with
        {
            ValueDisplay = display, BaseField = baseField,
            NumberFormatCode = keepFormat ? NumberFormatCode : null,
            BuiltInNumberFormatId = keepFormat ? BuiltInNumberFormatId : null
        };
    }

    internal CellStyle ValueNumberStyle() => new(NumberFormat: BuiltInNumberFormatId switch
    {
        4 => CellNumberFormat.Decimal,
        7 => CellNumberFormat.Currency,
        10 => CellNumberFormat.Percent,
        { } id => WorksheetNumberFormatting.Category(WorksheetNumberFormatting.BuiltInCode(id)),
        _ => NumberFormatCode is { } code ? WorksheetNumberFormatting.Category(code) :
            IsPercentage ? CellNumberFormat.Percent : CellNumberFormat.General
    })
    {
        NumberFormatCode = NumberFormatCode, BuiltInNumberFormatId = BuiltInNumberFormatId
    };
}

public sealed record WorkbookPivotFilter(int Field, FormulaValue Member)
{
    /// <summary>Includes every cached member. Member is blank while the page is unfiltered.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllMembers { get; init; }
}
public sealed record WorkbookPivotDefinition(Guid Id, string Name, WorkbookPivotSource Source, CellAddress Anchor,
    ImmutableArray<int> RowFields, ImmutableArray<int> ColumnFields, ImmutableArray<WorkbookPivotMeasure> Measures)
{
    public ImmutableArray<WorkbookPivotFilter> Filters { get; init; } = [];
    public ImmutableArray<WorkbookPivotDateGroup> DateGroups { get; init; } = [];
    public ImmutableArray<WorkbookPivotCalculatedField> CalculatedFields { get; init; } = [];
    public ImmutableArray<WorkbookPivotCalculatedItem> CalculatedItems { get; init; } = [];
    /// <summary>History entries kept per source field on refresh. Null uses automatic retention.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MissingItemsLimit { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookPivotAxisOptions? AxisOptions { get; init; }
    public bool RowTotals { get; init; } = true;
    public bool ColumnTotals { get; init; } = true;
    public ImmutableArray<WorkbookPivotMember> CollapsedMembers { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookPivotReportLayout? ReportLayout { get; init; }
}

public sealed record WorkbookPivotSourceRecord(int Row, ImmutableArray<FormulaValue> Values)
{
    [JsonIgnore]
    internal PivotItemValues? ItemValues { get; init; }
}
public sealed record WorkbookPivotCache(ImmutableArray<string> Fields, ImmutableArray<WorkbookPivotSourceRecord> Records)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorkbookDateSystem DateSystem { get; init; }

    /// <summary>Source columns containing calendar dates, as identified by cell formats or native cache types.</summary>
    public ImmutableArray<int> DateFields { get; init; } = [];

    /// <summary>Cached source members that no longer have a corresponding record.</summary>
    public ImmutableArray<WorkbookPivotMember> RetainedMembers { get; init; } = [];

    // Only a layout projection carries synthetic fields. The stored cache keeps the original source records.
    [JsonIgnore]
    internal ImmutableDictionary<int, ImmutableArray<FormulaValue>> GroupedMembers { get; init; } =
        ImmutableDictionary<int, ImmutableArray<FormulaValue>>.Empty;
    internal int FirstCalculatedField { get; init; } = int.MaxValue;
    [JsonIgnore]
    internal ImmutableArray<WorkbookPivotCalculatedItem> CalculatedItems { get; init; } = [];
}
public sealed record WorkbookPivotTable(WorkbookPivotDefinition Definition, WorkbookPivotCache Cache, CellRange Output)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookPivotNativeView? NativeView { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal ImmutableArray<WorkbookSlicerCriterion> SlicerCriteria { get; init; } = [];
}
public sealed record WorkbookPivotProjection(CellRange Range, ImmutableArray<ImmutableArray<FormulaValue>> Rows)
{
    public FormulaValue ValueAt(CellAddress address) => Range.Contains(address)
        ? Rows[address.Row - Range.Top][address.Column - Range.Left] : FormulaValue.Blank;
}

public sealed record WorkbookPivotDrilldown(Guid SourceSheetId, CellRange SourceRange, ImmutableArray<string> Fields,
    ImmutableArray<WorkbookPivotSourceRecord> Records);

public sealed class WorksheetPivotException(string message, CellAddress? address = null) : InvalidOperationException(message)
{
    public CellAddress? Address { get; } = address;
}

public sealed record SetWorksheetPivot(Guid SheetId, WorkbookPivotDefinition Definition) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => Definition is null ? [SheetId] : [SheetId, Definition.Id];

    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? WorkbookPivots.Save(workbook, SheetId, Definition) : throw new InvalidOperationException("当前文档不是工作簿。");
}

public sealed record RefreshWorksheetPivot(Guid SheetId, Guid PivotId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, PivotId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        var pivot = WorkbookPivots.Find(workbook, SheetId, PivotId);
        return WorkbookSlicers.RefreshPivot(workbook, SheetId, pivot);
    }
}

public sealed record DeleteWorksheetPivot(Guid SheetId, Guid PivotId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, PivotId];

    internal override OfficeDocument Apply(OfficeDocument document) => document is WorkbookDocument workbook
        ? WorkbookPivots.Delete(workbook, SheetId, PivotId) : throw new InvalidOperationException("当前文档不是工作簿。");
}

public static partial class WorkbookPivots
{
    internal const int MaximumTables = 64;
    internal const int MaximumFields = 128;
    internal const int MaximumLayoutFields = MaximumFields * 2;
    internal const int MaximumMeasures = 16;
    internal const int MaximumCacheCells = 50_000;
    internal const int MaximumOutputCells = 20_000;
    internal const int MaximumWorkbookCacheCells = 250_000;
    internal const int MaximumCacheText = 2_000_000;

    public static WorkbookPivotCache ReadSource(WorkbookDocument workbook, WorkbookPivotSource source)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        ArgumentNullException.ThrowIfNull(source);
        var sheet = workbook.Sheets.FirstOrDefault(item => item.Id == source.SheetId)
            ?? throw new WorksheetPivotException("找不到透视表的源工作表。");
        var range = source.Range;
        if (!ValidSource(range)) throw new WorksheetPivotException("请选择带表头和数据行的源区域，最多 128 列、50,000 个单元格。");
        int columns = range.Right - range.Left + 1;
        var values = new WorkbookCalculation(workbook).EvaluateBatch(sheet, Addresses(range));
        if (values.Sum(value => value.Text?.Length ?? 0) > MaximumCacheText)
            throw new WorksheetPivotException("透视表源文本超出缓存预算。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fields = ImmutableArray.CreateBuilder<string>(columns);
        for (int index = 0; index < columns; index++)
        {
            string label = values[index].Display(culture: CultureInfo.InvariantCulture).Trim();
            if (values[index].Kind == FormulaValueKind.Error || label.Length is < 1 or > 255 || label.Any(char.IsControl) || !seen.Add(label))
                throw new WorksheetPivotException("透视表源数据的每一列都需要唯一的非空表头。", new(range.Top, range.Left + index));
            fields.Add(label);
        }
        var records = ImmutableArray.CreateBuilder<WorkbookPivotSourceRecord>(range.Bottom - range.Top);
        var dateFields = new HashSet<int>();
        for (int row = range.Top + 1; row <= range.Bottom; row++)
        {
            var data = values.AsSpan((row - range.Top) * columns, columns);
            records.Add(new(row, [.. data]));
            for (int column = 0; column < columns; column++)
                if (!dateFields.Contains(column) && data[column].Kind == FormulaValueKind.Number &&
                    WorksheetNumberFormatting.UsesCalendarDate(data[column],
                        sheet.Cells.GetValueOrDefault(new(row, range.Left + column))?.Style))
                    dateFields.Add(column);
        }
        return new(fields.MoveToImmutable(), records.MoveToImmutable())
        {
            DateSystem = workbook.DateSystem, DateFields = [.. dateFields.Order()]
        };
    }

    public static WorkbookPivotProjection Preview(WorkbookPivotDefinition definition, WorkbookPivotCache cache)
        => Project(definition, cache).Projection;

    internal static WorkbookPivotProjection Preview(WorkbookPivotDefinition definition, WorkbookPivotCache cache, WorkbookPivotTable? prior) =>
        PreviewState(definition, cache, prior).Projection;

    internal static ProjectionState PreviewState(WorkbookPivotDefinition definition, WorkbookPivotCache cache, WorkbookPivotTable? prior) =>
        Project(definition, cache, CompatibleNativeView(prior, definition), rebuildOrder: true,
            slicerCriteria: prior?.SlicerCriteria ?? []);

    public static WorkbookPivotDrilldown DrillDown(WorkbookDocument workbook, Guid sheetId, Guid pivotId, CellAddress cell)
    {
        var table = Find(workbook, sheetId, pivotId);
        var definition = table.Definition;
        var state = Project(definition, table.Cache, table.NativeView, slicerCriteria: table.SlicerCriteria);
        if (!state.Coordinates.TryGetValue(cell, out var point))
            throw new WorksheetPivotException("请选择透视表中的汇总值以查看明细。", cell);
        bool calculated = point.Row >= 0 && ContainsItem(state.RowLines[point.Row].Key, definition.RowFields) ||
            point.Column >= 0 && ContainsItem(state.ColumnGroups[point.Column].Key, definition.ColumnFields);
        if (calculated) throw new WorksheetPivotException("计算项由其他项目的汇总值生成。请选择源项目或总计查看明细。", cell);
        var records = state.SelectedRecords.Where(record => record.ItemValues is null &&
            (point.Row == -1 || Members.Equals(state.RowLines[point.Row].Key, record, definition.RowFields)) &&
            (point.Column == -1 || Members.Equals(state.ColumnGroups[point.Column].Key, record, definition.ColumnFields)));
        return new(definition.Source.SheetId, definition.Source.Range, table.Cache.Fields,
            [.. records.Select(record => table.Cache.Records[record.Row - definition.Source.Range.Top - 1])]);

        bool ContainsItem(ImmutableArray<FormulaValue> key, ImmutableArray<int> axis) =>
            definition.CalculatedItems.Any(item => axis.IndexOf(item.Field) is >= 0 and var index && index < key.Length &&
                Members.Equals(key[index], FormulaValue.String(item.Name)));
    }

    public static ImmutableArray<FormulaValue> MembersFor(WorkbookPivotCache cache, int field) =>
        MembersFor(cache, field, includeMissing: false);

    /// <summary>Optionally includes cached members without records and empty calendar buckets.</summary>
    public static ImmutableArray<FormulaValue> MembersFor(WorkbookPivotCache cache, int field, bool includeMissing)
    {
        if (field < 0 || field >= cache.Fields.Length) throw new ArgumentOutOfRangeException(nameof(field));
        if (includeMissing && cache.GroupedMembers.TryGetValue(field, out var members)) return members;
        return [.. cache.Records.Where(record => record.Values.AsSpan().ContainsAnyValue()).Select(record => record.Values[field])
            .Concat(includeMissing ? cache.RetainedMembers.Where(item => item.Field == field).Select(item => item.Value) : [])
            .Concat(cache.CalculatedItems.Where(item => item.Field == field).Select(item => FormulaValue.String(item.Name))).Distinct(Members)];
    }

    internal static WorkbookPivotTable Find(WorkbookDocument workbook, Guid sheetId, Guid pivotId) =>
        workbook.Sheets.FirstOrDefault(sheet => sheet.Id == sheetId)?.PivotTables.FirstOrDefault(item => item.Definition.Id == pivotId)
            ?? throw new WorksheetPivotException("找不到数据透视表。");

    internal static WorkbookDocument Save(WorkbookDocument workbook, Guid sheetId, WorkbookPivotDefinition definition,
        bool refresh = false, WorkbookPivotCache? refreshedSource = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == sheetId);
        var sheet = workbook.Sheets[index];
        var prior = sheet.PivotTables.FirstOrDefault(item => item.Definition.Id == definition.Id);
        var cache = !refresh && prior?.Definition.Source == definition.Source
            ? prior.Cache : refreshedSource ?? ReadSource(workbook, definition.Source);
        if (refresh && prior is not null && !cache.Fields.SequenceEqual(prior.Cache.Fields, StringComparer.OrdinalIgnoreCase))
            throw new WorksheetPivotException("源表头已更改。请重新选择源区域和字段后再刷新。");
        if (refresh && prior is not null)
        {
            int otherCells = workbook.Sheets.SelectMany(item => item.PivotTables)
                .Where(item => item.Definition.Id != definition.Id).Sum(item => CacheCellCount(item.Cache));
            int historyBudget = MaximumWorkbookCacheCells - otherCells - CacheCellCount(cache);
            cache = RetainMissingMembers(cache, prior.Cache, definition.MissingItemsLimit, historyBudget);
            definition = ReconcileRefreshedMembers(definition, prior.Cache, cache);
        }
        var dates = PrepareDates(definition.DateGroups, cache, refresh);
        if (!dates.Fields.IsEmpty)
        {
            var groups = dates.Fields.Select(field => field.Group with { SavedMembers = field.Members }).ToImmutableArray();
            if (!EqualDateGroups(definition.DateGroups, groups)) definition = definition with { DateGroups = groups };
            definition = definition with
            {
                Filters = RetainDateFilters(definition.Filters, dates),
                CollapsedMembers = RetainCollapsedMembers(definition, dates.Values),
                AxisOptions = refresh ? RetainGroupedAxisMembers(definition, dates) : definition.AxisOptions
            };
        }
        else if (refresh)
            definition = definition with { CollapsedMembers = RetainCollapsedMembers(definition, cache) };
        var criteria = WorkbookSlicers.Criteria(workbook, new(sheetId, definition.Id, WorkbookSlicerTargetKind.PivotTable));
        bool sameSlicers = WorkbookSlicers.Equal(prior?.SlicerCriteria ?? [], criteria);
        if (prior?.NativeView is not null && sameSlicers && EqualDefinition(prior.Definition, definition) && EqualCache(prior.Cache, cache))
            return workbook;
        var view = CompatibleNativeView(prior, definition);
        var state = Project(definition, cache, view, rebuildOrder: true, dates: dates, slicerCriteria: criteria);
        var projected = state.Projection;
        if (definition.Source.SheetId == sheetId && definition.Source.Range.Intersects(projected.Range))
            throw new WorksheetPivotException("透视表输出不能覆盖其源区域。", projected.Range.Start);
        if (sheet.Merges.Any(item => item.Range.Intersects(projected.Range)) || sheet.Tables.Any(item => item.Range.Intersects(projected.Range)))
            throw new WorksheetPivotException("透视表输出与结构化表格或合并单元格重叠。", projected.Range.Start);
        GuardDestination(sheet, projected.Range, prior?.Definition.Id);
        WorkbookLegacyArrays.GuardDestination(sheet, projected.Range);
        var calculation = new WorkbookCalculation(workbook);
        if (calculation.Spills(sheetId).Any(spill => !spill.IsBlocked && spill.Range is { } area && area.Intersects(projected.Range)))
            throw new WorksheetPivotException("透视表输出与公式溢出范围重叠。", projected.Range.Start);
        bool compact = definition.ReportLayout?.Form == WorkbookPivotReportForm.Compact;
        ProjectionState? previous = null;
        Dictionary<PivotValuePosition, PivotValueStyle>? valueStyles = null;
        if (prior is not null && (prior.Definition.ReportLayout is not null || definition.ReportLayout is not null ||
            prior.Definition.AxisOptions is not null || definition.AxisOptions is not null || !sameSlicers ||
            prior.Definition.Measures.Any(measure => measure.HasValueNumberFormat) ||
            definition.Measures.Any(measure => measure.HasValueNumberFormat)))
        {
            previous = Project(prior.Definition, prior.Cache, prior.NativeView, slicerCriteria: prior.SlicerCriteria);
            valueStyles = ReadReportValueStyles(sheet, prior.Definition, definition, previous);
        }
        if (previous is null && prior is { Cache.DateFields.IsEmpty: false })
            previous = Project(prior.Definition, prior.Cache, prior.NativeView, slicerCriteria: prior.SlicerCriteria);
        var oldCompact = prior?.Definition.ReportLayout?.Form == WorkbookPivotReportForm.Compact ? previous : null;

        var generated = new Dictionary<CellAddress, Cell?>();
        if (prior is not null)
            foreach (var address in Addresses(prior.Output))
                generated[address] = EmptyCell(ClearReportIndent(sheet.Cells.GetValueOrDefault(address)?.Style, oldCompact, address));
        foreach (var address in Addresses(projected.Range))
        {
            var stored = sheet.Cells.GetValueOrDefault(address);
            if (prior?.Output.Contains(address) != true && stored is { Input.Length: > 0 })
                throw new WorksheetPivotException($"透视表输出 {projected.Range} 受阻于已有单元格 {address}。", address);
            var style = ClearReportIndent(stored?.Style, oldCompact, address);
            var value = projected.ValueAt(address);
            var dateFormat = DateLabelFormat(state, definition, address, value);
            if (dateFormat is null && style is { NumberFormat: CellNumberFormat.Date or CellNumberFormat.DateTime, NumberFormatCode: null, BuiltInNumberFormatId: null } &&
                previous is not null && previous.Projection.Range.Contains(address) &&
                DateLabelFormat(previous, prior!.Definition, address, previous.Projection.ValueAt(address)) == style.NumberFormat)
                style = ApplyPivotNumberStyle(style, new());
            if (state.Coordinates.TryGetValue(address, out var point))
            {
                var measure = definition.Measures[point.Measure];
                PivotValueStyle? saved = valueStyles?.GetValueOrDefault(ValuePosition(state, point));
                if (saved is not null && (saved.Style is not null || prior?.Output.Contains(address) == true))
                    style = saved.Style;
                var oldMeasure = saved?.Measure;
                if (oldMeasure is null && previous?.Coordinates.TryGetValue(address, out var oldPoint) == true)
                    oldMeasure = prior!.Definition.Measures[oldPoint.Measure];
                bool keepFormat = saved?.Measure is { } storedMeasure && SameValueNumberFormat(storedMeasure, measure);
                if (!keepFormat && (measure.HasValueNumberFormat || oldMeasure?.HasValueNumberFormat == true))
                    style = ApplyValueNumberFormat(style, measure);
            }
            else if (previous?.Coordinates.TryGetValue(address, out var oldPoint) == true &&
                prior!.Definition.Measures[oldPoint.Measure].HasValueNumberFormat)
                style = ApplyValueNumberFormat(style, null);
            if (dateFormat is { } format && WorksheetNumberFormatting.GetCode(style) == "General")
                style = ApplyPivotNumberStyle(style, new(NumberFormat: format));
            if (compact) style = ApplyReportIndent(style, state, address);
            generated[address] = Materialize(value, style);
        }
        var next = new WorkbookPivotTable(definition, cache, projected.Range)
        {
            SlicerCriteria = criteria,
            NativeView = view is null ? null : view with
            {
                Rows = [.. state.RowGroups.Select(group => group.Key)],
                Columns = [.. state.ColumnGroups.Select(group => group.Key)]
            }
        };
        if (prior is not null && sameSlicers && EqualDefinition(prior.Definition, definition) && prior.Output == next.Output && EqualCache(prior.Cache, cache) &&
            generated.All(pair => sheet.Cells.GetValueOrDefault(pair.Key) == pair.Value))
            return workbook;
        var pivots = prior is null ? sheet.PivotTables.Add(next) : sheet.PivotTables.Replace(prior, next);
        var updated = workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { PivotTables = pivots }) };
        Validate(updated.Sheets);
        return WorkbookTables.ApplyGenerated(updated, index, generated, checkValidation: true);
    }

    internal static WorkbookDocument Delete(WorkbookDocument workbook, Guid sheetId, Guid pivotId)
    {
        int index = DocumentValidation.IndexOf(workbook.Sheets, item => item.Id == sheetId);
        var sheet = workbook.Sheets[index];
        var pivot = Find(workbook, sheetId, pivotId);
        var updated = workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { PivotTables = sheet.PivotTables.Remove(pivot) }) };
        var cleared = Addresses(pivot.Output).ToDictionary(address => address, address => EmptyCell(sheet.Cells.GetValueOrDefault(address)?.Style));
        return WorkbookTables.ApplyGenerated(updated, index, cleared, checkValidation: true);
    }

    internal static void CheckEdits(Worksheet sheet, ImmutableDictionary<CellAddress, Cell?> changes)
    {
        if (sheet.PivotTables.IsDefaultOrEmpty) return;
        foreach (var (address, replacement) in changes)
        {
            if (!Cell.ContentChanged(sheet.Cells.GetValueOrDefault(address), replacement)) continue;
            if (sheet.PivotAt(address) is { } pivot)
                throw new WorksheetPivotException($"请通过透视表「{pivot.Definition.Name}」的字段布局或刷新操作修改汇总值。", address);
        }
    }

    internal static void GuardDestination(Worksheet sheet, CellRange range, Guid? except = null)
    {
        if (sheet.PivotTables.Any(item => item.Definition.Id != except && item.Output.Intersects(range)))
            throw new WorksheetPivotException("区域与数据透视表重叠。", range.Start);
    }

    internal static bool ValidSource(CellRange range) => Canonical(range) && range.Top < range.Bottom &&
        range.Right - range.Left < MaximumFields && range.Count <= MaximumCacheCells;

    internal static WorkbookDocument Rebase(WorkbookDocument workbook, Guid sheetId, WorksheetStructureChange change)
    {
        var sheets = workbook.Sheets;
        for (int index = 0; index < sheets.Length; index++)
        {
            var sheet = sheets[index];
            var values = sheet.PivotTables;
            for (int slot = 0; slot < values.Length; slot++)
            {
                var pivot = values[slot];
                var definition = pivot.Definition;
                var output = sheet.Id == sheetId ? MoveWhole(pivot.Output) : pivot.Output;
                if (change.Reorder is { } move && definition.Source.SheetId == sheetId)
                {
                    var reordered = ReorderSource(pivot, output, move);
                    if (reordered != pivot) values = values.SetItem(slot, reordered);
                    continue;
                }
                var source = definition.Source.SheetId == sheetId ? MoveWhole(definition.Source.Range) : definition.Source.Range;
                int delta = source.Top - definition.Source.Range.Top;
                if (output == pivot.Output && source == definition.Source.Range) continue;
                var cache = delta == 0 ? pivot.Cache : pivot.Cache with
                {
                    Records = [.. pivot.Cache.Records.Select(record => record with { Row = record.Row + delta })]
                };
                var revised = definition with { Source = definition.Source with { Range = source }, Anchor = output.Start };
                values = values.SetItem(slot, pivot with { Definition = revised, Cache = cache, Output = output });
            }
            if (values != sheet.PivotTables) sheets = sheets.SetItem(index, sheet with { PivotTables = values });
        }
        return sheets == workbook.Sheets ? workbook : workbook with { Sheets = sheets };

        WorkbookPivotTable ReorderSource(WorkbookPivotTable pivot, CellRange output, WorksheetAxisMove move)
        {
            var definition = pivot.Definition;
            var range = definition.Source.Range;
            int first = change.Coordinate(range.Start), last = change.Coordinate(range.End);
            var areas = move.MapAreas(first, last);
            if (areas.Length != 1 || change.Axis == WorksheetAxis.Row && move.Map(range.Top) != areas[0].First)
                throw new WorksheetPivotException("移动会拆开透视表源区域或改变其标题行。", range.Start);
            var source = new CellRange(change.At(range.Start, areas[0].First), change.At(range.End, areas[0].Last));
            var cache = pivot.Cache;
            if (change.Axis == WorksheetAxis.Row &&
                (source.Top != range.Top || !move.IsTranslation(first, last)))
            {
                cache = cache with { Records = [.. cache.Records.Select(record => record with { Row = move.Map(record.Row) }).OrderBy(record => record.Row)] };
            }
            else if (change.Axis == WorksheetAxis.Column && !move.IsTranslation(first, last))
            {
                int[] order = Enumerable.Range(source.Left, cache.Fields.Length).Select(column => move.Unmap(column) - range.Left).ToArray();
                cache = cache with
                {
                    Fields = SelectFields(cache.Fields),
                    Records = [.. cache.Records.Select(record => record with { Values = SelectFields(record.Values) })],
                    DateFields = [.. cache.DateFields.Select(Destination).Order()],
                    RetainedMembers = [.. cache.RetainedMembers.Select(item => item with { Field = Destination(item.Field) }).OrderBy(item => item.Field)]
                };
                var oldDefinition = definition;
                definition = definition with
                {
                    RowFields = [.. definition.RowFields.Select(Destination)],
                    ColumnFields = [.. definition.ColumnFields.Select(Destination)],
                    Measures = [.. definition.Measures.Select(measure => measure with
                    {
                        Field = Destination(measure.Field),
                        BaseField = measure.BaseField is { } field ? Destination(field) : null
                    })],
                    Filters = [.. definition.Filters.Select(filter => filter with { Field = Destination(filter.Field) })],
                    CollapsedMembers = [.. definition.CollapsedMembers.Select(item => item with { Field = Destination(item.Field) })],
                    DateGroups = [.. definition.DateGroups.Select(group => group with { SourceField = Destination(group.SourceField) })],
                    CalculatedItems = [.. definition.CalculatedItems.Select(item => item with { Field = Destination(item.Field) })],
                    ReportLayout = definition.ReportLayout is { } layout
                        ? layout with { RowFields = [.. layout.RowFields.Select(field => field with { Field = Destination(field.Field) })] }
                        : null
                };
                if (oldDefinition.AxisOptions is not null)
                    definition = definition with
                    {
                        AxisOptions = RetainAxisOptions(oldDefinition, definition, LayoutCache(definition, cache), Destination)
                    };
                if (pivot.NativeView is { FieldMembers.IsDefault: false } view)
                    pivot = pivot with { NativeView = view with { FieldMembers = SelectFields(view.FieldMembers).AddRange(view.FieldMembers.Skip(order.Length)) } };

                int Destination(int field) => field < order.Length ? move.Map(range.Left + field) - source.Left : field;
                ImmutableArray<T> SelectFields<T>(ImmutableArray<T> original) => [.. order.Select(field => original[field])];
            }
            return pivot with
            {
                Definition = definition with { Source = definition.Source with { Range = source }, Anchor = output.Start },
                Cache = cache, Output = output
            };
        }

        CellRange MoveWhole(CellRange range)
        {
            int first = change.Coordinate(range.Start), last = change.Coordinate(range.End);
            if (change.Reorder is { } move && !move.IsTranslation(first, last))
                throw new WorksheetPivotException("无法移动透视表输出区域的一部分。", range.Start);
            int? from = change.MoveCoordinate(first), to = change.MoveCoordinate(last);
            if (from is not { } start || to is not { } end || end - start != last - first)
                throw new WorksheetPivotException("无法插入或删除贯穿透视表源区域或输出区域的行列。", range.Start);
            return new(change.At(range.Start, start), change.At(range.End, end));
        }
    }

    internal static void Validate(ImmutableArray<Worksheet> sheets)
    {
        var sheetIds = sheets.Select(sheet => sheet.Id).ToHashSet();
        var objects = new HashSet<Guid>(sheetIds);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int total = 0;
        foreach (var sheet in sheets)
        {
            if (sheet.PivotTables.IsDefault) throw new InvalidDataException("透视表集合无效。");
            for (int index = 0; index < sheet.PivotTables.Length; index++)
            {
                var pivot = sheet.PivotTables[index];
                if (pivot is null || !IsDefinitionValid(pivot.Definition, pivot.Cache) || !Canonical(pivot.Output) ||
                    pivot.Output.Start != pivot.Definition.Anchor || pivot.Output.Count > MaximumOutputCells || !ValidNativeView(pivot) ||
                    !sheetIds.Contains(pivot.Definition.Source.SheetId) || !objects.Add(pivot.Definition.Id) ||
                    !names.Add(pivot.Definition.Name) || names.Count > MaximumTables ||
                    pivot.Definition.Source.SheetId == sheet.Id && pivot.Definition.Source.Range.Intersects(pivot.Output) ||
                    sheet.Merges.Any(item => item.Range.Intersects(pivot.Output)) ||
                    sheet.Tables.Any(item => item.Range.Intersects(pivot.Output)) ||
                    sheet.PivotTables.Take(index).Any(item => item.Output.Intersects(pivot.Output)))
                    throw new InvalidDataException("透视表的源、字段、名称或输出范围无效。");
                total += CacheCellCount(pivot.Cache);
                if (total > MaximumWorkbookCacheCells) throw new InvalidDataException("工作簿超出透视表缓存预算。");
            }
        }
    }

    private static bool IsDefinitionValid(WorkbookPivotDefinition? definition, WorkbookPivotCache? cache, PivotDateLayout? dates = null,
        WorkbookPivotCache? layout = null)
    {
        if (definition is null || cache is null || definition.Id == Guid.Empty || !WorkbookNames.ValidName(definition.Name) ||
            definition.Source is not { SheetId: var sourceId, Range: var range } || sourceId == Guid.Empty || !ValidSource(range) ||
            !definition.Anchor.IsValid || definition.RowFields.IsDefault || definition.ColumnFields.IsDefault ||
            definition.Measures.IsDefaultOrEmpty || definition.Measures.Length > MaximumMeasures || definition.Filters.IsDefault ||
            cache.Fields.IsDefaultOrEmpty || cache.Fields.Length != range.Right - range.Left + 1 || cache.Records.IsDefault ||
            cache.Records.Length != range.Bottom - range.Top || !Enum.IsDefined(cache.DateSystem) ||
            cache.DateFields.IsDefault || cache.DateFields.Any(field => (uint)field >= (uint)cache.Fields.Length) ||
            cache.DateFields.Distinct().Count() != cache.DateFields.Length || !cache.GroupedMembers.IsEmpty ||
            cache.FirstCalculatedField != int.MaxValue || !cache.CalculatedItems.IsEmpty || definition.CalculatedItems.IsDefault ||
            definition.MissingItemsLimit is < 0 or > MaximumMissingItemsPerField)
            return false;

        var headings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in cache.Fields)
            if (string.IsNullOrWhiteSpace(header) || header.Length > 255 || header.Any(char.IsControl) || !headings.Add(header)) return false;

        bool validateItemFormulas = layout is null;
        try
        {
            dates ??= PrepareDates(definition.DateGroups, cache);
            if (layout is null)
            {
                layout = IncludeCalculatedFields(definition, dates.Values);
                _ = PrepareCalculatedFields(definition, cache, layout);

            }
        }
        catch (WorksheetPivotException) { return false; }
        var fields = layout.Fields;
        int fieldCount = fields.Length;
        var used = new HashSet<int>();
        int axisCount = Math.Min(fieldCount, layout.FirstCalculatedField);
        foreach (var field in definition.RowFields.Concat(definition.ColumnFields))
            if (field < 0 || field >= axisCount || !used.Add(field)) return false;
        foreach (var filter in definition.Filters)
            if (filter is null || filter.Field < 0 || filter.Field >= axisCount || !used.Add(filter.Field) ||
                !ValidValue(filter.Member) || filter.AllMembers && filter.Member != FormulaValue.Blank) return false;
        var captions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var measure in definition.Measures)
            if (measure is null || measure.Field < 0 || measure.Field >= fieldCount || layout.GroupedMembers.ContainsKey(measure.Field) ||
                !Enum.IsDefined(measure.Aggregate) ||
                measure.Field >= layout.FirstCalculatedField && measure.Aggregate != WorkbookPivotAggregate.Sum ||
                !ValidPivotValueDisplay(definition, measure) ||
                measure.Caption is { } caption && (string.IsNullOrWhiteSpace(caption) || caption.Length > 255 || caption.Any(char.IsControl)) ||
                !captions.Add(Caption(measure, fields)))
                return false;
        int previousRow = range.Top, text = 0;
        foreach (var record in cache.Records)
        {
            if (record is null || record.Row != previousRow + 1 || record.Values.IsDefault ||
                record.Values.Length != cache.Fields.Length || record.ItemValues is not null)
                return false;
            foreach (var value in record.Values)
            {
                if (!ValidValue(value)) return false;
                text += value.Text?.Length ?? 0;
                if (text > MaximumCacheText) return false;
            }
            previousRow = record.Row;
        }
        if (!ValidRetainedMembers(cache, text)) return false;
        if (validateItemFormulas && !definition.CalculatedItems.IsEmpty)
        {
            try { _ = PrepareCalculatedItems(definition, cache, layout); }
            catch (WorksheetPivotException) { return false; }
        }
        return ContainsValidCollapseState(definition, layout) && ValidReportLayout(definition) &&
            ValidAxisOptions(definition, dates with { Values = layout });
    }

    internal static string Caption(WorkbookPivotMeasure measure, ImmutableArray<string> fields) =>
        measure.Caption ?? $"{measure.Aggregate} of {fields[measure.Field]}";

    private static bool Canonical(CellRange range) => range.Start.IsValid && range.End.IsValid &&
        range.Start.Row <= range.End.Row && range.Start.Column <= range.End.Column;

    private static bool ValidValue(FormulaValue value) => double.IsFinite(value.Number) && value.Kind switch
    {
        FormulaValueKind.Blank => value.Number == 0 && value.Text is null,
        FormulaValueKind.Number => value.Text is null,
        FormulaValueKind.Boolean => value.Number is 0 or 1 && value.Text is null,
        FormulaValueKind.Text => value.Text is { Length: <= 32_767 },
        FormulaValueKind.Error => value.Text is { Length: < 32 and > 0 },
        _ => false
    };

    internal static IEnumerable<CellAddress> Addresses(CellRange range)
    {
        for (int row = range.Top; row <= range.Bottom; row++)
            for (int column = range.Left; column <= range.Right; column++)
                yield return new(row, column);
    }

    internal static Cell? Materialize(FormulaValue value, CellStyle? style) => value.Kind switch
    {
        FormulaValueKind.Number => new(value.Number.ToString("G17", CultureInfo.InvariantCulture), CellValueKind.Number, style),
        FormulaValueKind.Text => new(value.Text!, CellValueKind.Text, style),
        FormulaValueKind.Boolean => new(value.Number == 0 ? "FALSE" : "TRUE", CellValueKind.Boolean, style),
        FormulaValueKind.Error => new(value.Text!, CellValueKind.Error, style),
        _ => EmptyCell(style)
    };

    private static Cell? EmptyCell(CellStyle? style) => style is null ? null : new("", Style: style);

    internal static bool CanShareCache(WorkbookPivotTable first, WorkbookPivotTable second) =>
        first.Definition.Source == second.Definition.Source && EqualCache(first.Cache, second.Cache) &&
        first.Definition.MissingItemsLimit == second.Definition.MissingItemsLimit &&
        EqualDateGroups(first.Definition.DateGroups, second.Definition.DateGroups) &&
        first.Definition.CalculatedFields.SequenceEqual(second.Definition.CalculatedFields) &&
        first.Definition.CalculatedItems.SequenceEqual(second.Definition.CalculatedItems);

    private static bool EqualCache(WorkbookPivotCache left, WorkbookPivotCache right)
    {
        if (!left.Fields.SequenceEqual(right.Fields) || left.Records.Length != right.Records.Length ||
            left.DateSystem != right.DateSystem || !left.DateFields.SequenceEqual(right.DateFields) ||
            !left.RetainedMembers.SequenceEqual(right.RetainedMembers)) return false;
        for (int index = 0; index < left.Records.Length; index++)
            if (left.Records[index].Row != right.Records[index].Row ||
                !left.Records[index].Values.AsSpan().SequenceEqual(right.Records[index].Values.AsSpan())) return false;
        return true;
    }

    private static bool EqualDefinition(WorkbookPivotDefinition left, WorkbookPivotDefinition right) =>
        left.Id == right.Id && left.Name == right.Name && left.Source == right.Source && left.Anchor == right.Anchor &&
        left.RowTotals == right.RowTotals && left.ColumnTotals == right.ColumnTotals && left.RowFields.SequenceEqual(right.RowFields) &&
        left.ColumnFields.SequenceEqual(right.ColumnFields) && left.Measures.SequenceEqual(right.Measures) &&
        left.Filters.SequenceEqual(right.Filters) && left.CollapsedMembers.SequenceEqual(right.CollapsedMembers) &&
        EqualReportLayout(left.ReportLayout, right.ReportLayout) && EqualDateGroups(left.DateGroups, right.DateGroups) &&
        left.CalculatedFields.SequenceEqual(right.CalculatedFields) && left.CalculatedItems.SequenceEqual(right.CalculatedItems) &&
        left.MissingItemsLimit == right.MissingItemsLimit &&
        EqualAxisOptions(left.AxisOptions, right.AxisOptions);

    internal static CellStyle? DisplayStyle(Worksheet sheet, CellAddress address, CellStyle? original)
    {
        if (sheet.PivotAt(address) is not { } pivot) return original;
        var definition = pivot.Definition;
        int filterRows = definition.Filters.IsEmpty ? 0 : definition.Filters.Length + 1;
        int headerRows = pivot.NativeView?.HeaderRows ?? HeaderRowsFor(definition);
        int row = address.Row - pivot.Output.Top;
        bool header = row >= filterRows && row < filterRows + headerRows;
        bool total = definition.ColumnTotals && !definition.RowFields.IsEmpty && address.Row == pivot.Output.Bottom ||
            definition.RowTotals && !definition.ColumnFields.IsEmpty && row >= filterRows &&
            address.Column > pivot.Output.Right - definition.Measures.Length;
        if (!header && !total) return original;
        return (original ?? new CellStyle()) with
        {
            Fill = original?.Fill ?? (header ? "#DDECE3" : "#EAF3ED"),
            Color = original?.Color ?? "#24533F",
            Bold = true
        };
    }

    private static bool ContainsAnyValue(this ReadOnlySpan<FormulaValue> values)
    {
        foreach (var value in values)
            if (value.Kind != FormulaValueKind.Blank) return true;
        return false;
    }
}
