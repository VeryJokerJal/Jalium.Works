using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

public static partial class WorkbookDataConnections
{
    private static ImmutableArray<WorkbookDataDiagnostic> RunTransform(WorkbookDataStep step, QueryReferences references,
        ref QueryData data, CancellationToken token)
    {
        var issues = ImmutableArray.CreateBuilder<WorkbookDataDiagnostic>();
        try
        {
            data = step.Kind switch
            {
                WorkbookDataStepKind.Append => AppendRows(data, references.Read(step.AppendConnectionId!.Value, token), token),
                WorkbookDataStepKind.Merge => MergeRows(data, references.Read(step.Merge!.ConnectionId, token), step, token),
                WorkbookDataStepKind.Group => GroupRows(data, step, issues, token),
                WorkbookDataStepKind.Pivot => PivotRows(data, step.Columns[0], step.Pivot!, issues, token),
                WorkbookDataStepKind.Unpivot => UnpivotRows(data, step, token),
                WorkbookDataStepKind.AddColumn => AddQueryColumn(data, step.Columns[0], step.Expression!, issues, token),
                _ => throw new InvalidDataException("查询变换类型无效。")
            };
        }
        catch (Exception error) when (error is InvalidDataException or FormatException)
        {
            Report(issues, 0, "", error.Message);
        }
        return issues.DrainToImmutable();
    }

    private static QueryData AppendRows(QueryData left, QueryData right, CancellationToken token)
    {
        var names = left.Names.AddRange(right.Names.Where(name => !left.Names.Contains(name, StringComparer.OrdinalIgnoreCase)));
        var leftColumns = names.Select(name => left.Names.IndexOf(name, StringComparer.OrdinalIgnoreCase)).ToArray();
        var rightColumns = names.Select(name => right.Names.IndexOf(name, StringComparer.OrdinalIgnoreCase)).ToArray();
        var leftSchema = left.Schema(token);
        var rightSchema = right.Schema(token);
        var types = Enumerable.Range(0, names.Length).Select(index => CombineTypes(
            leftColumns[index] < 0 ? WorkbookDataType.Blank : leftSchema[leftColumns[index]].Type,
            rightColumns[index] < 0 ? WorkbookDataType.Blank : rightSchema[rightColumns[index]].Type)).ToImmutableArray();
        var output = new QueryOutput(names, types);
        Add(left, leftColumns);
        Add(right, rightColumns);
        return output.Build();

        void Add(QueryData input, int[] indexes)
        {
            foreach (var row in input.Rows)
                output.Add([.. indexes.Select(index => index < 0 ? FormulaValue.Blank : row[index])], token);
        }
    }

    private static QueryData MergeRows(QueryData left, QueryData right, WorkbookDataStep step, CancellationToken token)
    {
        var match = step.Merge!;
        var leftKeys = SelectIndexes(left, step.Columns);
        var rightKeys = SelectIndexes(right, match.RightKeys);
        return match.JoinKind switch
        {
            WorkbookDataJoinKind.LeftAnti => FilterJoin(left, leftKeys, right, rightKeys, keepMatches: false, token),
            WorkbookDataJoinKind.RightAnti => FilterJoin(right, rightKeys, left, leftKeys, keepMatches: false, token),
            WorkbookDataJoinKind.LeftSemi => FilterJoin(left, leftKeys, right, rightKeys, keepMatches: true, token),
            WorkbookDataJoinKind.RightSemi => FilterJoin(right, rightKeys, left, leftKeys, keepMatches: true, token),
            _ => JoinBoth(left, leftKeys, right, rightKeys, match, token)
        };
    }

    private static QueryData FilterJoin(QueryData input, int[] keys, QueryData other, int[] otherKeys, bool keepMatches,
        CancellationToken token)
    {
        var lookup = new HashSet<ImmutableArray<FormulaValue>>(QueryKeyComparer.Instance);
        foreach (var row in other.Rows)
        {
            token.ThrowIfCancellationRequested();
            lookup.Add(RowKey(row, otherKeys));
        }
        var output = new QueryOutput(input.Names, Types(input, token));
        foreach (var row in input.Rows)
        {
            token.ThrowIfCancellationRequested();
            if (lookup.Contains(RowKey(row, keys)) == keepMatches) output.Add(row, token);
        }
        return output.Build();
    }

