using System.Collections.Immutable;
using System.Text;
using System.Xml;
using Jalium.Works.Engine;

namespace Jalium.Works.Visio;

/// <summary>A bounded snapshot supplied by the caller. No location in a drawing is ever opened automatically.</summary>
public sealed class DiagramTable
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly Dictionary<string, int> _columnIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _rowIndex = new(StringComparer.Ordinal);

    public string Source { get; }
    public ImmutableArray<string> Columns { get; }
    public ImmutableArray<ImmutableArray<string>> Rows { get; }
    public string KeyColumn { get; }
    public int KeyIndex { get; }

    private DiagramTable(string source, IEnumerable<IReadOnlyList<string>> records, string? keyColumn, CancellationToken token)
    {
        ValidateSource(source);
        Source = source;
        token.ThrowIfCancellationRequested();
        using var input = records.GetEnumerator();
        if (!input.MoveNext() || input.Current is not { Count: > 1 and <= 64 } header)
            throw new InvalidDataException("首行需要包含 2 至 64 个列名。");
        Columns = [.. header];
        for (int i = 0; i < Columns.Length; i++)
        {
            string name = Columns[i];
            ValidateName(name);
            if (!_columnIndex.TryAdd(name, i)) throw new InvalidDataException("表格列名重复。");
        }
        if (!_columnIndex.TryGetValue(keyColumn ?? Columns[0], out int key))
            throw new InvalidDataException("找不到指定的标识列。");
        KeyIndex = key;
        KeyColumn = Columns[key];
        var rows = ImmutableArray.CreateBuilder<ImmutableArray<string>>();
        int characters = 0;
        while (input.MoveNext())
        {
            token.ThrowIfCancellationRequested();
            var cells = input.Current;
            if (cells is null || cells.Count != Columns.Length)
                throw new InvalidDataException($"第 {rows.Count + 2} 行与标题行的列数不一致。");
            if (rows.Count >= 10000 || (rows.Count + 1) * Columns.Length > 120000)
                throw new InvalidDataException("外部表格超过 10,000 行或 120,000 个值。");
            ImmutableArray<string> row = [.. cells];
            foreach (string cell in row)
            {
                if (cell is null || cell.Length > 2048 || (characters += cell.Length) > 2_000_000)
                    throw new InvalidDataException("表格单元格或总文字量超出限制。");
                CheckText(cell);
            }
            ValidateKey(row[key]);
            if (!_rowIndex.TryAdd(row[key], rows.Count))
                throw new InvalidDataException($"标识列第 {rows.Count + 2} 行的值重复。");
            rows.Add(row);
        }
        Rows = rows.ToImmutable();
    }

    public static DiagramTable FromRows(string source, IEnumerable<IReadOnlyList<string>> records,
        string? keyColumn = null, CancellationToken token = default) =>
        new(source, records ?? throw new ArgumentNullException(nameof(records)), keyColumn, token);

    /// <summary>Reads literal values including spreadsheet-like strings. No expressions are evaluated.</summary>
    public static DiagramTable Parse(string source, string text, char separator = ',', string? keyColumn = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (separator is not (',' or '\t')) throw new ArgumentOutOfRangeException(nameof(separator));
        if (text.Length > MaxBytes) throw new InvalidDataException("外部表格超出容量。");
        return new(source, Records(), keyColumn, token);

        IEnumerable<IReadOnlyList<string>> Records()
        {
            int current = 0;
            var row = new List<string>();
            foreach (var (number, column, value) in DelimitedText.Read(text.StartsWith('\uFEFF') ? text[1..] : text, separator))
            {
                token.ThrowIfCancellationRequested();
                if (number != current)
                {
                    yield return row;
                    current = number;
                    row = [];
                }
                if (column >= 64) throw new InvalidDataException("表格列数超过 64。");
                row.Add(value);
            }
            if (row.Count != 0) yield return row;
        }
    }

    /// <summary>Only opens the explicit CSV or TSV selected by the host. The resulting snapshot has no path.</summary>
    public static async Task<DiagramTable> ReadAsync(string path, string? keyColumn = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        char separator = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".csv" => ',', ".tsv" => '\t', _ => throw new InvalidDataException("请选择 UTF-8 编码的 CSV 或 TSV 文件。")
        };
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length is < 1 or > MaxBytes) throw new InvalidDataException("表格文件为空或超过 4 MiB。");
        var data = new byte[(int)input.Length];
        await input.ReadExactlyAsync(data, token).ConfigureAwait(false);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(data); }
        catch (DecoderFallbackException e) { throw new InvalidDataException("请将外部表格保存为 UTF-8。", e); }
        return Parse(Path.GetFileName(path), text, separator, keyColumn, token);
    }

    public bool TryGetValue(string key, string column, out string value)
    {
        if (_rowIndex.TryGetValue(key, out int row) && _columnIndex.TryGetValue(column, out int index))
        {
            value = Rows[row][index];
            return true;
        }
        value = "";
        return false;
    }

    internal static void ValidateSource(string source)
    {
        ValidateName(source);
        if (source is "." or ".." || source.AsSpan().IndexOfAny("/\\:") >= 0)
            throw new InvalidDataException("表格来源应使用名称，不包含路径。");
    }

    internal static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name != name.Trim() || name.Any(char.IsControl))
            throw new InvalidDataException("表格来源和列名应为不超过 128 个字符的单行文字，首尾不能有空格。");
        CheckText(name);
    }

    internal static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256 || key.Any(char.IsControl) || key != key.Trim())
            throw new InvalidDataException("标识列必须是首尾无空格且不超过 256 个字符的单行文字。");
        CheckText(key);
    }

    private static void CheckText(string value)
    {
        try { XmlConvert.VerifyXmlChars(value); }
        catch (XmlException ex) { throw new InvalidDataException("外部表格含有无效字符。", ex); }
    }
}
