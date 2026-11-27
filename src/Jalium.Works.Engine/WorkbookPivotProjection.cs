using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class WorkbookPivots
{
    internal sealed record Group(ImmutableArray<FormulaValue> Key);
    internal readonly record struct Coordinate(int Row, int Column, int Measure);
    internal sealed record ProjectionState(WorkbookPivotProjection Projection, ImmutableArray<Group> RowGroups,
        ImmutableArray<Group> ColumnGroups, int FilterRows, int HeaderRows, int LabelColumns, Dictionary<CellAddress, Coordinate> Coordinates);

    internal static ProjectionState Project(WorkbookPivotDefinition definition, WorkbookPivotCache cache)
    {
        if (!IsDefinitionValid(definition, cache)) throw new WorksheetPivotException("透视表的源、字段、计算方式或名称无效。");
        var rows = new GroupAxis(definition.RowFields);
        var columns = new GroupAxis(definition.ColumnFields);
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
        int headerRows = Math.Max(1, definition.ColumnFields.Length + (measureCount > 1 ? 1 : 0));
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
        var points = new Dictionary<CellAddress, Coordinate>();
        for (int index = 0; index < definition.Filters.Length; index++)
        {
            var filter = definition.Filters[index];
            data[index][0] = FormulaValue.String(cache.Fields[filter.Field]);
            data[index][1] = Label(filter.Member);
        }
        var heading = data[filterRows + headerRows - 1];
        for (int label = 0; label < definition.RowFields.Length; label++) heading[label] = FormulaValue.String(cache.Fields[definition.RowFields[label]]);
        if (definition.RowFields.IsEmpty) heading[0] = FormulaValue.String("Total");
        for (int column = 0; column < columns.Count + (totalAcross ? 1 : 0); column++)
        {
            bool grand = column == columns.Count;
            for (int measure = 0; measure < measureCount; measure++)
            {
                int offset = labels + column * measureCount + measure;
                if (grand) data[filterRows][offset] = FormulaValue.String("Grand Total");
                else for (int field = 0; field < definition.ColumnFields.Length; field++)
                    data[filterRows + field][offset] = Label(columns.Groups[column].Key[field]);
                if (definition.ColumnFields.IsEmpty || measureCount > 1)
                    heading[offset] = FormulaValue.String(Caption(definition.Measures[measure], cache.Fields));
            }
        }
        for (int row = 0; row < rows.Count + (totalDown ? 1 : 0); row++)
        {
            bool grand = row == rows.Count;
            var line = data[filterRows + headerRows + row];
            if (grand) line[0] = FormulaValue.String("Grand Total");
            else for (int field = 0; field < definition.RowFields.Length; field++)
                line[field] = Label(rows.Groups[row].Key[field]);
            for (int column = 0; column < columns.Count + (totalAcross ? 1 : 0); column++)
            {
                for (int measure = 0; measure < measureCount; measure++)
                {
                    int outputColumn = labels + column * measureCount + measure;
                    var position = new Coordinate(grand ? -1 : row, column == columns.Count ? -1 : column, measure);
                    if (summaries.TryGetValue(position, out var summary))
                        line[outputColumn] = summary.Result(definition.Measures[measure].Aggregate);
                    points.Add(new(range.Top + filterRows + headerRows + row, range.Left + outputColumn), position);
                }
            }
        }

        return new(new(range, [.. data.Select(row => row.ToImmutableArray())]), [.. rows.Groups], [.. columns.Groups],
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
            if (!Members.Equals(record.Values[filter.Field], filter.Member)) return false;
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
        private readonly Dictionary<ImmutableArray<FormulaValue>, int> _indices = new(Members);

        internal GroupAxis(ImmutableArray<int> fields)
        {
            _fields = fields;
            if (fields.IsEmpty) Groups.Add(new([]));
        }

        internal List<Group> Groups { get; } = [];
        internal int Count => Groups.Count;

        internal int Index(WorkbookPivotSourceRecord record)
        {
            if (_fields.IsEmpty) return 0;
            var key = _fields.Select(field => record.Values[field]).ToImmutableArray();
            if (_indices.TryGetValue(key, out int index)) return index;
            index = Groups.Count;
            Groups.Add(new(key));
            _indices.Add(key, index);
            return index;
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