    private static QueryData JoinBoth(QueryData left, int[] leftKeys, QueryData right, int[] rightKeys,
        WorkbookDataMergeOptions settings, CancellationToken token)
    {
        var expand = settings.ExpandColumns.IsDefault
            ? Enumerable.Range(0, right.Names.Length).Where(index => !rightKeys.Contains(index)).ToArray()
            : SelectIndexes(right, settings.ExpandColumns);
        var used = left.Names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = left.Names.ToBuilder();
        foreach (int index in expand)
        {
            string column = right.Names[index];
            string prefix = settings.Prefix ?? (used.Contains(column) ? "Right." : "");
            var name = prefix + column;
            if (!used.Add(name)) throw new InvalidDataException($"合并后的列「{name}」重复，请修改右侧前缀或展开列。");
            names.Add(name);
        }

        bool keepLeft = settings.JoinKind is WorkbookDataJoinKind.LeftOuter or WorkbookDataJoinKind.FullOuter;
        bool keepRight = settings.JoinKind is WorkbookDataJoinKind.RightOuter or WorkbookDataJoinKind.FullOuter;
        var leftTypes = Types(left, token).ToBuilder();
        var rightTypes = Types(right, token);
        if (keepRight)
            for (int key = 0; key < leftKeys.Length; key++)
                leftTypes[leftKeys[key]] = CombineTypes(leftTypes[leftKeys[key]], rightTypes[rightKeys[key]]);
        var output = new QueryOutput(names.ToImmutable(), [.. leftTypes, .. expand.Select(index => rightTypes[index])]);
        var lookup = new Dictionary<ImmutableArray<FormulaValue>, List<int>>(QueryKeyComparer.Instance);
        for (int index = 0; index < right.Rows.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var key = RowKey(right.Rows[index], rightKeys);
            if (!lookup.TryGetValue(key, out var matches)) lookup.Add(key, matches = []);
            matches.Add(index);
        }

        var matched = new bool[right.Rows.Length];
        var emptyRight = new FormulaValue[expand.Length];
        foreach (var row in left.Rows)
        {
            token.ThrowIfCancellationRequested();
            if (lookup.TryGetValue(RowKey(row, leftKeys), out var matches))
            {
                foreach (int index in matches)
                {
                    matched[index] = true;
                    var rightRow = right.Rows[index];
                    output.Add([.. row, .. expand.Select(column => rightRow[column])], token);
                }
            }
            else if (keepLeft) output.Add([.. row, .. emptyRight], token);
        }
        if (keepRight)
            for (int index = 0; index < right.Rows.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                if (matched[index]) continue;
                var rightRow = right.Rows[index];
                var leftRow = new FormulaValue[left.Names.Length];
                for (int key = 0; key < leftKeys.Length; key++) leftRow[leftKeys[key]] = rightRow[rightKeys[key]];
                output.Add([.. leftRow, .. expand.Select(column => rightRow[column])], token);
            }
        return output.Build();
    }

