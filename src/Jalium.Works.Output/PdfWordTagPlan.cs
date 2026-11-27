using Jalium.Works.Engine;

namespace Jalium.Works.Output;

// Layout records the real rendered fragments. The structure follows source order, independently of pagination.
internal sealed class PdfWordTagPlan
{
    private const int MaximumFragments = 50_000;
    private readonly Dictionary<Guid, (PdfTagNode Body, PdfTagNode? Label)> _paragraphs = [];
    private readonly Dictionary<int, List<PdfTagNode>> _pageFragments = [];
    private int _fragmentCount;

    internal PdfTagNode Document { get; } = new("/Document");

    internal static PdfWordTagPlan Create(TextDocument document, CancellationToken cancellationToken = default)
    {
        if (!document.Notes.IsEmpty)
            throw new NotSupportedException("当前带标签导出尚未处理脚注和尾注的语义；可改用 PDF 或 PDF/A-2b。");
        var plan = new PdfWordTagPlan();
        var tables = new TextTableHierarchy(document.Tables);
        var styles = document.ListStyles.ToDictionary(style => style.Id);
        var paragraphStyles = new TextStyleResolver(document.Styles);
        var lists = document.Lists.ToDictionary(list => list.Id);
        var listMarkers = TextNumbering.Resolve(document);
        Guid? openListId = null;
        PdfTagNode? openList = null;
        int lastHeading = 0;
        foreach (var table in tables.At(null, null)) AddTable(table, plan.Document);
        foreach (var paragraph in document.Paragraphs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (paragraph.Numbering is { } assignment)
            {
                if (assignment.Level != 0 || Heading(paragraph) is not null || !listMarkers.TryGetValue(paragraph.Id, out var marker) ||
                    string.IsNullOrWhiteSpace(marker.Text) || !lists.TryGetValue(assignment.ListId, out var list) ||
                    !styles.TryGetValue(list.StyleId, out var style))
                    throw new NotSupportedException("带标签导出目前支持有可见标记的单级正文列表。");
                if (openListId != assignment.ListId)
                {
                    var level = list.Overrides.FirstOrDefault(item => item.Level == 0)?.Definition ?? style.Levels.First(item => item.Level == 0);
                    openList = plan.Document.Add("/L", listNumbering: Numbering(level));
                    openListId = assignment.ListId;
                }
                var item = openList!.Add("/LI");
                var label = item.Add("/Lbl");
                AddParagraph(paragraph, item.Add("/LBody"), label, heading: null);
            }
            else
            {
                openListId = null;
                var heading = Heading(paragraph);
                if (heading is not null && !string.IsNullOrWhiteSpace(paragraph.Text))
                {
                    int level = heading[2] - '0';
                    if (level > lastHeading + 1)
                        throw new NotSupportedException("带标签 PDF 的标题须从一级开始，且不得跳过标题层级。");
                    lastHeading = level;
                }
                AddParagraph(paragraph, plan.Document, null, heading);
            }
            foreach (var table in tables.At(null, paragraph.Id)) AddTable(table, plan.Document);
        }
        return plan;

        void AddParagraph(TextParagraph paragraph, PdfTagNode parent, PdfTagNode? label, string? heading)
        {
            if (!paragraph.Links.IsEmpty || !paragraph.Fields.IsEmpty ||
                paragraph.Runs.Any(run => run.Equation is not null || run.ContentControl is not null))
                throw new NotSupportedException("当前带标签导出尚未处理链接、域、公式和内容控件的语义；可改用 PDF 或 PDF/A-2b。");
            var pictures = paragraph.Runs.Select(run => run.Picture).OfType<TextPicture>().ToArray();
            PdfTagNode body;
            if (pictures.Length == 0)
                body = parent.Add(heading ?? "/P");
            else
            {
                if (pictures is not [var picture] || heading is not null || picture.Anchor is not null ||
                    paragraph.Runs.Any(run => run.Picture is null && !string.IsNullOrWhiteSpace(run.Text)) ||
                    string.IsNullOrWhiteSpace(picture.AlternateText) || !document.Assets.ContainsKey(picture.AssetId))
                    throw new NotSupportedException("带标签图片须放在独立正文段落内，并提供替代文字。");
                body = parent.Add("/Figure", alternateText: picture.AlternateText);
            }
            plan._paragraphs.Add(paragraph.Id, (body, label));
        }

        void AddTable(TextTable table, PdfTagNode parent)
        {
            openListId = null;
            if (table.Rows.IsEmpty || !table.Rows[0].Header || table.Rows.SkipWhile(row => row.Header).Any(row => row.Header))
                throw new NotSupportedException("带标签表格须在起始位置标记一行或多行表头。");
            var node = parent.Add("/Table");
            var grid = new TextTableGrid(table);
            for (int row = 0; row < table.Rows.Length; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rowNode = node.Add("/TR");
                foreach (var slot in grid.Row(row))
                {
                    if (!slot.IsOwner) continue;
                    var cellNode = rowNode.Add(table.Rows[row].Header ? "/TH" : "/TD", columnSpan: slot.Cell.ColumnSpan,
                        rowSpan: slot.Range.Bottom - row + 1);
                    foreach (var child in tables.At(slot.Cell.Id, null)) AddTable(child, cellNode);
                    foreach (var paragraph in slot.Cell.Paragraphs)
                    {
                        if (paragraph.Numbering is not null || Heading(paragraph) is not null)
                            throw new NotSupportedException("当前带标签表格的单元格支持段落和带描述图片。");
                        AddParagraph(paragraph, cellNode, null, heading: null);
                        foreach (var child in tables.At(slot.Cell.Id, paragraph.Id)) AddTable(child, cellNode);
                    }
                }
            }
        }

        string? Heading(TextParagraph paragraph)
        {
            int level = paragraph.OutlineLevel ?? paragraphStyles.ForParagraph(paragraph).OutlineLevel ?? (paragraph.Role switch
            {
                ParagraphRole.Title or ParagraphRole.Heading => 1,
                ParagraphRole.Subheading => 2,
                _ => 0
            });
            return level switch
            {
                <= 0 => null,
                <= 6 => $"/H{level}",
                _ => throw new NotSupportedException("带标签导出支持一级至六级标题。")
            };
        }

        static string? Numbering(TextListLevel level) => level.Format switch
        {
            TextListFormat.Decimal or TextListFormat.DecimalZero => "/Decimal",
            TextListFormat.UpperLetter => "/UpperAlpha",
            TextListFormat.LowerLetter => "/LowerAlpha",
            TextListFormat.UpperRoman => "/UpperRoman",
            TextListFormat.LowerRoman => "/LowerRoman",
            TextListFormat.Bullet when level.Pattern == "▪" => "/Square",
            TextListFormat.Bullet when level.Pattern == "○" => "/Circle",
            TextListFormat.Bullet when level.Pattern == "•" => "/Disc",
            _ => null
        };
    }

