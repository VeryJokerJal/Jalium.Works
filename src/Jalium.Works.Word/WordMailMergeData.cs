using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed record WordMergeProblem(int SourceRow, string? Column, string Code, string Message);

public sealed record WordMergeRow(int SourceRow, ImmutableArray<string> Values)
{
    public ImmutableArray<WordMergeProblem> Problems { get; init; } = [];
}

public enum WordMergePageLayout { Template, LabelFourBySix, EnvelopeNumberTen }

public sealed record WordMergeSource(string Name, string? Sheet, ImmutableArray<string> Columns, ImmutableArray<WordMergeRow> Rows)
{
    public string? GroupBy { get; init; }
    public WordMergePageLayout PageLayout { get; init; }
}

public static partial class WordSdk
{
    private const int MaximumMergeRows = 4096, MaximumMergeColumns = 128;
    private static readonly Guid MergeStoreId = new("77ED488B-7AA8-4141-9BCC-FACF83DBC663");
    private static readonly XNamespace MergeData = "urn:jalium:works:word:mail-merge:1";

    /// <summary>Reads the selected worksheet or delimited table. The first row is the column header.</summary>
    public static async Task<WordMergeSource> ReadMailMergeSourceAsync(string path, string? worksheet = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var format = DocumentStore.FormatForPath(path);
        if (!format.IsWorkbookPackage() && format is not (DocumentFormat.Xlsb or DocumentFormat.Csv or DocumentFormat.Tsv))
            throw new NotSupportedException("邮件合并的数据源需使用 Excel 工作簿、CSV 或 TSV。");
        var session = await DocumentStore.OpenAsync(path, cancellationToken).ConfigureAwait(false);
        if (session.Snapshot.Document is not WorkbookDocument workbook)
            throw new InvalidDataException("数据源不是有效的表格。");
        return await Task.Run(() => ExtractSource(workbook, Path.GetFileName(path), worksheet, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    public static WordMergeSource? GetMailMergeSource(WorksSession session, long? revision = null) =>
        ReadMergeSource(GetDocument(session, revision));

    /// <summary>Saves a data snapshot inside the template with the source filename, worksheet and group column.</summary>
    public static EditResult BindMailMergeSource(WorksSession session, WordMergeSource source, long? expectedRevision = null)
    {
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument document) throw new ArgumentException("邮件合并需要 Word 文档。", nameof(session));
        return ApplyMergeEdit(session, new SetTextCustomXmlItem(MakeMergeSourceItem(document, source)), snapshot.Revision);
    }

    internal static TextCustomXmlItem MakeMergeSourceItem(TextDocument document, WordMergeSource source)
    {
        ValidateMergeSource(source);
        if (TextContentControls.Controls(document.Paragraphs, document.Tables).Any(control => control.Binding?.StoreItemId == MergeStoreId))
            throw new InvalidDataException("现有内容控件使用邮件合并的保留数据标识。");
        _ = ReadMergeSource(document);
        var xml = new XElement(MergeData + "source",
            new XAttribute("name", source.Name), Optional("sheet", source.Sheet), Optional("groupBy", source.GroupBy),
            source.PageLayout == WordMergePageLayout.Template ? null : new XAttribute("layout", source.PageLayout.ToString()),
            new XElement(MergeData + "headers", source.Columns.Select(column => new XElement(MergeData + "col", column))),
            source.Rows.Select(row => new XElement(MergeData + "row", new XAttribute("number", row.SourceRow),
                row.Values.Select(value => new XElement(MergeData + "cell", value)),
                row.Problems.Select(issue => new XElement(MergeData + "issue", Optional("column", issue.Column),
                    new XAttribute("code", issue.Code), issue.Message)))));
        string markup = xml.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
        if (markup.Length > TextContentControls.MaximumItemLength)
            throw new InvalidDataException("邮件合并数据超出文档内嵌数据容量。");
        return new(MergeStoreId, markup);

        static XAttribute? Optional(string name, string? value) => value is null ? null : new XAttribute(name, value);
    }

    internal static WordMergeSource? ReadMergeSource(TextDocument document)
    {
        var item = document.CustomXmlItems.FirstOrDefault(candidate => candidate.Id == MergeStoreId);
        if (item is null) return null;
        var root = TextContentControls.ReadXml(item.Xml, TextContentControls.MaximumItemLength);
        if (root.Name != MergeData + "source")
            throw new InvalidDataException("邮件合并的数据存储格式无效。");
        var headers = root.Element(MergeData + "headers")?.Elements(MergeData + "col").Select(element => element.Value).ToImmutableArray() ?? [];
        var rows = root.Elements(MergeData + "row").Select(element =>
        {
            if (!int.TryParse(element.Attribute("number")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
                throw new InvalidDataException("邮件合并的数据行号无效。");
            return new WordMergeRow(number, [.. element.Elements(MergeData + "cell").Select(cell => cell.Value)])
            {
                Problems = [.. element.Elements(MergeData + "issue").Select(issue => new WordMergeProblem(number,
                    issue.Attribute("column")?.Value, issue.Attribute("code")?.Value ?? "", issue.Value))]
            };
        }).ToImmutableArray();
        var source = new WordMergeSource(root.Attribute("name")?.Value ?? "", root.Attribute("sheet")?.Value, headers, rows)
        {
            GroupBy = root.Attribute("groupBy")?.Value,
            PageLayout = root.Attribute("layout") is not { } layout ? WordMergePageLayout.Template :
                Enum.TryParse<WordMergePageLayout>(layout.Value, out var parsed) ? parsed :
                    throw new InvalidDataException("邮件合并的输出页面设置无效。")
        };
        ValidateMergeSource(source);
        return source;
    }

    private static WordMergeSource ExtractSource(WorkbookDocument workbook, string name, string? worksheet, CancellationToken token)
    {
        var sheet = worksheet is null ? workbook.Sheets.FirstOrDefault() :
            workbook.Sheets.FirstOrDefault(item => string.Equals(item.Name, worksheet, StringComparison.OrdinalIgnoreCase));
        if (sheet is null) throw new InvalidDataException("数据源中找不到所选工作表。");
        var populated = sheet.Cells.Where(item => item.Value.Input.Length > 0).ToArray();
        int width = populated.Where(item => item.Key.Row == 0).Select(item => item.Key.Column + 1).DefaultIfEmpty().Max();
        if (width is < 1 or > MaximumMergeColumns)
            throw new InvalidDataException("第一行需包含有效的列标题。");
        var calculator = new WorkbookCalculation(workbook);
        var headers = Enumerable.Range(0, width).Select(index =>
        {
            var address = new CellAddress(0, index);
            var cell = sheet.Cells.GetValueOrDefault(address);
            return cell is { IsFormula: false } ? cell.Input.Trim() : "";
        }).ToImmutableArray();
        var rows = ImmutableArray.CreateBuilder<WordMergeRow>();
        foreach (var row in populated.Where(item => item.Key.Row > 0).GroupBy(item => item.Key.Row).OrderBy(group => group.Key))
        {
            token.ThrowIfCancellationRequested();
            if (rows.Count == MaximumMergeRows) throw new InvalidDataException("邮件合并的数据行数超出容量。");
            int number = row.Key + 1;
            var values = ImmutableArray.CreateBuilder<string>(width);
            var issues = ImmutableArray.CreateBuilder<WordMergeProblem>();
            for (int column = 0; column < width; column++)
            {
                var address = new CellAddress(row.Key, column);
                var cell = sheet.Cells.GetValueOrDefault(address);
                var value = calculator.Value(sheet.Id, address);
                if (value is { Kind: FormulaValueKind.Error })
                    issues.Add(new(number, headers[column], "MERGE_SOURCE_CELL", $"{address} 返回 {value.Text}。"));
                string display = value.Display(cell?.Style, CultureInfo.InvariantCulture, workbook.DateSystem);
                if (!MergeXmlText(display, TextFields.MaximumCodeLength))
                {
                    issues.Add(new(number, headers[column], "MERGE_SOURCE_VALUE", $"{address} 的值无效或过长。"));
                    display = "";
                }
                values.Add(display);
            }
            if (row.Any(item => item.Key.Column >= width))
                issues.Add(new(number, null, "MERGE_SOURCE_HEADER", "该行包含没有相应列标题的数据。"));
            rows.Add(new WordMergeRow(number, values.MoveToImmutable()) { Problems = issues.ToImmutable() });
        }
        var source = new WordMergeSource(name, sheet.Name, headers, rows.ToImmutable());
        ValidateMergeSource(source);
        return source;
    }

    private static void ValidateMergeSource(WordMergeSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!MergeXmlText(source.Name, 260) || string.IsNullOrWhiteSpace(source.Name) ||
            Path.GetFileName(source.Name) != source.Name || source.Name.Contains('\\') ||
            source.Sheet is { } sheet && !MergeXmlText(sheet, 128) ||
            !Enum.IsDefined(source.PageLayout) || source.Columns.IsDefaultOrEmpty || source.Columns.Length > MaximumMergeColumns ||
            source.Columns.Any(column => !MergeColumnName(column)) ||
            source.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != source.Columns.Length ||
            source.GroupBy is { } group && !source.Columns.Contains(group, StringComparer.OrdinalIgnoreCase) ||
            source.Rows.IsDefaultOrEmpty || source.Rows.Length > MaximumMergeRows)
            throw new InvalidDataException("数据源应有数据行和有效、不重复的列标题。");
        int last = 1;
        foreach (var row in source.Rows)
        {
            if (row is null || row.SourceRow <= last || row.Values.IsDefault || row.Values.Length != source.Columns.Length ||
                row.Values.Any(value => !MergeXmlText(value, TextFields.MaximumCodeLength)) ||
                row.Problems.IsDefault || row.Problems.Length > MaximumMergeColumns + 1 ||
                row.Problems.Any(issue => issue is null || issue.SourceRow != row.SourceRow || !MergeXmlText(issue.Code, 64) ||
                    !MergeXmlText(issue.Message, 1024) || issue.Column is not null && !source.Columns.Contains(issue.Column, StringComparer.OrdinalIgnoreCase)))
                throw new InvalidDataException("数据源的行值或行报告无效。");
            last = row.SourceRow;
        }
    }

    private static bool MergeColumnName(string? column) => column is { Length: > 0 and <= 128 } &&
        column == column.Trim() && !column.Any(character => char.IsControl(character) || character is '"' or '\\') && MergeXmlText(column, 128);

    private static bool MergeXmlText(string? value, int maximum)
    {
        if (value is null || value.Length > maximum) return false;
        try { System.Xml.XmlConvert.VerifyXmlChars(value); return true; }
        catch (System.Xml.XmlException) { return false; }
    }

    private static EditResult ApplyMergeEdit(WorksSession session, DocumentEdit edit, long? revision)
    {
        var source = session.GetSnapshot(revision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, source.Revision, Guid.NewGuid(), "word.mail-merge", [edit]));
    }
}