    private static QueryData GroupRows(QueryData data, WorkbookDataStep step,
        ImmutableArray<WorkbookDataDiagnostic>.Builder issues, CancellationToken token)
    {
        var keys = SelectIndexes(data, step.Columns);
        var aggregates = step.Aggregates;
        var indexes = aggregates.Select(item => item.Column is { } column ? SelectIndex(data, column) : -1).ToArray();
        var types = Types(data, token);
        var output = new QueryOutput([.. keys.Select(index => data.Names[index]), .. aggregates.Select(item => item.Name)],
            [.. keys.Select(index => types[index]), .. aggregates.Select((item, index) =>
                AggregateType(item.Kind, indexes[index] < 0 ? WorkbookDataType.Blank : types[indexes[index]]))]);
        var groups = new Dictionary<ImmutableArray<FormulaValue>, QueryAggregate[]>(QueryKeyComparer.Instance);
        var order = new List<ImmutableArray<FormulaValue>>();
        for (int rowIndex = 0; rowIndex < data.Rows.Length; rowIndex++)
        {
            token.ThrowIfCancellationRequested();
            var row = data.Rows[rowIndex];
            var key = RowKey(row, keys);
            if (!groups.TryGetValue(key, out var values))
            {
                output.CheckRowCount(order.Count + 1);
                groups.Add(key, values = new QueryAggregate[aggregates.Length]);
                order.Add(key);
            }
            for (int i = 0; i < aggregates.Length; i++)
            {
                var aggregate = aggregates[i];
                values[i].Add(aggregate.Kind, indexes[i] < 0 ? FormulaValue.Blank : row[indexes[i]], issues,
                    data.FirstSourceRow + rowIndex, aggregate.Column ?? aggregate.Name);
            }
        }
        foreach (var key in order)
        {
            var values = groups[key];
            output.Add([.. key, .. aggregates.Select((aggregate, index) => values[index].Result(aggregate.Kind, issues, aggregate.Name))],
                token);
        }
        return output.Build();
    }

    private static QueryData PivotRows(QueryData data, string attributeName, WorkbookDataPivotOptions settings,
        ImmutableArray<WorkbookDataDiagnostic>.Builder issues, CancellationToken token)
    {
        int attribute = SelectIndex(data, attributeName);
        int value = SelectIndex(data, settings.ValueColumn);
        var retained = Enumerable.Range(0, data.Names.Length).Where(index => index != attribute && index != value).ToArray();
        var labels = settings.Values.IsDefault ? new List<string>() : [.. settings.Values];
        var columns = labels.Select((label, index) => (label, index)).ToDictionary(item => item.label, item => item.index, StringComparer.Ordinal);
        var groups = new Dictionary<ImmutableArray<FormulaValue>, Dictionary<int, PivotCell>>(QueryKeyComparer.Instance);
        var order = new List<ImmutableArray<FormulaValue>>();
        for (int index = 0; index < data.Rows.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var row = data.Rows[index];
            int sourceRow = data.FirstSourceRow + index;
            if (row[attribute] is not { Kind: FormulaValueKind.Text, Text: { } name } || !ValidName(name))
            {
                Report(issues, sourceRow, attributeName, "透视列须包含有效的文本列名。");
                continue;
            }
            var key = RowKey(row, retained);
            if (!groups.TryGetValue(key, out var cells))
            {
                groups.Add(key, cells = []);
                order.Add(key);
            }
            if (!columns.TryGetValue(name, out int destination))
            {
                if (!settings.Values.IsDefault)
                {
                    CheckSize(retained.Length + labels.Count, order.Count);
                    continue;
                }
                destination = labels.Count;
                columns.Add(name, destination);
                labels.Add(name);
            }

            CheckSize(retained.Length + labels.Count, order.Count);
            var present = cells.TryGetValue(destination, out var cell);
            if (settings.Aggregate is { } kind) cell.Aggregate.Add(kind, row[value], issues, sourceRow, settings.ValueColumn);
            else if (present) Report(issues, sourceRow, attributeName, $"「{name}」在此分组中有多个值，请选择汇总方式。");
            else cell.Value = row[value];
            cells[destination] = cell;
        }

        if (labels.Count == 0) throw new InvalidDataException("没有可生成的透视列。可以指定固定列值。");
        var types = Types(data, token);
        var outputType = settings.Aggregate is { } aggregate ? AggregateType(aggregate, types[value]) : types[value];
        var output = new QueryOutput([.. retained.Select(index => data.Names[index]), .. labels],
            [.. retained.Select(index => types[index]), .. labels.Select(_ => outputType)]);
        foreach (var key in order)
        {
            var cells = groups[key];
            var row = new FormulaValue[retained.Length + labels.Count];
            key.CopyTo(row);
            foreach (var (index, cell) in cells)
                row[retained.Length + index] = settings.Aggregate is { } kind ? cell.Aggregate.Result(kind, issues, labels[index]) : cell.Value;
            output.Add([.. row], token);
        }
        return output.Build();
    }

