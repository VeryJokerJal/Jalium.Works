using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

internal sealed class WorkbookConnectorTableBuilder
{
    private readonly ImmutableArray<ImmutableArray<FormulaValue>>.Builder _rows = ImmutableArray.CreateBuilder<ImmutableArray<FormulaValue>>();
    private readonly ImmutableArray<string> _columns;
    private readonly ImmutableArray<WorkbookDataType> _types;
    private long _bytes;

    internal WorkbookConnectorTableBuilder(ImmutableArray<string> columns, ImmutableArray<WorkbookDataType> types = default)
    {
        if (columns.IsDefaultOrEmpty || columns.Length > WorkbookDataConnections.MaximumColumns ||
            columns.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 255) ||
            columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
            throw new InvalidDataException("来源需要唯一、非空的列名，且列数须在查询预算内。");
        _columns = columns;
        _types = types;
        _bytes = columns.Sum(name => Encoding.UTF8.GetByteCount(name));
    }

    internal void Add(ImmutableArray<FormulaValue> row, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (row.Length != _columns.Length || (long)(_rows.Count + 2) * _columns.Length > WorkbookDataConnections.MaximumCells)
            throw new InvalidDataException("来源行列超出查询预算。");
        foreach (var cell in row)
        {
            if (cell.Text is { Length: > 32_767 }) throw new InvalidDataException("来源文本超出单元格长度上限。");
            _bytes += cell.Kind switch
            {
                FormulaValueKind.Text => 1 + Encoding.UTF8.GetByteCount(cell.Text ?? ""),
                FormulaValueKind.Number => 9,
                FormulaValueKind.Boolean => 2,
                _ => 1
            };
            if (_bytes > WorkbookDataConnections.MaximumBytes) throw new InvalidDataException("连接结果超出 4 MiB 预算。");
        }
        _rows.Add(row);
    }

    internal WorkbookDataTable Build() => new(_columns, _rows.DrainToImmutable(), _types);

    internal static FormulaValue Scalar(object? value) => value switch
    {
        null or DBNull => FormulaValue.Blank,
        string text => FormulaValue.String(text),
        char character => FormulaValue.String(character.ToString()),
        bool flag => FormulaValue.Boolean(flag),
        byte or sbyte or short or ushort or int or uint or long or ulong or decimal => Exact(Convert.ToDecimal(value, CultureInfo.InvariantCulture)),
        float number when float.IsFinite(number) => FormulaValue.Numeric(number),
        double number when double.IsFinite(number) => FormulaValue.Numeric(number),
        DateTime date => FormulaValue.String(date.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)),
        DateTimeOffset date => FormulaValue.String(date.ToString("O", CultureInfo.InvariantCulture)),
        DateOnly date => FormulaValue.String(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        TimeOnly time => FormulaValue.String(time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)),
        TimeSpan time => FormulaValue.String(time.ToString("c", CultureInfo.InvariantCulture)),
        Guid id => FormulaValue.String(id.ToString("D")),
        _ => throw new InvalidDataException("数据库结果包含不支持的非标量字段。请在查询中先转换字段。")
    };

    internal static FormulaValue Exact(decimal value)
    {
        string text = value.ToString("G29", CultureInfo.InvariantCulture);
        return text.Count(char.IsAsciiDigit) <= 15 ? FormulaValue.Numeric((double)value) : FormulaValue.String(text);
    }

    internal static WorkbookDataType Hint(Type type) => type == typeof(bool) ? WorkbookDataType.Boolean :
        type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) ||
        type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong) ||
        type == typeof(decimal) || type == typeof(float) || type == typeof(double) ? WorkbookDataType.Number :
        type == typeof(object) ? WorkbookDataType.Blank : WorkbookDataType.Text;
}

internal sealed class WorkbookConnectorTableMerge(bool withFileColumn = false)
{
    private readonly List<string> _columns = [];
    private readonly Dictionary<string, int> _positions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(WorkbookDataTable Table, int[] Positions, string? File)> _parts = [];
    private int _rows;

    internal void Add(WorkbookDataTable source, string? file = null)
    {
        var positions = new int[source.Columns.Length];
        for (int column = 0; column < positions.Length; column++)
        {
            string name = source.Columns[column];
            if (!_positions.TryGetValue(name, out var position))
            {
                position = _columns.Count;
                _positions.Add(name, position);
                _columns.Add(name);
            }
            positions[column] = position;
        }

        _rows += source.Rows.Length;
        int width = _columns.Count + (withFileColumn ? 1 : 0);
        if (width > WorkbookDataConnections.MaximumColumns || (long)(_rows + 1) * width > WorkbookDataConnections.MaximumCells)
            throw new InvalidDataException("合并结果超出查询行列预算。");
        _parts.Add((source, positions, file));
    }

    internal WorkbookDataTable Build(CancellationToken token, ImmutableArray<WorkbookDataColumn> previous = default)
    {
        if (_columns.Count == 0 && !previous.IsDefaultOrEmpty)
            return new([.. previous.Select(column => column.Name)], [], [.. previous.Select(column => column.Type)]);
        if (_columns.Count == 0) throw new InvalidDataException("来源没有可读取的列。");
        if (withFileColumn)
        {
            const string source = "来源文件";
            string name = source;
            for (int number = 2; _positions.ContainsKey(name); number++) name = $"{source} {number}";
            _columns.Add(name);
        }

        var builder = new WorkbookConnectorTableBuilder([.. _columns]);
        foreach (var part in _parts)
            foreach (var row in part.Table.Rows)
            {
                token.ThrowIfCancellationRequested();
                var aligned = new FormulaValue[_columns.Count];
                for (int column = 0; column < row.Length; column++) aligned[part.Positions[column]] = row[column];
                if (withFileColumn) aligned[^1] = FormulaValue.String(part.File!);
                builder.Add([.. aligned], token);
            }
        return builder.Build();
    }
}