    internal void Record(int page, Guid paragraph, bool label)
    {
        if (++_fragmentCount > MaximumFragments)
            throw new InvalidDataException("带标签导出的正文片段数量超出预算。");
        var tags = _paragraphs[paragraph];
        var node = label ? tags.Label ?? throw new InvalidDataException("无法匹配列表标记的标签。") : tags.Body;
        if (!_pageFragments.TryGetValue(page, out var fragments)) _pageFragments.Add(page, fragments = []);
        fragments.Add(node);
        node.FragmentCount++;
    }

    internal IReadOnlyList<PdfTagNode> Fragments(int page) => _pageFragments.TryGetValue(page, out var value) ? value : [];
    internal bool HasContent => _fragmentCount != 0;
}

internal sealed class PdfTagNode(string role, string? alternateText = null, string? listNumbering = null, int columnSpan = 1, int rowSpan = 1)
{
    internal string Role { get; } = role;
    internal string? AlternateText { get; } = alternateText;
    internal string? ListNumbering { get; } = listNumbering;
    internal int ColumnSpan { get; } = columnSpan;
    internal int RowSpan { get; } = rowSpan;
    internal int FragmentCount { get; set; }
    internal List<PdfTagNode> Children { get; } = [];
    internal bool HasContent => FragmentCount != 0 || Role is "/Table" or "/TR" or "/TH" or "/TD" or "/LBody" || Children.Any(child => child.HasContent);

    internal PdfTagNode Add(string childRole, string? alternateText = null, string? listNumbering = null, int columnSpan = 1, int rowSpan = 1)
    {
        var child = new PdfTagNode(childRole, alternateText, listNumbering, columnSpan, rowSpan);
        Children.Add(child);
        return child;
    }
}
