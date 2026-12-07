using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class WorkbookPivots
{
    internal sealed record Group(ImmutableArray<FormulaValue> Key);
    internal readonly record struct Coordinate(int Row, int Column, int Measure);
    internal sealed record ProjectionState(WorkbookPivotProjection Projection, ImmutableArray<Group> RowGroups,
        ImmutableArray<Group> ColumnGroups, ImmutableArray<PivotRow> RowLines, int FilterRows, int FirstHeaderRow,
        int HeaderRows, int LabelColumns, Dictionary<CellAddress, Coordinate> Coordinates, WorkbookPivotCache LayoutCache,
        ImmutableArray<WorkbookPivotSourceRecord> SelectedRecords);

    private static int HeaderRowsFor(WorkbookPivotDefinition definition) =>
        (definition.ColumnFields.IsEmpty ? 0 : FirstHeaderRowFor(definition)) +
        Math.Max(1, definition.ColumnFields.Length + (definition.Measures.Length > 1 ? 1 : 0));

    internal static ProjectionState Project(WorkbookPivotDefinition definition, WorkbookPivotCache cache,
        WorkbookPivotNativeView? view = null, bool rebuildOrder = false, PivotDateLayout? dates = null,
        ImmutableArray<WorkbookSlicerCriterion> slicerCriteria = default)
    {
        var raw = cache;
        dates ??= PrepareDates(definition.DateGroups, cache);
        var layout = IncludeCalculatedFields(definition, dates.Values);
        if (!IsDefinitionValid(definition, cache, dates, layout)) throw new WorksheetPivotException("透视表的源、字段、计算方式或名称无效。");
        var calculations = PrepareCalculatedFields(definition, cache, layout);
        var items = PrepareCalculatedItems(definition, cache, layout);
        cache = items.IsEmpty ? layout : layout with
        {
            CalculatedItems = [.. items.Select(item => item.Definition with { Formula = item.Canonical })]
        };
        var ordinalDates = DateOrder(dates, view);
        var collapsed = CollapsedByField(definition.CollapsedMembers);
        var rows = new GroupAxis(definition.RowFields, collapsed, ordinalDates);
        var rowLayout = new PivotRows(definition, rows);
        var columns = new GroupAxis(definition.ColumnFields, collapsed, ordinalDates);
        bool totalDown = definition.ColumnTotals && !definition.RowFields.IsEmpty;
        bool totalAcross = definition.RowTotals && !definition.ColumnFields.IsEmpty;
        var filtered = ApplyPivotFilters(definition, cache, raw, calculations, items, view, slicerCriteria);
        PopulateAxis(rows, filtered.Rows, filtered.RowDomain, definition.RowFields.Length);
        PopulateAxis(columns, filtered.Columns, filtered.ColumnDomain, definition.ColumnFields.Length);
        var records = filtered.Values.Select(record => (Source: record, Row: rows.Index(record), Column: columns.Index(record))).ToArray();

        int labels = LabelColumnsFor(definition);
        int measureCount = definition.Measures.Length;
        int headerRows = view?.HeaderRows ?? HeaderRowsFor(definition);
        int firstHeader = view?.FirstHeaderRow ?? FirstHeaderRowFor(definition);
        int filterRows = definition.Filters.IsEmpty ? 0 : definition.Filters.Length + 1;
        var rowRanks = view is null || rebuildOrder
            ? PivotSortRanks(definition, dates, rows, definition.RowFields, definition.ColumnFields, filtered.Values, calculations, cache.Fields) : null;
        var rowOrder = view is null && definition.ReportLayout is not null
            ? rows.InDisplayOrder([], rebuild: true, ranks: rowRanks) : rows.InDisplayOrder(view?.Rows, rebuildOrder, rowRanks);
        var rowLines = rowLayout.Build(rowOrder);
        int outputRows = filterRows + headerRows + rowLines.Length + (totalDown ? 1 : 0);
        int outputColumns = Math.Max(filterRows == 0 ? 1 : 2, labels + (columns.Count + (totalAcross ? 1 : 0)) * measureCount);
        if ((long)outputRows * outputColumns > MaximumOutputCells ||
            outputRows > CellAddress.RowCount - definition.Anchor.Row ||
            outputColumns > CellAddress.ColumnCount - definition.Anchor.Column)
            throw new WorksheetPivotException("透视表输出超出工作表边界或 20,000 个单元格的预算。", definition.Anchor);

        var summaries = new Dictionary<Coordinate, MeasureSummary>();
        var evaluators = definition.Measures.Select(calculations.Measure).ToArray();
        var plans = definition.Measures.Select(measure => PivotValuePlan.Create(definition, measure)).ToArray();
        var subtotalDepths = rowLayout.SubtotalDepths;
        for (int measure = 0; measure < measureCount; measure++)
        {
            var rowRollups = plans[measure].ForRows(rows, subtotalDepths, totalDown);
            var columnRollups = plans[measure].ForColumns(columns, totalAcross);
            var evaluator = evaluators[measure];
            foreach (var (source, row, column) in records)
            {
                var columnSlots = columnRollups.ForGroup(column);
                foreach (int rowSlot in rowRollups.ForGroup(row))
                    foreach (int columnSlot in columnSlots)
                    {
                        var position = new Coordinate(rowSlot, columnSlot, measure);
                        var summary = summaries.GetValueOrDefault(position);
                        evaluator.Add(ref summary, source);
                        summaries[position] = summary;
                    }
            }
            if (evaluator.IsCalculated && !definition.ColumnFields.IsEmpty)
                RetainAcrossErrors(measure, rowRollups, evaluator);
        }

        var range = new CellRange(definition.Anchor, new(definition.Anchor.Row + outputRows - 1, definition.Anchor.Column + outputColumns - 1));
        var data = new FormulaValue[outputRows][];
        for (int index = 0; index < data.Length; index++) data[index] = new FormulaValue[outputColumns];
        var columnRanks = view is null || rebuildOrder
            ? PivotSortRanks(definition, dates, columns, definition.ColumnFields, definition.RowFields, filtered.Values, calculations, cache.Fields) : null;
        var columnOrder = columns.InDisplayOrder(view?.Columns, rebuildOrder, columnRanks);
        var rowGroups = rowOrder.Select(index => rows.Groups[index]).ToImmutableArray();
        var columnGroups = columnOrder.Select(index => columns.Groups[index]).ToImmutableArray();
        var points = new Dictionary<CellAddress, Coordinate>();
        for (int index = 0; index < definition.Filters.Length; index++)
        {
            var filter = definition.Filters[index];
            data[index][0] = FormulaValue.String(cache.Fields[filter.Field]);
            data[index][1] = filter.AllMembers ? FormulaValue.String("(All)") : Label(filter.Member);
        }
        if (firstHeader > 0 && !definition.ColumnFields.IsEmpty)
        {
            var caption = data[filterRows + firstHeader - 1];
            if (definition.ReportLayout is not null && measureCount == 1)
                caption[0] = FormulaValue.String(Caption(definition.Measures[0], cache.Fields));
            if (definition.ReportLayout?.Form == WorkbookPivotReportForm.Compact && labels < outputColumns)
                caption[labels] = FormulaValue.String("Column Labels");
            else
                for (int field = 0; field < definition.ColumnFields.Length && labels + field < outputColumns; field++)
                    caption[labels + field] = FormulaValue.String(cache.Fields[definition.ColumnFields[field]]);
        }
        var heading = data[filterRows + headerRows - 1];
        if (definition.RowFields.IsEmpty) heading[0] = FormulaValue.String("Total");
        else if (definition.ReportLayout?.Form == WorkbookPivotReportForm.Compact) heading[0] = FormulaValue.String("Row Labels");
        else
            for (int label = 0; label < definition.RowFields.Length; label++)
                heading[label] = FormulaValue.String(cache.Fields[definition.RowFields[label]]);
        for (int column = 0; column < columns.Count + (totalAcross ? 1 : 0); column++)
        {
            bool grand = column == columns.Count;
            for (int measure = 0; measure < measureCount; measure++)
            {
                int offset = labels + column * measureCount + measure;
                if (grand) data[filterRows + firstHeader][offset] = FormulaValue.String("Grand Total");
                else
                {
                    var key = columnGroups[column].Key;
                    for (int field = 0; field < key.Length; field++)
                        data[filterRows + firstHeader + field][offset] = Label(key[field]);
                }
                if (definition.ColumnFields.IsEmpty || measureCount > 1)
                    heading[offset] = FormulaValue.String(Caption(definition.Measures[measure], cache.Fields));
            }
        }
        ImmutableArray<FormulaValue> previousRow = [];
        for (int row = 0; row < rowLines.Length + (totalDown ? 1 : 0); row++)
        {
            bool grand = row == rowLines.Length;
            var line = data[filterRows + headerRows + row];
            if (grand) line[0] = FormulaValue.String("Grand Total");
            else
            {
                var item = rowLines[row];
                rowLayout.Labels(item, previousRow, line);
                if (item.Kind != PivotRowKind.Subtotal) previousRow = item.Key;
            }
            int? rowSummary = grand ? rows.GrandSummary : rowLines[row].Summary;
            if (rowSummary is not { } summaryRow) continue;
            var rowPath = grand ? [] : rowLines[row].Key;
            for (int column = 0; column < columns.Count + (totalAcross ? 1 : 0); column++)
            {
                bool lastColumn = column == columns.Count;
                var columnPath = lastColumn ? [] : columnGroups[column].Key;
                int summaryColumn = lastColumn ? columns.GrandSummary : columnOrder[column];
                for (int measure = 0; measure < measureCount; measure++)
                {
                    int outputColumn = labels + column * measureCount + measure;
                    var summaryKey = new Coordinate(summaryRow, summaryColumn, measure);
                    line[outputColumn] = plans[measure].ValueAt(evaluators[measure], summaries, summaryKey,
                        rows, rowPath, columns, columnPath);
                    points.Add(new(range.Top + filterRows + headerRows + row, range.Left + outputColumn),
                        new(grand ? -1 : row, lastColumn ? -1 : column, measure));
                }
            }
        }

        return new(new(range, [.. data.Select(row => row.ToImmutableArray())]), rowGroups, columnGroups, rowLines,
            filterRows, firstHeader, headerRows, labels, points, cache, filtered.Values);

        void PopulateAxis(GroupAxis axis, ImmutableArray<WorkbookPivotSourceRecord> source, PivotMissingAxis? missing, int depth)
        {
            if (missing is not null)
                foreach (var key in missing.Paths(depth, collapsed)) axis.Index(key);
            else if (source != filtered.Values)
                foreach (var record in source) axis.Index(record);
        }

        void RetainAcrossErrors(int measure, PivotAxisRollups rollups, PivotCalculatedFields.MeasurePlan evaluator)
        {
            // Excel carries errors in a displayed row's across-column total into its parent totals.
            foreach (int row in rowOrder)
            {
                var position = new Coordinate(row, columns.GrandSummary, measure);
                if (!summaries.TryGetValue(position, out var summary)) continue;
                var error = evaluator.Result(summary);
                if (error.Kind != FormulaValueKind.Error) continue;
                foreach (int slot in rollups.ForGroup(row))
                {
                    if (slot == row) continue;
                    var parent = position with { Row = slot };
                    if (!summaries.TryGetValue(parent, out var total) || total.AcrossError is not null) continue;
                    total.AcrossError = error;
                    summaries[parent] = total;
                }
            }
        }
    }

    private static readonly MemberComparer Members = new();

    private static FormulaValue Label(FormulaValue value) => value.Kind == FormulaValueKind.Blank ? FormulaValue.String("(blank)") : value;

    private static bool PassesFilters(WorkbookPivotSourceRecord record, ImmutableArray<WorkbookPivotFilter> filters)
    {
        foreach (var filter in filters)
            if (!filter.AllMembers && !Members.Equals(record.Values[filter.Field], filter.Member)) return false;
        return true;
    }

    internal sealed class MemberComparer : IEqualityComparer<FormulaValue>, IEqualityComparer<ImmutableArray<FormulaValue>>
    {
        public bool Equals(FormulaValue left, FormulaValue right) =>
            left.Kind == right.Kind && left.Number == right.Number && StringComparer.OrdinalIgnoreCase.Equals(left.Text, right.Text);

        public int GetHashCode(FormulaValue value) =>
            HashCode.Combine(value.Kind, value.Number, value.Text is { } text ? StringComparer.OrdinalIgnoreCase.GetHashCode(text) : 0);

        public bool Equals(ImmutableArray<FormulaValue> left, ImmutableArray<FormulaValue> right)
        {
            if (left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (!Equals(left[index], right[index])) return false;
            return true;
        }

        public int GetHashCode(ImmutableArray<FormulaValue> values)
        {
            var hash = new HashCode();
            foreach (var value in values) hash.Add(value, this);
            return hash.ToHashCode();
        }

        internal bool Equals(ImmutableArray<FormulaValue> key, WorkbookPivotSourceRecord record, ImmutableArray<int> fields)
        {
            for (int index = 0; index < key.Length; index++)
                if (!Equals(key[index], record.Values[fields[index]])) return false;
            return true;
        }
    }

    private sealed class GroupAxis
    {
        private readonly ImmutableArray<int> _fields;
        private readonly Dictionary<int, HashSet<FormulaValue>> _collapsed;
        private readonly IReadOnlyDictionary<int, Dictionary<FormulaValue, int>>? _dateOrder;
        private readonly Dictionary<ImmutableArray<FormulaValue>, int> _indices = new(Members);
        private readonly Dictionary<ImmutableArray<FormulaValue>, int> _prefixes = new(Members);

        internal GroupAxis(ImmutableArray<int> fields, Dictionary<int, HashSet<FormulaValue>> collapsed,
            IReadOnlyDictionary<int, Dictionary<FormulaValue, int>>? dateOrder)
        {
            _fields = fields;
            _collapsed = collapsed;
            _dateOrder = dateOrder;
            if (fields.IsEmpty)
            {
                Groups.Add(new([]));
                _indices.Add([], 0);
            }
        }

        internal List<Group> Groups { get; } = [];
        internal int Count => Groups.Count;
        internal int GrandSummary => _fields.IsEmpty ? 0 : -1;

        internal int SummaryAt(ImmutableArray<FormulaValue> path, int depth, int group)
        {
            if (depth == path.Length) return group;
            if (depth == 0) return GrandSummary;
            var key = path[..depth];
            if (_prefixes.TryGetValue(key, out int summary)) return summary;
            summary = -2 - _prefixes.Count;
            _prefixes.Add(key, summary);
            return summary;
        }

        internal int Index(WorkbookPivotSourceRecord record)
        {
            if (_fields.IsEmpty) return 0;
            var values = ImmutableArray.CreateBuilder<FormulaValue>(_fields.Length);
            foreach (int field in _fields)
            {
                var value = record.Values[field];
                values.Add(value);
                if (_collapsed.TryGetValue(field, out var members) && members.Contains(value)) break;
            }
            return Index(values.ToImmutable());
        }

        internal int Index(ImmutableArray<FormulaValue> key)
        {
            if (_indices.TryGetValue(key, out int index)) return index;
            index = Groups.Count;
            Groups.Add(new(key));
            _indices.Add(key, index);
            return index;
        }

        internal int[] InDisplayOrder(ImmutableArray<ImmutableArray<FormulaValue>>? saved, bool rebuild,
            Dictionary<ImmutableArray<FormulaValue>, int>? ranks = null)
        {
            if (saved is not { } order)
                return ranks is not null || _dateOrder is not null && _fields.Any(_dateOrder.ContainsKey)
                    ? PreserveParentOrder([], ranks) : Enumerable.Range(0, Count).ToArray();
            if (rebuild) return PreserveParentOrder(order, ranks);
            if (order.Length != Count) throw new WorksheetPivotException("源透视表的显示分组与缓存不一致。");
            var seen = new HashSet<int>();
            var result = new int[Count];
            for (int position = 0; position < result.Length; position++)
            {
                if (!_indices.TryGetValue(order[position], out int index) || !seen.Add(index))
                    throw new WorksheetPivotException("源透视表的显示分组与缓存不一致。");
                result[position] = index;
            }
            return result;
        }

        private int[] PreserveParentOrder(ImmutableArray<ImmutableArray<FormulaValue>> order, Dictionary<ImmutableArray<FormulaValue>, int>? overrides)
        {
            var ranks = new Dictionary<ImmutableArray<FormulaValue>, int>(Members);
            foreach (var key in order)
                for (int length = 1; length <= key.Length; length++)
                    ranks.TryAdd(key[..length], ranks.Count);
            var priorities = new int[Count][];
            for (int index = 0; index < priorities.Length; index++)
            {
                var key = Groups[index].Key;
                var path = new int[key.Length];
                for (int child = 0; child < path.Length; child++)
                {
                    var prefix = key[..(child + 1)];
                    if (!ranks.TryGetValue(prefix, out int rank)) ranks.Add(prefix, rank = ranks.Count);
                    if (overrides?.TryGetValue(prefix, out int sorted) == true) rank = sorted;
                    else if (_dateOrder?.TryGetValue(_fields[child], out var dates) == true)
                        rank = dates.TryGetValue(key[child], out int chronological) ? chronological : dates.Count + rank;
                    path[child] = rank;
                }
                priorities[index] = path;
            }
            var result = Enumerable.Range(0, Count).ToArray();
            Array.Sort(result, (left, right) => priorities[left].AsSpan().SequenceCompareTo(priorities[right]));
            return result;
        }
    }

    private struct Summary
    {
        private int _nonblank, _numeric;
        private double _sum;
        private FormulaValue? _error;

        internal void Add(FormulaValue value)
        {
            if (value.Kind != FormulaValueKind.Blank) _nonblank++;
            if (value.Kind == FormulaValueKind.Error) _error ??= value;
            if (value.Kind != FormulaValueKind.Number) return;
            _numeric++;
            _sum += value.Number;
        }

        internal readonly FormulaValue Result(WorkbookPivotAggregate aggregate) => aggregate switch
        {
            WorkbookPivotAggregate.Count => FormulaValue.Numeric(_nonblank),
            WorkbookPivotAggregate.Average => _error ?? (_numeric == 0 ? FormulaValue.Error("#DIV/0!") : FormulaValue.Numeric(_sum / _numeric)),
            _ => _error ?? (_nonblank == 0 ? FormulaValue.Blank : FormulaValue.Numeric(_sum))
        };
    }
}
