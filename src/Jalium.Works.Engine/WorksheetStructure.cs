using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum WorksheetAxis { Row, Column }

public sealed record InsertWorksheetAxis(Guid SheetId, WorksheetAxis Axis, int Index, int Count) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
        => new WorksheetStructureChange(Axis, Index, Count, Insert: true).Apply(document, SheetId);
}

public sealed record DeleteWorksheetAxis(Guid SheetId, WorksheetAxis Axis, int Index, int Count) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
        => new WorksheetStructureChange(Axis, Index, Count, Insert: false).Apply(document, SheetId);
}

internal readonly record struct WorksheetStructureChange(WorksheetAxis Axis, int Index, int Count, bool Insert)
{
    private int Limit => Axis == WorksheetAxis.Row ? CellAddress.RowCount : CellAddress.ColumnCount;
    private int End => Index + Count;

    internal int Coordinate(CellAddress address) => Axis == WorksheetAxis.Row ? address.Row : address.Column;

    internal CellAddress At(CellAddress address, int coordinate)
        => Axis == WorksheetAxis.Row ? new CellAddress(coordinate, address.Column) : new CellAddress(address.Row, coordinate);

    internal int? MoveCoordinate(int coordinate)
    {
        if (coordinate < Index) return coordinate;
        if (!Insert) return coordinate >= End ? coordinate - Count : null;
        int shifted = coordinate + Count;
        return shifted < Limit ? shifted : null;
    }

    internal (int First, int Last)? MoveRange(int first, int last)
    {
        int low = Math.Min(first, last), high = Math.Max(first, last);
        int start, end;
        if (Insert)
        {
            start = low < Index ? low : low + Count;
            end = high < Index ? high : Math.Min(high + Count, Limit - 1);
        }
        else if (high < Index) return (first, last);
        else if (low >= End) return (first - Count, last - Count);
        else
        {
            if (low >= Index && high < End) return null;
            start = Math.Min(low, Index);
            end = high < End ? Index - 1 : high - Count;
        }
        if (start >= Limit) return null;
        return first <= last ? (start, end) : (end, start);
    }

    internal OfficeDocument Apply(OfficeDocument document, Guid sheetId)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        if (!Enum.IsDefined(Axis) || Index < 0 || Index >= Limit || Count < 1 || Count > Limit - Index)
            throw new ArgumentOutOfRangeException(nameof(Index), "行列范围超出工作表边界。");
        var edited = workbook.Sheets[DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == sheetId)];

        var sheets = workbook.Sheets;
        for (int index = 0; index < sheets.Length; index++)
        {
            var existing = sheets[index];
            var updated = RewriteSheet(existing, edited);
            if (!ReferenceEquals(existing, updated)) sheets = sheets.SetItem(index, updated);
        }
        var names = workbook.DefinedNames;
        for (int index = 0; index < names.Length; index++)
        {
            var existing = names[index];
            string? context = existing.WorksheetId is { } scope ? workbook.Sheets.First(sheet => sheet.Id == scope).Name : null;
            string changed = WorkbookReferences.RewriteStructure(existing.Formula, context, edited.Name, this);
            if (changed != existing.Formula) names = names.SetItem(index, existing with { Formula = changed });
        }
        var candidate = sheets == workbook.Sheets && names == workbook.DefinedNames ? workbook : workbook with { Sheets = sheets, DefinedNames = names };
        WorkbookSparklines.Validate(candidate.Sheets);
        candidate = WorkbookPivots.Rebase(candidate, sheetId, this);
        return WorkbookTables.OnStructureChange(candidate, edited, this);
    }

    private Worksheet RewriteSheet(Worksheet source, Worksheet edited)
    {
        bool moveCells = source.Id == edited.Id;
        var cells = source.Cells.ToBuilder();
        if (moveCells)
        {
            // Remove the old coordinates before inserting moved cells to avoid overlapping keys.
            foreach (var address in source.Cells.Keys)
                if (Coordinate(address) >= Index) cells.Remove(address);
        }
        foreach (var (address, item) in source.Cells)
        {
            int? shifted = moveCells ? MoveCoordinate(Coordinate(address)) : Coordinate(address);
            if (shifted is not { } coordinate)
            {
                if (Insert) throw new InvalidOperationException("插入会将已有单元格移出工作表边界。");
                continue;
            }
            var destination = At(address, coordinate);
            var cell = item;
            if (item.IsFormula)
            {
                string adjusted = WorkbookReferences.RewriteStructure(item.Input, source.Name, edited.Name, this);
                if (adjusted != item.Input || destination != address)
                    cell = item with { Input = adjusted, ImportedCache = null, ImportedCacheKind = null };
            }
            if (destination != address || !ReferenceEquals(cell, item)) cells[destination] = cell;
        }
        var pane = moveCells ? MovePane(source.FrozenPane) : source.FrozenPane;
        var rules = RewriteValidations(source, edited, moveCells);
        var merges = moveCells ? MoveMergedRanges(source.Merges) : source.Merges;
        var conditional = RewriteConditionalFormats(source, edited, moveCells);
        var editable = moveCells ? MoveEditableRanges(source.EditableRanges) : source.EditableRanges;
        var filter = moveCells ? MoveFilter(source.AutoFilter) : source.AutoFilter;
        var advanced = MoveAdvancedFilter(source.AdvancedFilter, edited.Id, moveCells);
        var sort = moveCells ? WorksheetSorting.Rebase(source.SortState, this) : source.SortState;
        var print = moveCells ? MovePrinting(source.PrintSettings) : source.PrintSettings;
        var hidden = moveCells && Axis == WorksheetAxis.Row && !source.ManuallyHiddenRows.IsEmpty
            ? source.ManuallyHiddenRows.Select(MoveCoordinate).OfType<int>().ToImmutableArray()
            : source.ManuallyHiddenRows;
        var hiddenColumns = moveCells && Axis == WorksheetAxis.Column && !source.ManuallyHiddenColumns.IsEmpty
            ? source.ManuallyHiddenColumns.Select(MoveCoordinate).OfType<int>().ToImmutableArray()
            : source.ManuallyHiddenColumns;
        var outline = moveCells ? source.Outline?.Rebase(this) : source.Outline;
        var heights = moveCells && Axis == WorksheetAxis.Row ? MoveAxisSizes(source.RowHeights) : source.RowHeights;
        var automatic = !moveCells || source.AutomaticRowHeights is not { } auto ? source.AutomaticRowHeights :
            Axis == WorksheetAxis.Row ? MoveAxisSizes(auto) : null;
        var widths = moveCells && Axis == WorksheetAxis.Column ? MoveAxisSizes(source.ColumnWidths) : source.ColumnWidths;
        var updated = cells.ToImmutable();
        var revised = ReferenceEquals(updated, source.Cells) && pane == source.FrozenPane && rules == source.Validations &&
            merges == source.Merges && conditional == source.ConditionalFormats && editable == source.EditableRanges &&
            filter == source.AutoFilter && advanced == source.AdvancedFilter && sort == source.SortState && print == source.PrintSettings &&
            heights == source.RowHeights && automatic == source.AutomaticRowHeights && widths == source.ColumnWidths &&
            outline == source.Outline && hiddenColumns.SequenceEqual(source.ManuallyHiddenColumns) &&
            (hidden == source.ManuallyHiddenRows || hidden.SequenceEqual(source.ManuallyHiddenRows))
            ? source : source with { Cells = updated, FrozenPane = pane, Validations = rules, Merges = merges,
                ConditionalFormats = conditional, EditableRanges = editable, AutoFilter = filter, AdvancedFilter = advanced, SortState = sort, ManuallyHiddenRows = hidden,
                PrintSettings = print, RowHeights = heights, AutomaticRowHeights = automatic,
                ColumnWidths = widths, ManuallyHiddenColumns = hiddenColumns, Outline = outline };
        var change = this;
        revised = WorkbookCharts.RewriteSources(revised, formula => WorkbookReferences.RewriteStructure(formula, source.Name, edited.Name, change));
        revised = WorkbookSparklines.Rebase(revised, edited.Id, change);
        return moveCells ? WorkbookLegacyArrays.Rebase(WorksheetNotes.Rebase(
            WorksheetDrawings.Rebase(source, WorkbookCharts.Rebase(source, revised, this), this), this), this) : revised;
    }

    private ImmutableDictionary<int, double> MoveAxisSizes(ImmutableDictionary<int, double> sizes)
    {
        int first = Index;
        if (sizes.IsEmpty || sizes.Keys.All(coordinate => coordinate < first)) return sizes;
        var updated = ImmutableDictionary.CreateBuilder<int, double>();
        foreach (var (coordinate, size) in sizes)
        {
            if (MoveCoordinate(coordinate) is { } adjusted) updated.Add(adjusted, size);
            else if (Insert) throw new InvalidOperationException("插入会将自定义行列尺寸移出工作表边界。");
        }
        return updated.ToImmutable();
    }

    private WorksheetPrintSettings? MovePrinting(WorksheetPrintSettings? print)
    {
        if (print is null) return null;
        var change = this;
        return print with
        {
            PrintArea = print.PrintArea is { } area ? MoveCellRange(area) : null,
            RepeatRows = Axis == WorksheetAxis.Row ? MoveTitles(print.RepeatRows) : print.RepeatRows,
            RepeatColumns = Axis == WorksheetAxis.Column ? MoveTitles(print.RepeatColumns) : print.RepeatColumns
        };

        WorksheetPrintSpan? MoveTitles(WorksheetPrintSpan? span) =>
            span is { } titles && change.MoveRange(titles.First, titles.Last) is { } moved ? new(moved.First, moved.Last) : null;
    }

    private WorksheetFilter? MoveFilter(WorksheetFilter? filter)
    {
        if (filter is null) return null;
        if (MoveCellRange(filter.Range) is not { } range ||
            Axis == WorksheetAxis.Row && MoveCoordinate(filter.Range.Top) is null)
            return null;
        var columns = filter.Columns;
        if (Axis == WorksheetAxis.Column)
        {
            var selected = ImmutableArray.CreateBuilder<WorksheetFilterColumn>();
            foreach (var column in columns)
                if (MoveCoordinate(filter.Range.Left + column.Column) is { } shifted)
                    selected.Add(shifted - range.Left == column.Column ? column : column with { Column = shifted - range.Left });
            if (!selected.SequenceEqual(columns))
                columns = selected.ToImmutable();
        }
        var result = range == filter.Range && columns == filter.Columns ? filter : new WorksheetFilter(range, columns);
        WorksheetFilters.Validate(result, []);
        return result;
    }

    private WorksheetAdvancedFilter? MoveAdvancedFilter(WorksheetAdvancedFilter? filter, Guid editedId, bool moveSource)
    {
        if (filter is null) return null;
        var change = this;
        var source = moveSource ? MoveHeaderRange(filter.Source) : filter.Source;
        if (source is not { } area || area.Top == area.Bottom) return null;
        var criteria = MoveAddress(filter.Criteria);
        if (criteria is { Range: var tests } && tests.Top == tests.Bottom) criteria = null;
        var headers = MoveAddress(filter.ExtractHeaders);
        var output = filter.ExtractHeaders?.SheetId == editedId && filter.LastExtract is { } last
            ? MoveHeaderRange(last) : filter.LastExtract;
        var state = filter.Criteria is not null && criteria is null ? WorksheetAdvancedFilters.Clear(filter) : filter;
        var hidden = moveSource && Axis == WorksheetAxis.Row && !state.FilteredRows.IsEmpty
            ? state.FilteredRows.Select(MoveCoordinate).OfType<int>().ToImmutableArray() : state.FilteredRows;
        return state with { Source = area, Criteria = criteria, ExtractHeaders = headers, LastExtract = headers is null ? null : output,
            FilteredRows = hidden.SequenceEqual(state.FilteredRows) ? state.FilteredRows : hidden };

        WorksheetRangeAddress? MoveAddress(WorksheetRangeAddress? address)
            => address is { } reference && reference.SheetId == editedId
                ? change.MoveHeaderRange(reference.Range) is { } changed ? reference with { Range = changed } : null
                : address;
    }

    private CellRange? MoveHeaderRange(CellRange range)
        => Axis == WorksheetAxis.Row && MoveCoordinate(range.Top) is null ? null : MoveCellRange(range);

    private ImmutableArray<WorksheetValidation> RewriteValidations(Worksheet source, Worksheet edited, bool move)
    {
        var existing = source.Validations;
        if (existing.IsEmpty) return existing;
        var rules = ImmutableArray.CreateBuilder<WorksheetValidation>(existing.Length);
        var change = this;
        foreach (var rule in existing)
        {
            CellRange? range = move ? MoveCellRange(rule.Range) : rule.Range;
            if (range is not { } next) continue;
            int origin = Axis == WorksheetAxis.Row ? rule.Range.Top : rule.Range.Left;
            int delta = move && !Insert && origin >= Index && origin < End ? End - origin : 0;
            var rewritten = WorksheetValidationRules.Rewrite(rule, formula =>
            {
                if (delta != 0)
                    formula = WorkbookReferences.Relocate(formula, change.Axis == WorksheetAxis.Row ? delta : 0,
                        change.Axis == WorksheetAxis.Column ? delta : 0);
                return WorkbookReferences.RewriteStructure(formula, source.Name, edited.Name, change);
            });
            rules.Add(next == rule.Range ? rewritten : rewritten with { Range = next });
        }
        return rules.SequenceEqual(existing) ? existing : rules.ToImmutable();
    }

    private ImmutableArray<WorksheetMerge> MoveMergedRanges(ImmutableArray<WorksheetMerge> existing)
    {
        if (existing.IsEmpty) return existing;
        var merges = ImmutableArray.CreateBuilder<WorksheetMerge>(existing.Length);
        foreach (var merge in existing)
        {
            if (MoveCellRange(merge.Range) is { } range && range.Count > 1)
                merges.Add(range == merge.Range ? merge : merge with { Range = range });
        }
        return merges.SequenceEqual(existing) ? existing : merges.ToImmutable();
    }

    private CellRange? MoveCellRange(CellRange range)
        => MoveRange(Coordinate(range.Start), Coordinate(range.End)) is { } moved
            ? new CellRange(At(range.Start, moved.First), At(range.End, moved.Last)) : null;

    private ImmutableArray<WorksheetEditableRange> MoveEditableRanges(ImmutableArray<WorksheetEditableRange> existing)
    {
        if (existing.IsEmpty) return existing;
        var result = ImmutableArray.CreateBuilder<WorksheetEditableRange>(existing.Length);
        foreach (var rule in existing)
        {
            var areas = rule.Areas.Select(MoveCellRange).OfType<CellRange>().ToImmutableArray();
            if (!areas.IsEmpty) result.Add(areas.SequenceEqual(rule.Areas) ? rule : rule with { Areas = areas });
        }
        return result.SequenceEqual(existing) ? existing : result.ToImmutable();
    }

    private ImmutableArray<WorksheetConditionalFormat> RewriteConditionalFormats(Worksheet source, Worksheet edited, bool moveAreas)
    {
        var existing = source.ConditionalFormats;
        if (existing.IsEmpty) return existing;
        var change = this;
        string RewriteFormula(string formula) => WorkbookReferences.RewriteStructure(formula, source.Name, edited.Name, change);
        var rewritten = ImmutableArray.CreateBuilder<WorksheetConditionalFormat>(existing.Length);
        foreach (var rule in existing)
        {
            var areas = moveAreas ? rule.Areas.Select(MoveCellRange).Where(area => area.HasValue)
                .Select(area => area.GetValueOrDefault()).ToImmutableArray() : rule.Areas;
            if (areas.IsEmpty) continue;
            var condition = WorksheetConditionalFormats.RewriteFormulas(rule.Condition, RewriteFormula);
            rewritten.Add(condition == rule.Condition && areas.SequenceEqual(rule.Areas) ? rule : rule with { Areas = areas, Condition = condition });
        }
        return rewritten.SequenceEqual(existing) ? existing : rewritten.ToImmutable();
    }

    private FrozenWorksheetPane MovePane(FrozenWorksheetPane pane)
    {
        int boundary = Axis == WorksheetAxis.Row ? pane.Rows : pane.Columns;
        if (Index >= boundary) return pane;
        int changed = Insert ? Math.Min(Limit - 1, boundary + Count) : boundary - Math.Min(Count, boundary - Index);
        return Axis == WorksheetAxis.Row ? pane with { Rows = changed } : pane with { Columns = changed };
    }
}