    private static QueryData UnpivotRows(QueryData data, WorkbookDataStep step, CancellationToken token)
    {
        var settings = step.Unpivot!;
        var selected = SelectIndexes(data, step.Columns);
        var remaining = Enumerable.Range(0, data.Names.Length).Where(index => !selected.Contains(index)).ToArray();
        var expanded = settings.OtherColumns ? remaining : selected;
        var keys = settings.OtherColumns ? selected : remaining;
        if (expanded.Length == 0) throw new InvalidDataException("请选择至少一个要逆透视的列。");

        var types = Types(data, token);
        var valueType = expanded.Aggregate(WorkbookDataType.Blank, (type, index) => CombineTypes(type, types[index]));
        var output = new QueryOutput([.. keys.Select(index => data.Names[index]), settings.AttributeColumn, settings.ValueColumn],
            [.. keys.Select(index => types[index]), WorkbookDataType.Text, valueType]);
        foreach (var row in data.Rows)
        {
            token.ThrowIfCancellationRequested();
            var values = RowKey(row, keys);
            foreach (int index in expanded)
                if (row[index].Kind != FormulaValueKind.Blank)
                    output.Add([.. values, FormulaValue.String(data.Names[index]), row[index]], token);
        }
        return output.Build();
    }

    private static QueryData AddQueryColumn(QueryData data, string name, string expression,
        ImmutableArray<WorkbookDataDiagnostic>.Builder issues, CancellationToken token)
    {
        var output = new QueryOutput(data.Names.Add(name), Types(data, token).Add(WorkbookDataType.Blank), data.FirstSourceRow);
        output.CheckRowCount(data.Rows.Length);
        var calculate = WorkbookQueryExpression.Parse(expression, data.Names);
        for (int index = 0; index < data.Rows.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var row = data.Rows[index];
            FormulaValue value;
            try
            {
                value = calculate(row);
                _ = DataValueSize(value);
            }
            catch (InvalidDataException error)
            {
                Report(issues, data.FirstSourceRow + index, name, error.Message);
                value = FormulaValue.Blank;
            }
            output.Add(row.Add(value), token);
        }
        return output.Build();
    }

    private static int[] SelectIndexes(QueryData data, ImmutableArray<string> columns) =>
        [.. columns.Select(name => SelectIndex(data, name))];

    private static int SelectIndex(QueryData data, string name)
    {
        int index = data.Names.IndexOf(name, StringComparer.OrdinalIgnoreCase);
        if (index < 0) throw new InvalidDataException($"上游来源缺少「{name}」列。请修改查询步骤。");
        return index;
    }

    private static ImmutableArray<FormulaValue> RowKey(ImmutableArray<FormulaValue> row, int[] indexes) =>
        [.. indexes.Select(index => row[index])];

    private static ImmutableArray<WorkbookDataType> Types(QueryData data, CancellationToken token) =>
        [.. data.Schema(token).Select(column => column.Type)];

    private static WorkbookDataType CombineTypes(WorkbookDataType first, WorkbookDataType second) =>
        first == WorkbookDataType.Blank ? second : second == WorkbookDataType.Blank || first == second ? first : WorkbookDataType.Mixed;

    private static WorkbookDataType AggregateType(WorkbookDataAggregateKind kind, WorkbookDataType type) =>
        kind is WorkbookDataAggregateKind.Minimum or WorkbookDataAggregateKind.Maximum ? type : WorkbookDataType.Number;

    private static void Report(ImmutableArray<WorkbookDataDiagnostic>.Builder issues, int row, string column, string message)
    {
        if (issues.Count < MaximumIssues) issues.Add(new(row, column, message));
    }

    private static void CheckSize(int columns, int rows)
    {
        if (columns > MaximumColumns || (long)(rows + 1) * columns > MaximumCells)
            throw new InvalidDataException("步骤结果超出 128 列或 20,000 个单元格的预算。");
    }

    private sealed class QueryOutput
    {
        private readonly ImmutableArray<string> _names;
        private readonly ImmutableArray<WorkbookDataType> _types;
        private readonly int _firstRow;
        private readonly ImmutableArray<ImmutableArray<FormulaValue>>.Builder _rows = ImmutableArray.CreateBuilder<ImmutableArray<FormulaValue>>();
        private long _bytes;

