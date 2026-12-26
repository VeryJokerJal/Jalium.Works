using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;

namespace Jalium.Works.Engine;

internal abstract record HtmlTextBlock;
internal sealed record HtmlTextParagraph(TextParagraph Paragraph) : HtmlTextBlock;
internal sealed record HtmlTextTable(TextTable Table, ImmutableDictionary<Guid, int> RowSpans) : HtmlTextBlock;
internal sealed record HtmlTextFragment(ImmutableArray<HtmlTextBlock> Blocks, ImmutableDictionary<Guid, RasterAsset> Assets,
    ImmutableArray<CompatibilityNotice> Notices);

internal sealed partial class TextHtmlProjection(bool localStyles, bool unsupported, HtmlDocumentInput? document = null)
{
    private const int MaximumTableCells = 20_000;
    private readonly ImmutableDictionary<Guid, RasterAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
    private bool _styleLoss = localStyles, _ignoredObjects = unsupported, _externalImages, _unsafeLinks, _listLabels, _nestedTables, _hidden, _animated;
    private bool _guideLoss;
    private int _pictureCount, _runCount, _characters, _tableCells;
    private long _bytes;

    internal HtmlTextFragment Project(HtmlNode root)
    {
        var blocks = ImmutableArray.CreateBuilder<HtmlTextBlock>();
        var body = new ParagraphWriter(this, paragraph => blocks.Add(new HtmlTextParagraph(paragraph)), table => blocks.Add(table));
        ReadChildren(root, TextHtmlStyle.Default, body, null);
        body.Flush();
        if (blocks.Count > 12_000) throw new InvalidDataException("HTML 的段落或表格超出容量。");
        var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        if (_styleLoss) notices.Add(new("HTML-STYLE", "HTML", CompatibilityImpact.PotentialLoss, document is null ?
            "样式表、类样式和未识别的浏览器排版属性会被省略。" : "部分样式表、选择器或浏览器排版属性会被省略。"));
        if (_externalImages) notices.Add(new("HTML-EXTERNAL-IMAGE", "HTML", CompatibilityImpact.PotentialLoss, "无法读取原始图像的图片会使用已有替代文字。"));
        if (_unsafeLinks) notices.Add(new("HTML-LINK", "HTML", CompatibilityImpact.PotentialLoss, "无法作为正文超链接的地址会保留文字。"));
        if (_ignoredObjects) notices.Add(new("HTML-OBJECT", "HTML", CompatibilityImpact.PotentialLoss, "交互表单、脚本或嵌入媒体会被省略。"));
        if (_hidden) notices.Add(new("HTML-HIDDEN", "HTML", CompatibilityImpact.PotentialLoss, "隐藏内容会被省略。"));
        if (_guideLoss) notices.Add(new("HTML-RUBY", "拼音指南", CompatibilityImpact.PotentialLoss, "部分注音范围或格式无法保留，已保留对应的正文。"));
        if (_listLabels) notices.Add(new("HTML-LIST", "HTML", CompatibilityImpact.PotentialLoss, "列表编号和项目符号会保留为普通文字。"));
        if (_nestedTables) notices.Add(new("HTML-NESTED-TABLE", "HTML", CompatibilityImpact.PotentialLoss, "单元格内嵌套的表格会按文字和图片顺序展开。"));
        if (_animated) notices.Add(new("HTML-ANIMATED-IMAGE", "HTML", CompatibilityImpact.PotentialLoss, "动画 GIF 保留首帧作为静态图片。"));
        return new(blocks.ToImmutable(), _assets.ToImmutable(), notices.ToImmutable());
    }

