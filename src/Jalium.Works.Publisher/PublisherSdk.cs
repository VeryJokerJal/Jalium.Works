using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Publisher;

public static partial class PublisherSdk
{
    public const int MaximumRecords = 500;
    public const int MaximumPages = 500;
    public const int MaximumDataLength = 1_048_576;
    public const string ThemeUri = "/Jalium.Works.Publisher;component/Themes/Publisher.jalxaml";

#if WORKS_JALIUM_UI
    public static Jalium.UI.ResourceDictionary CreateTheme() =>
        Jalium.Works.Sdk.UI.WorksTheme.Load(typeof(PublisherWorkspace), ThemeUri);
#endif

    public static PublicationRecord SampleRecord(PublicationTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return new(template.Fields.ToImmutableDictionary(field => field.Name, field => field.Sample, StringComparer.Ordinal));
    }

    /// <summary>Reads text only. The cells are never evaluated, followed as links, or interpreted as markup.</summary>
    public static ImmutableArray<PublicationRecord> ReadRecords(string text, char separator = '\t', CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        token.ThrowIfCancellationRequested();
        if (separator is not (',' or '\t' or ';')) throw new ArgumentOutOfRangeException(nameof(separator));
        if (text.Length > MaximumDataLength) throw new InvalidDataException("名单超过 1,048,576 个字符，请分批处理。");
        var records = ImmutableArray.CreateBuilder<PublicationRecord>();
        var headers = new List<string>();
        var values = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        int row = 0;
        foreach (var cell in DelimitedText.Read(text.TrimStart('\uFEFF'), separator))
        {
            token.ThrowIfCancellationRequested();
            if (cell.Column >= 64 || cell.Row > MaximumRecords) throw new InvalidDataException("一次最多合并 500 条记录、64 列。");
            if (row != cell.Row)
            {
                if (row != 0) FinishRow();
                row = cell.Row;
            }
            if (row == 0)
            {
                string header = cell.Value.Trim();
                if (!ValidKey(header) || headers.Contains(header, StringComparer.Ordinal))
                    throw new InvalidDataException($"第 {cell.Column + 1} 列的标题无效或重复。");
                headers.Add(header);
            }
            else
            {
                if (cell.Column >= headers.Count) throw new InvalidDataException($"第 {row} 条记录的字段超过标题列数。");
                if (!ValidText(cell.Value)) throw new InvalidDataException($"第 {row} 条记录含无效字符。");
                values.Add(headers[cell.Column], cell.Value);
            }
        }
        if (row == 0) throw new InvalidDataException("首行填写字段名，下一行开始填写名单。");
        FinishRow();
        return records.ToImmutable();

        void FinishRow()
        {
            if (values.Count != headers.Count || values.Values.All(string.IsNullOrWhiteSpace))
                throw new InvalidDataException($"第 {row} 条记录为空或列数与标题不符。");
            records.Add(new(values.ToImmutable()));
            values.Clear();
        }
    }

    internal static bool ValidText(string value, int maxLength = 32_767)
    {
        if (value is null || value.Length > maxLength) return false;
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            if (ch is '\n' or '\r' or '\t') continue;
            if (char.IsSurrogatePair(value, i)) { i++; continue; }
            if (char.IsControl(ch) || char.IsSurrogate(ch) || ch is '\uFFFE' or '\uFFFF') return false;
        }
        return true;
    }

    private static bool ValidKey(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 64 &&
        name.Trim() == name && !name.Any(char.IsControl) && !name.Contains('{') && !name.Contains('}') && ValidText(name);

    // Expand only the template. In particular, braces inside imported values remain verbatim.
    private static string Bind(string source, IReadOnlyDictionary<string, string> record, ISet<string> fields,
        Action<string>? onField = null)
    {
        if (!source.Contains("{{", StringComparison.Ordinal) && !source.Contains("}}", StringComparison.Ordinal)) return source;
        int cursor = 0;
        var buffer = new StringBuilder();
        while (cursor < source.Length)
        {
            int start = source.IndexOf("{{", cursor, StringComparison.Ordinal);
            int end = source.IndexOf("}}", cursor, StringComparison.Ordinal);
            if (start == -1 && end == -1) { buffer.Append(source.AsSpan(cursor)); break; }
            if (start < 0 || end < start + 2) throw new InvalidDataException("模板中的字段括号未配对。");
            var name = source[(start + 2)..end].Trim();
            if (!fields.Contains(name)) throw new InvalidDataException($"模板引用了未声明的字段「{name}」。");
            onField?.Invoke(name);
            buffer.Append(source.AsSpan(cursor, start - cursor));
            if (record.TryGetValue(name, out var field)) buffer.Append(field);
            if (buffer.Length > 32_767) throw new InvalidDataException("合并后的文本超出单个故事的字符限制。");
            cursor = end + 2;
        }
        if (buffer.Length > 32_767) throw new InvalidDataException("合并后的文本超出单个故事的字符限制。");
        return buffer.ToString();
    }
}
