using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

// Layout records the real rendered fragments. The structure follows source order, independently of pagination.
internal sealed class PdfWordTagPlan
{
    private const int MaximumFragments = 50_000;
    private readonly Dictionary<Guid, TaggedParagraph> _paragraphs = [];
    private readonly Dictionary<Guid, PdfTagNode> _links = [];
    private readonly Dictionary<int, List<PdfTagNode>> _pageFragments = [];
    private readonly Dictionary<int, List<PdfTagNode>> _pageLinks = [];
    private int _fragmentCount;

    internal PdfTagNode Document { get; } = new("/Document");

    internal static PdfWordTagPlan Create(TextDocument document, CancellationToken cancellationToken = default)
    {
        if (!document.Notes.IsEmpty)
            throw new NotSupportedException("当前带标签导出尚未处理脚注和尾注的语义；可改用 PDF 或 PDF/A-2b。");
        var plan = new PdfWordTagPlan();
        var tables = new TextTableHierarchy(TextTableFloatingPosition.AlignAnchors(document.Tables, document.Paragraphs));
        var bookmarks = TextNavigation.Bookmarks(document).ToDictionary(bookmark => bookmark.Name, bookmark => bookmark.Name,
            StringComparer.OrdinalIgnoreCase);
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
            if (paragraph.Fields.Any(field => !field.ResultFields.IsEmpty || TextReferenceFields.Words(field.Definition) is not { } words ||
                    TextReferenceFields.Read(words) is null) ||
                paragraph.Runs.Any(run => run.Equation is not null || run.ContentControl is not null))
                throw new NotSupportedException("带标签导出支持 REF 和 PAGEREF 的显示结果。其他域、公式和内容控件可导出为 PDF 或 PDF/A-2b。");
            var pictures = paragraph.Runs.Select(run => run.Picture).OfType<TextPicture>().ToArray();
            PdfTagNode body;
            if (pictures.Length == 0)
                body = parent.Add(heading ?? "/P");
            else
            {
                if (pictures is not [var picture] || heading is not null || picture.Anchor is not null ||
                    paragraph.Runs.Any(run => run.Picture is null && !string.IsNullOrWhiteSpace(run.Text)) ||
                    string.IsNullOrWhiteSpace(picture.AlternateText) ||
                    picture.Svg?.Drawing.Limited != false && !document.Assets.ContainsKey(picture.AssetId))
                    throw new NotSupportedException("带标签图片须放在独立正文段落内，并提供替代文字。");
                body = parent.Add("/Figure", alternateText: picture.AlternateText);
            }
            var tagged = new TaggedParagraph(body, label, null);
            if (pictures.Length == 0 && !paragraph.Links.IsEmpty)
            {
                string text = paragraph.Text;
                int start = 0;
                var inlines = new List<InlineTag>();
                foreach (var link in paragraph.Links.OrderBy(link => link.Start))
                {
                    if (WordPdfLinkTarget.Resolve(link, bookmarks) is null ||
                        LinkName(text.AsSpan(link.Start, link.Length)) is not { } name) continue;
                    if (start < link.Start) inlines.Add(new(start, body.Add("/Span")));
                    var node = body.Add("/Link", linkName: name);
                    inlines.Add(new(link.Start, node));
                    plan._links.Add(link.Id, node);
                    start = link.Start + link.Length;
                }
                if (inlines.Count > 0)
                {
                    if (start < text.Length) inlines.Add(new(start, body.Add("/Span")));
                    tagged = tagged with { Inlines = inlines.ToArray() };
                }
            }
            plan._paragraphs.Add(paragraph.Id, tagged);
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

    private static string? LinkName(ReadOnlySpan<char> text)
    {
        const int maximum = 255;
        var name = new StringBuilder();
        bool gap = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                gap = name.Length > 0;
                continue;
            }
            if (name.Length + rune.Utf16SequenceLength + (gap ? 1 : 0) > maximum) break;
            if (gap) name.Append(' ');
            name.Append(rune.ToString());
            gap = false;
        }
        return name.Length == 0 ? null : name.ToString();
    }

    internal void Record(int page, Guid paragraph, bool label)
    {
        var tags = _paragraphs[paragraph];
        var node = label ? tags.Label ?? throw new InvalidDataException("无法匹配列表标记的标签。") : tags.Body;
        Record(page, node);
    }

    internal bool HasInlineTags(Guid paragraph) => _paragraphs.TryGetValue(paragraph, out var tags) && tags.Inlines is not null;

    internal PdfTagNode ResolveInline(Guid paragraph, int offset)
    {
        var inlines = _paragraphs[paragraph].Inlines!;
        int low = 0, high = inlines.Length;
        while (high - low > 1)
        {
            int middle = low + (high - low) / 2;
            if (offset < inlines[middle].Start) high = middle;
            else low = middle;
        }
        return inlines[low].Node;
    }

    internal void Record(int page, PdfTagNode node)
    {
        if (++_fragmentCount > MaximumFragments)
            throw new InvalidDataException("带标签导出的正文片段数量超出预算。");
        if (!_pageFragments.TryGetValue(page, out var fragments)) _pageFragments.Add(page, fragments = []);
        fragments.Add(node);
        node.FragmentCount++;
    }

    internal PdfTagNode? InteractiveLink(Guid id) =>
        _links.TryGetValue(id, out var tag) && tag.FragmentCount > 0 ? tag : null;

    internal void RecordLink(int page, PdfTagNode node)
    {
        if (!_pageLinks.TryGetValue(page, out var links)) _pageLinks.Add(page, links = []);
        links.Add(node);
        node.AnnotationCount++;
    }

    internal IReadOnlyList<PdfTagNode> Fragments(int page) => _pageFragments.TryGetValue(page, out var value) ? value : [];
    internal IReadOnlyList<PdfTagNode> Links(int page) => _pageLinks.TryGetValue(page, out var value) ? value : [];
    internal bool HasContent => _fragmentCount != 0;

    private sealed record TaggedParagraph(PdfTagNode Body, PdfTagNode? Label, InlineTag[]? Inlines);
    private readonly record struct InlineTag(int Start, PdfTagNode Node);
}

internal sealed class PdfTagNode(string role, string? alternateText = null, string? listNumbering = null, int columnSpan = 1, int rowSpan = 1,
    string? linkName = null)
{
    internal string Role { get; } = role;
    internal string RenderedRole => Role == "/Link" && AnnotationCount == 0 ? "/Span" : Role;
    internal string? LinkName { get; } = linkName;
    internal string? AlternateText { get; } = alternateText;
    internal string? ListNumbering { get; } = listNumbering;
    internal int ColumnSpan { get; } = columnSpan;
    internal int RowSpan { get; } = rowSpan;
    internal int FragmentCount { get; set; }
    internal int AnnotationCount { get; set; }
    internal List<PdfTagNode> Children { get; } = [];
    internal bool HasContent => FragmentCount != 0 || Role is "/Table" or "/TR" or "/TH" or "/TD" or "/LBody" || Children.Any(child => child.HasContent);

    internal PdfTagNode Add(string childRole, string? alternateText = null, string? listNumbering = null, int columnSpan = 1, int rowSpan = 1,
        string? linkName = null)
    {
        var child = new PdfTagNode(childRole, alternateText, listNumbering, columnSpan, rowSpan, linkName);
        Children.Add(child);
        return child;
    }
}