    private void Visit(HtmlNode node, TextHtmlStyle inherited, ParagraphWriter target, string? href)
    {
        document?.Token.ThrowIfCancellationRequested();
        if (node.Text is { } raw)
        {
            target.Write(raw, inherited, href);
            return;
        }
        var style = ApplyStyle(inherited, node);
        if (style.Hidden) { _hidden = true; return; }
        string? anchor = document?.Anchor(node.Attribute("id") ?? (node.Name == "a" ? node.Attribute("name") : null));
        if (document?.FromWord == true && TextHtmlMarkup.IsBlock(node.Name))
        {
            if (TryReadWordList(node, style, target, href, anchor)) return;
            _wordList = null;
        }
        switch (node.Name)
        {
            case "ruby":
                if (anchor is not null) target.Bookmark(anchor, style);
                ReadGuides(node, style, target, href);
                return;
            case "img":
                if (anchor is not null) target.Bookmark(anchor, style);
                AddImage(node, style, target, href);
                return;
            case "br":
                target.LineBreak(style, href);
                return;
            case "hr":
                _styleLoss = true;
                target.Flush();
                return;
            case "table":
                if (target.Table is null)
                {
                    _nestedTables = true;
                    target.Flush();
                    ReadChildren(node, style, target, href);
                    target.Flush();
                    return;
                }
                target.Flush();
                if (anchor is not null) { target.Bookmark(anchor, style); target.Flush(); }
                foreach (var caption in node.Children.Where(child => child.Name == "caption"))
                    Visit(caption, style, target, href);
                if (ReadTable(node, style) is { } table) target.Table(table);
                return;
            case "a":
                if (node.Attribute("href") is { Length: > 0 } link)
                {
                    if (document?.Link(link) is { } targetLink) href = targetLink;
                    else if (document is null && TextNavigation.ValidTarget(TextLinkKind.External, link, null, null) &&
                        TextNavigation.TryBrowserAddress(link, out _)) href = link;
                    else _unsafeLinks = true;
                }
                break;
            case "ol":
            case "ul":
                if (anchor is not null) { target.Flush(); target.Bookmark(anchor, style); target.Flush(); }
                ReadList(node, style, target, href);
                return;
            case "s":
            case "strike":
                _styleLoss = true;
                break;
            case "sup":
            case "sub":
            case "mark":
                _styleLoss |= document is null;
                break;
        }

        bool block = TextHtmlMarkup.IsBlock(node.Name) || node.Name is "tr" or "td" or "th";
        if (block)
        {
            target.Flush();
            if (document is null || node.Name is not ("article" or "aside" or "div" or "footer" or "header" or "main" or "nav" or "section"))
            {
                int? outline = document is null ? null : HeadingLevel(node);
                var role = document is not null ? node.Attribute("data-works-role") switch
                {
                    "title" => ParagraphRole.Title,
                    "caption" => ParagraphRole.Caption,
                    _ => outline switch { 1 => ParagraphRole.Heading, > 1 => ParagraphRole.Subheading, _ => Heading(node.Name) }
                } : Heading(node.Name);
                target.Begin(style, role, role != ParagraphRole.Title ? outline : null,
                    preserveEmpty: document is not null);
            }
        }
        else if (style.Fill is not null && style.Fill != inherited.Fill &&
            !(document is not null && node.Name is "span" or "mark" or "body"))
        {
            _styleLoss = true;
        }
        if (anchor is not null) target.Bookmark(anchor, style);
        ReadChildren(node, style, target, href);
        if (block) target.Flush();
    }

    private void ReadChildren(HtmlNode node, TextHtmlStyle style, ParagraphWriter target, string? href)
    {
        for (int index = 0; index < node.Children.Count; index++)
        {
            var child = node.Children[index];
            if (target.Table is null || !TablePart(child.Name))
            {
                Visit(child, style, target, href);
                continue;
            }

            // Browser selections can contain rows or cells without the enclosing table element.
            var table = new HtmlNode("table");
            HtmlNode? row = null;
            while (index < node.Children.Count && (TablePart(node.Children[index].Name) ||
                node.Children[index].Text is { } whitespace && whitespace.AsSpan().Trim().IsEmpty))
            {
                var part = node.Children[index++];
                if (part.Name is "td" or "th")
                {
                    if (row is null) table.Children.Add(row = new HtmlNode("tr"));
                    row.Children.Add(part);
                }
                else if (TablePart(part.Name))
                {
                    row = null;
                    table.Children.Add(part);
                }
            }
            index--;
            Visit(table, style, target, href);
        }

        static bool TablePart(string name) => name is "tr" or "td" or "th" or "thead" or "tbody" or "tfoot";
    }

