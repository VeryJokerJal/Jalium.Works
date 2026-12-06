using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class WorkbookPivots
{
    internal sealed record Group(ImmutableArray<FormulaValue> Key);
    internal readonly record struct Coordinate(int Row, int Column, int Measure);
    internal sealed record ProjectionState(WorkbookPivotProjection Projection, ImmutableArray<Group> RowGroups,
        ImmutableArray<Group> ColumnGroups, int FilterRows, int HeaderRows, int LabelColumns, Dictionary<CellAddress, Coordinate> Coordinates);

    private static int HeaderRowsFor(WorkbookPivotDefinition definition) =>
        Math.Max(1, definition.ColumnFields.Length + (definition.Measures.Length > 1 ? 1 : 0));

    internal static ProjectionState Project(WorkbookPivotDefinition definition, WorkbookPivotCache cache,
        WorkbookPivotNativeView? view = null, bool rebuildOrder = false)
    {
        if (!IsDefinitionValid(definition, cache)) throw new WorksheetPivotException("透视表的源、字段、计算方式或名称无效。");
        var collapsed = CollapsedByField(definition.CollapsedMembers);
        var rows = new GroupAxis(definition.RowFields, collapsed);
        var columns = new GroupAxis(definition.ColumnFields, collapsed);
        var summaries = new Dictionary<Coordinate, Summary>();
        bool totalDown = definition.ColumnTotals && !definition.RowFields.IsEmpty;
        bool totalAcross = definition.RowTotals && !definition.ColumnFields.IsEmpty;
        foreach (var record in cache.Records)
        {
            if (!record.Values.AsSpan().ContainsAnyValue() || !PassesFilters(record, definition.Filters)) continue;
            int row = rows.Index(record), column = columns.Index(record);
            for (int measure = 0; measure < definition.Measures.Length; measure++)
            {
                var input = record.Values[definition.Measures[measure].Field];
                Add(new(row, column, measure), input);
                if (totalAcross) Add(new(row, -1, measure), input);
                if (totalDown) Add(new(-1, column, measure), input);
                if (totalAcross && totalDown) Add(new(-1, -1, measure), input);
            }
        }

        int labels = Math.Max(1, definition.RowFields.Length);
        int measureCount = definition.Measures.Length;
        int headerRows = view?.HeaderRows ?? HeaderRowsFor(definition);
        int firstHeader = view?.FirstHeaderRow ?? 0;
        int filterRows = definition.Filters.IsEmpty ? 0 : definition.Filters.Length + 1;
        int outputRows = filterRows + headerRows + rows.Count + (totalDown ? 1 : 0);
        int outputColumns = Math.Max(filterRows == 0 ? 1 : 2, labels + (columns.Count + (totalAcross ? 1 : 0)) * measureCount);
        if ((long)outputRows * outputColumns > MaximumOutputCells ||
            outputRows > CellAddress.RowCount - definition.Anchor.Row ||
            outputColumns > CellAddress.ColumnCount - definition.Anchor.Column)
            throw new WorksheetPivotException("透视表输出超出工作表边界或 20,000 个单元格的预算。", definition.Anchor);

        var range = new CellRange(definition.Anchor, new(definition.Anchor.Row + outputRows - 1, definition.Anchor.Column + outputColumns - 1));
        var data = new FormulaValue[outputRows][];
        for (int index = 0; index < data.Length; index++) data[index] = new FormulaValue[outputColumns];
        var rowOrder = rows.InDisplayOrder(view?.Rows, rebuildOrder);
        var columnOrder = columns.InDisplayOrder(view?.Columns, rebuildOrder);
        var rowGroups = rowOrder.Select(index => rows.Groups[index]).ToImmutableArray();
        var columnGroups = columnOrder.Select(index => columns.Groups[index]).ToImmutableArray();
        var points = new Dictionary<CellAddress, Coordinate>();
        for (int index = 0; index < definition.Filters.Length; index++)
        {
            var filter = definition.Filters[index];
            data[index][0] = FormulaValue.String(cache.Fields[filter.Field]);
            data[index][1] = filter.AllMembers ? FormulaValue.String("(All)") : Label(filter.Member);
        }
        if (firstHeader > 0)
            for (int field = 0; field < definition.ColumnFields.Length && labels + field < outputColumns; field++)
                data[filterRows + firstHeader - 1][labels + field] = FormulaValue.String(cache.Fields[definition.ColumnFields[field]]);
        var heading = data[filterRows + headerRows - 1];
        for (int label = 0; label < definition.RowFields.Length; label++) heading[label] = FormulaValue.String(cache.Fields[definition.RowFields[label]]);
        if (definition.RowFields.IsEmpty) heading[0] = FormulaValue.String("Total");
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
        for (int row = 0; row < rows.Count + (totalDown ? 1 : 0); row++)
        {
            bool grand = row == rows.Count;
            var line = data[filterRows + headerRows + row];
            if (grand) line[0] = FormulaValue.String("Grand Total");
            else
            {
                var key = rowGroups[row].Key;
                for (int field = 0; field < key.Length; field++) line[field] = Label(key[field]);
            }
            for (int column = 0; column < columns.Count + (totalAcross ? 1 : 0); column++)
            {
                for (int measure = 0; measure < measureCount; measure++)
                {
                    int outputColumn = labels + column * measureCount + measure;
                    bool lastColumn = column == columns.Count;
                    var summaryKey = new Coordinate(grand ? -1 : rowOrder[row], lastColumn ? -1 : columnOrder[column], measure);
                    if (summaries.TryGetValue(summaryKey, out var summary))
                        line[outputColumn] = summary.Result(definition.Measures[measure].Aggregate);
                    points.Add(new(range.Top + filterRows + headerRows + row, range.Left + outputColumn),
                        new(grand ? -1 : row, lastColumn ? -1 : column, measure));
                }
            }
        }

        return new(new(range, [.. data.Select(row => row.ToImmutableArray())]), rowGroups, columnGroups,
            filterRows, headerRows, labels, points);

        void Add(Coordinate position, FormulaValue value)
        {
            var summary = summaries.GetValueOrDefault(position);
            summary.Add(value);
            summaries[position] = summary;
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
        private readonly Dictionary<ImmutableArray<FormulaValue>, int> _indices = new(Members);

        internal GroupAxis(ImmutableArray<int> fields, Dictionary<int, HashSet<FormulaValue>> collapsed)
        {
            _fields = fields;
            _collapsed = collapsed;
            if (fields.IsEmpty)
            {
                Groups.Add(new([]));
                _indices.Add([], 0);
            }
        }

        internal List<Group> Groups { get; } = [];
        internal int Count => Groups.Count;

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
            var key = values.ToImmutable();
            if (_indices.TryGetValue(key, out int index)) return index;
            index = Groups.Count;
            Groups.Add(new(key));
            _indices.Add(key, index);
            return index;
        }

        internal int[] InDisplayOrder(ImmutableArray<ImmutableArray<FormulaValue>>? saved, bool rebuild)
        {
            if (saved is not { } order) return Enumerable.Range(0, Count).ToArray();
            if (rebuild) return PreserveParentOrder(order);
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

        private int[] PreserveParentOrder(ImmutableArray<ImmutableArray<FormulaValue>> order)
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
            _ => _error ?? FormulaValue.Numeric(_sum)
        };
    }
}