        internal QueryOutput(ImmutableArray<string> names, ImmutableArray<WorkbookDataType> types, int firstRow = 1)
        {
            CheckSize(names.Length, 0);
            if (!ValidNames(names)) throw new InvalidDataException("步骤结果需要唯一且有效的列名。");
            _names = names;
            _types = types;
            _firstRow = firstRow;
            _bytes = names.Sum(name => Encoding.UTF8.GetByteCount(name));
        }

        internal void CheckRowCount(int rows) => CheckSize(_names.Length, rows);

        internal void Add(ImmutableArray<FormulaValue> values, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            CheckRowCount(_rows.Count + 1);
            foreach (var value in values)
            {
                _bytes += DataValueSize(value);
                if (_bytes > MaximumBytes) throw new InvalidDataException("步骤结果超出 4 MiB 预算。");
            }
            _rows.Add(values);
        }

        internal QueryData Build() => new(_names, _rows.DrainToImmutable(), _firstRow, _types);
    }

    private sealed class QueryKeyComparer : IEqualityComparer<ImmutableArray<FormulaValue>>
    {
        internal static readonly QueryKeyComparer Instance = new();

        public bool Equals(ImmutableArray<FormulaValue> left, ImmutableArray<FormulaValue> right) =>
            left.AsSpan().SequenceEqual(right.AsSpan());

        public int GetHashCode(ImmutableArray<FormulaValue> key)
        {
            var hash = new HashCode();
            foreach (var value in key) hash.Add(value);
            return hash.ToHashCode();
        }
    }

    private struct PivotCell
    {
        internal FormulaValue Value;
        internal QueryAggregate Aggregate;
    }

    private struct QueryAggregate
    {
        private int _count;
        private double _number;
        private FormulaValue _extreme;

        internal void Add(WorkbookDataAggregateKind kind, FormulaValue value, ImmutableArray<WorkbookDataDiagnostic>.Builder issues,
            int row, string column)
        {
            if (kind == WorkbookDataAggregateKind.CountRows) { _count++; return; }
            if (value.Kind == FormulaValueKind.Blank) return;
            if (kind == WorkbookDataAggregateKind.CountValues) { _count++; return; }

            if (kind is WorkbookDataAggregateKind.Sum or WorkbookDataAggregateKind.Average)
            {
                if (value.Kind != FormulaValueKind.Number)
                {
                    Report(issues, row, column, "汇总需要数值或空值。");
                    return;
                }
                _count++;
                _number = kind == WorkbookDataAggregateKind.Sum ? _number + value.Number :
                    _number * ((_count - 1d) / _count) + value.Number / _count;
                return;
            }

            if (_count == 0) _extreme = value;
            else if (_extreme.Kind != value.Kind)
            {
                Report(issues, row, column, "最小值和最大值汇总需要一致的列类型。");
                return;
            }
            else
            {
                int order = value.Kind == FormulaValueKind.Text
                    ? StringComparer.Ordinal.Compare(value.Text, _extreme.Text)
                    : value.Number.CompareTo(_extreme.Number);
                if (kind == WorkbookDataAggregateKind.Minimum ? order < 0 : order > 0) _extreme = value;
            }
            _count++;
        }

        internal FormulaValue Result(WorkbookDataAggregateKind kind, ImmutableArray<WorkbookDataDiagnostic>.Builder issues, string column)
        {
            if (kind is WorkbookDataAggregateKind.CountRows or WorkbookDataAggregateKind.CountValues) return FormulaValue.Numeric(_count);
            if (_count == 0) return FormulaValue.Blank;
            if (kind is WorkbookDataAggregateKind.Minimum or WorkbookDataAggregateKind.Maximum) return _extreme;
            if (double.IsFinite(_number)) return FormulaValue.Numeric(_number);
            Report(issues, 0, column, "汇总超出工作表可表示的数值范围。");
            return FormulaValue.Blank;
        }
    }
}