    private void ReadList(HtmlNode node, TextHtmlStyle style, ParagraphWriter target, string? href)
    {
        if (document is not null) { ReadDocumentList(document, node, style, target, href); return; }
        _listLabels = true;
        int counter = int.TryParse(node.Attribute("start"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int start) ? start : 1;
        foreach (var child in node.Children)
        {
            if (child.Name != "li") { Visit(child, style, target, href); continue; }
            var item = ApplyStyle(style, child);
            if (item.Hidden) { _hidden = true; continue; }
            target.Flush();
            target.Begin(item, ParagraphRole.Body);
            if (int.TryParse(child.Attribute("value"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)) counter = number;
            string label = node.Name == "ol" ? counter.ToString(CultureInfo.InvariantCulture) + ".\u00A0" : "•\u00A0";
            target.Write(label, item, href);
            if (counter < int.MaxValue) counter++;
            ReadChildren(child, item, target, href);
            target.Flush();
        }
    }

    private HtmlTextTable? ReadTable(HtmlNode table, TextHtmlStyle style)
    {
        var rows = new List<(HtmlNode Row, TextHtmlStyle Style, bool Header, int Through)>();
        var loose = new List<HtmlNode>();
        foreach (var child in table.Children)
        {
            if (child.Name == "tr") loose.Add(child);
            else if (child.Name is "thead" or "tbody" or "tfoot")
            {
                AddGroup(loose, style, false);
                loose.Clear();
                AddGroup(child.Children.Where(p => p.Name == "tr"), ApplyStyle(style, child), child.Name == "thead");
            }
        }
        AddGroup(loose, style, false);
        if (rows.Count == 0) return null;
        if (rows.Count > MaximumTableCells) throw TableLimit();

        const int maximumColumns = 63;
        int[] occupiedUntil = new int[maximumColumns];
        var widths = new double[maximumColumns];
        int specified = 0;
        foreach (var col in table.Children.SelectMany(item => item.Name == "colgroup" ? item.Children : [item]).Where(item => item.Name == "col"))
        {
            var colStyle = ApplyStyle(style, col);
            int span = Span(col, "span", maximumColumns);
            if (span > maximumColumns - specified) throw TableLimit();
            Array.Fill(widths, colStyle.Width ?? 0, specified, span);
            specified += span;
        }
        int columns = specified;
        var draft = new List<(Dictionary<int, TextTableCell> Cells, bool Header)>(rows.Count);
        var vertical = ImmutableDictionary.CreateBuilder<Guid, int>();
        var rectangles = ImmutableArray.CreateBuilder<CellRange>();
        for (int row = 0; row < rows.Count; row++)
        {
            var (node, rowStyle, header, through) = rows[row];
            var actual = node.Children.Where(item => item.Name is "td" or "th").ToArray();
            var cells = new Dictionary<int, TextTableCell>();
            int column = 0;
            foreach (var cell in actual)
            {
                var cellStyle = ApplyStyle(rowStyle, cell);
                int across = Span(cell, "colspan", maximumColumns);
                int down = cell.Attribute("rowspan") == "0" ? through - row :
                    Math.Min(through - row, Span(cell, "rowspan", MaximumTableCells));
                while (column + across <= maximumColumns)
                {
                    int blocked = Array.FindIndex(occupiedUntil, column, across, value => value > row);
                    if (blocked < 0) break;
                    column = blocked + 1;
                }
                if (across > maximumColumns - column) throw TableLimit();
                var paragraphs = ImmutableArray.CreateBuilder<TextParagraph>();
                Guid cellId = NewId("cell");
                var content = new ParagraphWriter(this, paragraph => paragraphs.Add(paragraph),
                    document is null ? null : nested => document.AddNested(nested.Table with
                    {
                        ParentCellId = cellId,
                        AfterParagraphId = paragraphs.Count == 0 ? null : paragraphs[^1].Id
                    }));
                content.Begin(cellStyle, ParagraphRole.Body);
                if (document?.Anchor(cell.Attribute("id")) is { } bookmark) content.Bookmark(bookmark, cellStyle);
                if (!cellStyle.Hidden) ReadChildren(cell, cellStyle, content, null);
                else _hidden = true;
                content.Flush();
                var model = new TextTableCell(cellId,
                    paragraphs.Count == 0 ? [TextParagraph.Create()] : paragraphs.ToImmutable(), across,
                    cellStyle.Fill);
                cells.Add(column, model);
                if (down > 1)
                {
                    vertical.Add(model.Id, down);
                    rectangles.Add(new(new(row, column), new(row + down - 1, column + across - 1)));
                }
                Array.Fill(occupiedUntil, row + down, column, across);
                if (cellStyle.Width is { } hint)
                    for (int index = column; index < column + across; index++)
                        widths[index] = Math.Max(widths[index], hint / across);
                column += across;
                columns = Math.Max(columns, column);
                if ((long)rows.Count * columns > MaximumTableCells) throw TableLimit();
            }
            draft.Add((cells, header || actual.Length != 0 && actual.All(item => item.Name == "th")));
        }
        if (columns == 0) return null;
        if ((_tableCells += columns * rows.Count) > MaximumTableCells) throw TableLimit();
        var modelRows = ImmutableArray.CreateBuilder<TextTableRow>(draft.Count);
        var ranges = rectangles.ToImmutable();
        var mergeMap = new TableMergeMap(ranges, draft.Count, columns);
        for (int row = 0; row < draft.Count; row++)
        {
            var (cells, header) = draft[row];
            var ordered = ImmutableArray.CreateBuilder<TextTableCell>();
            for (int column = 0; column < columns;)
            {
                var cell = cells.GetValueOrDefault(column) ?? TextTableCell.Create();
                if (mergeMap.At(row, column) is { } merge && row != merge.Top)
                    cell = cell with { ColumnSpan = merge.Right - merge.Left + 1 };
                ordered.Add(cell);
                column += cell.ColumnSpan;
            }
            modelRows.Add(new(NewId("row"), ordered.ToImmutable(), header));
        }
        var columnWidths = widths.Take(columns).Select(width => Math.Clamp(width > 0 ? width : (style.Width ?? columns * 72) / columns, 1, 1200)).ToImmutableArray();
        return new(new TextTable(NewId("table"), null, columnWidths, modelRows.MoveToImmutable()) { VerticalMerges = ranges },
            vertical.ToImmutable());

        void AddGroup(IEnumerable<HtmlNode> group, TextHtmlStyle groupStyle, bool header)
        {
            var visible = new List<(HtmlNode Row, TextHtmlStyle Style)>();
            foreach (var child in group)
            {
                var rowStyle = ApplyStyle(groupStyle, child);
                if (!rowStyle.Hidden) visible.Add((child, rowStyle));
                else _hidden = true;
            }
            int stop = rows.Count + visible.Count;
            foreach (var (child, rowStyle) in visible) rows.Add((child, rowStyle, header, stop));
        }

        static int Span(HtmlNode node, string name, int maximum) =>
            int.TryParse(node.Attribute(name), NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ? Math.Clamp(parsed, 1, maximum) : 1;

        static InvalidDataException TableLimit() => new("HTML 表格超出 63 列或 20,000 个位置的容量。");
    }

    private void AddImage(HtmlNode node, TextHtmlStyle style, ParagraphWriter target, string? href)
    {
        string alt = Clean(node.Attribute("alt") ?? "");
        if (alt.Length > 2048)
        {
            alt = alt[..(char.IsHighSurrogate(alt[2047]) ? 2047 : 2048)];
            _styleLoss = true;
        }
        string? uri = node.Attribute("src");
        int comma = uri?.IndexOf(',') ?? -1;
        bool gif = document is not null && comma > 0 && uri!.AsSpan(0, comma).Equals("data:image/gif;base64", StringComparison.OrdinalIgnoreCase);
        RasterFormat? format = comma > 0 ? uri![..comma].ToLowerInvariant() switch
        {
            "data:image/png;base64" => RasterFormat.Png,
            "data:image/jpeg;base64" or "data:image/jpg;base64" => RasterFormat.Jpeg,
            _ => null
        } : null;
        if (format is null && !gif)
        {
            if (document is not null && document.ReadImage(uri, out bool animated) is { } external)
            {
                _animated |= animated;
                if ((++_pictureCount > 256) || (_bytes += external.Bytes.Length) > TextHtmlFormat.MaximumImageBytes)
                    throw new InvalidDataException("HTML 图像超出容量。");
                WriteImage(external, style, alt, href, target);
                return;
            }
            _externalImages = true;
            if (alt.Length != 0) target.WriteDecoded(alt, style, href);
            return;
        }

        var encoded = uri!.AsSpan(comma + 1);
        if (encoded.Length > (document is null ? 11_190_000 : (RasterAsset.MaximumImageBytes + 2) / 3 * 4) ||
            ++_pictureCount > (document is null ? 64 : 256))
            throw new InvalidDataException("HTML 图片超出容量。");
        byte[] buffer = GC.AllocateUninitializedArray<byte>(encoded.Length / 4 * 3 + 3);
        RasterAsset asset;
        try
        {
            if (!Convert.TryFromBase64Chars(encoded, buffer, out int decoded))
                throw new InvalidDataException("HTML 内嵌图片的编码无效。");
            if (gif)
            {
                asset = RasterGifFrame.Read(buffer.AsSpan(0, decoded), document!.Token, out bool animated);
                _animated |= animated;
            }
            else
            {
                asset = RasterAsset.Read(buffer.AsSpan(0, decoded));
                if (asset.Format != format) throw new InvalidDataException("HTML 内嵌图片的类型与数据不一致。");
            }
        }
        catch (InvalidDataException) when (document is not null)
        {
            _externalImages = true;
            if (alt.Length != 0) target.WriteDecoded(alt, style, href);
            return;
        }
        if ((_bytes += asset.Bytes.Length) > (document is null ? 8 * 1024 * 1024 : TextHtmlFormat.MaximumImageBytes))
            throw new InvalidDataException("HTML 图片合计超出容量。");
        WriteImage(asset, style, alt, href, target);
    }

    private void WriteImage(RasterAsset asset, TextHtmlStyle style, string alt, string? href, ParagraphWriter target)
    {
        _assets.TryAdd(asset.Id, asset);
        double aspect = (double)asset.PixelWidth / asset.PixelHeight;
        double width = style.Width ?? (style.Height is { } h ? h * aspect : asset.PixelWidth * .75);
        double height = style.Height ?? width / aspect;
        double scale = document is null ? Math.Min(1, 520 / Math.Max(width, height)) : 1;
        if (href is not null) _unsafeLinks = true;
        target.Picture(new(NewId("picture"), asset.Id, Math.Max(.1, width * scale), Math.Max(.1, height * scale), AlternateText: alt), style);
    }

    private static ParagraphRole Heading(string name) => name switch
    {
        "h1" => ParagraphRole.Heading,
        "h2" or "h3" or "h4" or "h5" or "h6" => ParagraphRole.Subheading,
        "caption" or "figcaption" => ParagraphRole.Caption,
        _ => ParagraphRole.Body
    };

    private static string Clean(string text)
    {
        var content = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value <= char.MaxValue && !XmlConvert.IsXmlChar((char)rune.Value))
                content.Append(TextHtmlMarkup.Space((char)rune.Value) ? ' ' : '\uFFFD');
            else if (rune.IsBmp) content.Append((char)rune.Value);
            else content.Append(rune.ToString());
        }
        return content.ToString();
    }

    private sealed class ParagraphWriter(TextHtmlProjection owner, Action<TextParagraph> emit,
        Action<HtmlTextTable>? table = null)
    {
        private readonly List<TextRun> _runs = [];
        private readonly List<ParagraphLink> _links = [];
        private readonly List<ParagraphBookmark> _bookmarks = [];
        private TextHtmlStyle _style;
        private TextHtmlStyle _spaceStyle;
        private string? _spaceLink;
        private ParagraphRole _role;
        private int? _headingLevel;
        private bool _preserveEmpty;
        private bool _started, _space;
        private int _length;
        private List<TextPhoneticGuide>? _guides;
        private int _paragraphIndex;
        internal (int Paragraph, int Offset) GuideStart => (_paragraphIndex,
            _length + (_space && _runs.Count != 0 && !_runs[^1].Text.EndsWith('\n') ? 1 : 0));

        internal void Guide((int Paragraph, int Offset) start, string reading, string language, double size, TextPhoneticAlignment alignment)
        {
            if (start.Paragraph != _paragraphIndex || start.Offset >= _length ||
                _guides?.Count == TextPhoneticGuides.MaximumPerParagraph)
            {
                owner._guideLoss = true;
                return;
            }
            (_guides ??= []).Add(new(start.Offset, _length - start.Offset, reading, language, size, alignment));
        }

        internal Action<HtmlTextTable>? Table { get; } = table;
        internal TextListAssignment? NextNumbering { get; set; }

        internal void Begin(TextHtmlStyle style, ParagraphRole role, int? headingLevel = null, bool preserveEmpty = false)
        {
            _style = style;
            _role = role;
            _headingLevel = headingLevel;
            _preserveEmpty = preserveEmpty;
            _started = true;
        }

        internal void Bookmark(string name, TextHtmlStyle style)
        {
            if (!_started) Begin(style, ParagraphRole.Body);
            if (_bookmarks.Count < TextNavigation.MaximumPerParagraph)
                _bookmarks.Add(new(owner.NewId("bookmark"), name, _length));
            else owner._unsafeLinks = true;
        }

        internal void Write(string raw, TextHtmlStyle style, string? href) => WriteDecoded(WebUtility.HtmlDecode(raw), style, href);

        internal void WriteDecoded(string decoded, TextHtmlStyle style, string? href)
        {
            if (decoded.Length == 0) return;
            var text = Clean(decoded);
            if (style.Preformatted)
            {
                _space = false;
                Add(text.ReplaceLineEndings("\n"), style, href);
                return;
            }

            var material = new StringBuilder(text.Length);
            foreach (char value in text)
            {
                if (TextHtmlMarkup.Space(value))
                {
                    if (!_space) (_spaceStyle, _spaceLink) = (style, href);
                    _space = true;
                    continue;
                }
                if (_space)
                {
                    if (material.Length != 0) material.Append(' ');
                    else if (_runs.Count != 0 && !_runs[^1].Text.EndsWith('\n')) Add(" ", _spaceStyle, _spaceLink);
                }
                material.Append(value);
                _space = false;
            }
            if (material.Length != 0) Add(material.ToString(), style, href);
        }

        internal void LineBreak(TextHtmlStyle style, string? href)
        {
            _space = false;
            Add("\n", style, href);
        }

        internal void Picture(TextPicture picture, TextHtmlStyle style)
        {
            if (!_started) Begin(style, ParagraphRole.Body);
            if (_space && _runs.Count > 0 && !_runs[^1].Text.EndsWith('\n')) Add(" ", _spaceStyle, _spaceLink);
            _space = false;
            _runs.Add(TextRun.FromPicture(picture));
        }

        private void Add(string text, TextHtmlStyle style, string? href)
        {
            if ((owner._characters += text.Length) > 2_000_000 || ++owner._runCount > 75_000)
                throw new InvalidDataException("HTML 剪贴板的文字或字样数量超出容量。");
            if (!_started) Begin(style, ParagraphRole.Body);
            if (href is not null)
            {
                bool anchor = href.StartsWith('#');
                var target = anchor ? href[1..] : href;
                var kind = anchor ? TextLinkKind.Bookmark : TextLinkKind.External;
                if (_links.Count > 0 && _links[^1] is { } last && last.Kind == kind && last.Target == target && last.Start + last.Length == _length)
                    _links[^1] = last with { Length = last.Length + text.Length };
                else if (_links.Count < TextNavigation.MaximumPerParagraph)
                    _links.Add(new(owner.NewId("link"), _length, text.Length, kind, target));
                else owner._unsafeLinks = true;
            }
            _length += text.Length;
            _runs.Add(new(text, style.Text));
        }

        internal void Flush()
        {
            if (_runs.Count > 0 || _bookmarks.Count != 0 || _preserveEmpty)
            {
                var paragraph = new TextParagraph(owner.NewId("paragraph"), _runs.Count == 0 ? [new TextRun("")] : _runs.ToImmutableArray(), _role, _style.Alignment)
                {
                    ExplicitAlignment = _style.ExplicitAlignment,
                    Links = _links.ToImmutableArray(),
                    Bookmarks = _bookmarks.ToImmutableArray(),
                    OutlineLevel = _headingLevel,
                    Numbering = NextNumbering,
                    Layout = _style.Layout,
                    Pagination = _style.BreakBefore is { } before ? new(PageBreakBefore: before) : null
                };
                emit(_guides is null ? paragraph : TextPhoneticGuides.Import(paragraph, _guides, () => owner._guideLoss = true));
                NextNumbering = null;
            }
            _runs.Clear();
            _links.Clear();
            _bookmarks.Clear();
            _guides = null;
            _paragraphIndex++;
            _length = 0;
            _space = _started = _preserveEmpty = false;
        }
    }
}
