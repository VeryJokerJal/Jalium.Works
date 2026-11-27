using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public abstract record WorksRichBlock;
public sealed record WorksRichParagraph(TextParagraph Paragraph) : WorksRichBlock;

/// <summary>Cell identifiers in RowSpans denote the owners of vertical merges.</summary>
public sealed record WorksRichTable(TextTable Table, ImmutableDictionary<Guid, int> RowSpans) : WorksRichBlock;

/// <summary>Editable clipboard content expressed in document primitives, with imported resources and review notices.</summary>
public sealed class WorksRichClipboard
{
    internal WorksRichClipboard(ImmutableArray<WorksRichBlock> blocks, ImmutableDictionary<Guid, RasterAsset> assets,
        ImmutableArray<WorksPasteNotice> notices)
    {
        Blocks = blocks;
        Assets = assets;
        Notices = notices;
    }

    public ImmutableArray<WorksRichBlock> Blocks { get; }
    public ImmutableDictionary<Guid, RasterAsset> Assets { get; }
    public ImmutableArray<WorksPasteNotice> Notices { get; }
}

public static partial class WorksClipboard
{
    /// <summary>Reads an HTML fragment or Windows CF_HTML as editable text, tables and embedded PNG/JPEG resources.</summary>
    public static WorksRichClipboard ReadHtml(string html)
    {
        var root = ClipboardHtmlReader.Read(html, out bool localStyles, out bool unsupported);
        return new ClipboardHtmlProjection(localStyles, unsupported).Project(root);
    }
}

internal sealed class ClipboardHtmlProjection(bool localStyles, bool unsupported)
{
    private readonly ImmutableDictionary<Guid, RasterAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
    private bool _styleLoss = localStyles, _ignoredObjects = unsupported, _externalImages, _unsafeLinks, _listLabels, _nestedTables, _hidden;
    private int _pictureCount, _runCount, _characters, _tableCells;
    private long _bytes;

    internal WorksRichClipboard Project(HtmlNode root)
    {
        var blocks = ImmutableArray.CreateBuilder<WorksRichBlock>();
        var body = new ParagraphWriter(this, paragraph => blocks.Add(new WorksRichParagraph(paragraph)), table => blocks.Add(table));
        ReadChildren(root, ClipboardHtmlStyle.Default, body, null);
        body.Flush();
        if (blocks.Count > 12_000) throw new InvalidDataException("HTML 剪贴板的段落或表格超出容量。");
        var notices = ImmutableArray.CreateBuilder<WorksPasteNotice>();
        if (_styleLoss) notices.Add(new("HTML-STYLE", "样式表、类样式和未识别的浏览器排版属性会被省略。"));
        if (_externalImages) notices.Add(new("HTML-EXTERNAL-IMAGE", "无法从片段取得原始图像的图片会使用已有替代文字。"));
        if (_unsafeLinks) notices.Add(new("HTML-LINK", "无法作为正文超链接的地址会保留文字。"));
        if (_ignoredObjects) notices.Add(new("HTML-OBJECT", "交互表单、脚本或嵌入媒体会被省略。"));
        if (_hidden) notices.Add(new("HTML-HIDDEN", "隐藏内容会被省略。"));
        if (_listLabels) notices.Add(new("HTML-LIST", "列表编号和项目符号会保留为普通文字。"));
        if (_nestedTables) notices.Add(new("HTML-NESTED-TABLE", "单元格内嵌套的表格会按文字和图片顺序展开。"));
        return new(blocks.ToImmutable(), _assets.ToImmutable(), notices.ToImmutable());
    }

    private void Visit(HtmlNode node, ClipboardHtmlStyle inherited, ParagraphWriter target, string? href)
    {
        if (node.Text is { } raw)
        {
            target.Write(raw, inherited, href);
            return;
        }
        var style = inherited.Apply(node, ref _styleLoss);
        if (style.Hidden) { _hidden = true; return; }
        switch (node.Name)
        {
            case "img":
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
                foreach (var caption in node.Children.Where(child => child.Name == "caption"))
                    Visit(caption, style, target, href);
                if (ReadTable(node, style) is { } table) target.Table(table);
                return;
            case "a":
                if (node.Attribute("href") is { Length: > 0 } link &&
                    TextNavigation.ValidTarget(TextLinkKind.External, link, null, null) && TextNavigation.TryBrowserAddress(link, out _))
                    href = link;
                else if (node.Attribute("href") is { Length: > 0 }) _unsafeLinks = true;
                break;
            case "ol":
            case "ul":
                ReadList(node, style, target, href);
                return;
            case "s":
            case "strike":
            case "sup":
            case "sub":
            case "mark":
                _styleLoss = true;
                break;
        }

        bool block = ClipboardHtmlReader.IsBlock(node.Name) || node.Name is "tr" or "td" or "th";
        if (block)
        {
            target.Flush();
            target.Begin(style, Heading(node.Name));
        }
        else if (style.Fill is not null && style.Fill != inherited.Fill)
        {
            _styleLoss = true;
        }
        ReadChildren(node, style, target, href);
        if (block) target.Flush();
    }

    private void ReadChildren(HtmlNode node, ClipboardHtmlStyle style, ParagraphWriter target, string? href)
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

    private void ReadList(HtmlNode node, ClipboardHtmlStyle style, ParagraphWriter target, string? href)
    {
        _listLabels = true;
        int counter = int.TryParse(node.Attribute("start"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int start) ? start : 1;
        foreach (var child in node.Children)
        {
            if (child.Name != "li") { Visit(child, style, target, href); continue; }
            var item = style.Apply(child, ref _styleLoss);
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

    private WorksRichTable? ReadTable(HtmlNode table, ClipboardHtmlStyle style)
    {
        var rows = new List<(HtmlNode Row, ClipboardHtmlStyle Style, bool Header, int Through)>();
        var loose = new List<HtmlNode>();
        foreach (var child in table.Children)
        {
            if (child.Name == "tr") loose.Add(child);
            else if (child.Name is "thead" or "tbody" or "tfoot")
            {
                AddGroup(loose, style, false);
                loose.Clear();
                AddGroup(child.Children.Where(p => p.Name == "tr"), style.Apply(child, ref _styleLoss), child.Name == "thead");
            }
        }
        AddGroup(loose, style, false);
        if (rows.Count == 0) return null;
        if (rows.Count > WorksClipboard.MaximumTableCells) throw TableLimit();

        const int maximumColumns = 63;
        int[] occupiedUntil = new int[maximumColumns];
        var widths = new double[maximumColumns];
        int specified = 0;
        foreach (var col in table.Children.SelectMany(item => item.Name == "colgroup" ? item.Children : [item]).Where(item => item.Name == "col"))
        {
            var colStyle = style.Apply(col, ref _styleLoss);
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
                var cellStyle = rowStyle.Apply(cell, ref _styleLoss);
                int across = Span(cell, "colspan", maximumColumns);
                int down = cell.Attribute("rowspan") == "0" ? through - row :
                    Math.Min(through - row, Span(cell, "rowspan", WorksClipboard.MaximumTableCells));
                while (column + across <= maximumColumns)
                {
                    int blocked = Array.FindIndex(occupiedUntil, column, across, value => value > row);
                    if (blocked < 0) break;
                    column = blocked + 1;
                }
                if (across > maximumColumns - column) throw TableLimit();
                var paragraphs = ImmutableArray.CreateBuilder<TextParagraph>();
                var content = new ParagraphWriter(this, paragraph => paragraphs.Add(paragraph));
                content.Begin(cellStyle, ParagraphRole.Body);
                if (!cellStyle.Hidden) ReadChildren(cell, cellStyle, content, null);
                else _hidden = true;
                content.Flush();
                var model = new TextTableCell(Guid.NewGuid(),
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
                if ((long)rows.Count * columns > WorksClipboard.MaximumTableCells) throw TableLimit();
            }
            draft.Add((cells, header || actual.Length != 0 && actual.All(item => item.Name == "th")));
        }
        if (columns == 0) return null;
        if ((_tableCells += columns * rows.Count) > WorksClipboard.MaximumTableCells) throw TableLimit();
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
            modelRows.Add(new(Guid.NewGuid(), ordered.ToImmutable(), header));
        }
        var columnWidths = widths.Take(columns).Select(width => Math.Clamp(width > 0 ? width : (style.Width ?? columns * 72) / columns, 1, 1200)).ToImmutableArray();
        return new(new TextTable(Guid.NewGuid(), null, columnWidths, modelRows.MoveToImmutable()) { VerticalMerges = ranges },
            vertical.ToImmutable());

        void AddGroup(IEnumerable<HtmlNode> group, ClipboardHtmlStyle groupStyle, bool header)
        {
            var visible = new List<(HtmlNode Row, ClipboardHtmlStyle Style)>();
            foreach (var child in group)
            {
                var rowStyle = groupStyle.Apply(child, ref _styleLoss);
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

    private void AddImage(HtmlNode node, ClipboardHtmlStyle style, ParagraphWriter target, string? href)
    {
        string alt = Clean(node.Attribute("alt") ?? "");
        if (alt.Length > 2048)
        {
            alt = alt[..(char.IsHighSurrogate(alt[2047]) ? 2047 : 2048)];
            _styleLoss = true;
        }
        string? uri = node.Attribute("src");
        int comma = uri?.IndexOf(',') ?? -1;
        RasterFormat? format = comma > 0 ? uri![..comma].ToLowerInvariant() switch
        {
            "data:image/png;base64" => RasterFormat.Png,
            "data:image/jpeg;base64" or "data:image/jpg;base64" => RasterFormat.Jpeg,
            _ => null
        } : null;
        if (format is null)
        {
            _externalImages = true;
            if (alt.Length != 0) target.WriteDecoded(alt, style, href);
            return;
        }

        var encoded = uri!.AsSpan(comma + 1);
        if (encoded.Length > 11_190_000 || ++_pictureCount > 64)
            throw new InvalidDataException("HTML 剪贴板图片超出容量。");
        byte[] buffer = GC.AllocateUninitializedArray<byte>(encoded.Length / 4 * 3 + 3);
        if (!Convert.TryFromBase64Chars(encoded, buffer, out int decoded))
            throw new InvalidDataException("HTML 内嵌图片的编码无效。");
        var asset = RasterAsset.Read(buffer.AsSpan(0, decoded));
        if (asset.Format != format) throw new InvalidDataException("HTML 内嵌图片的类型与数据不一致。");
        if ((_bytes += decoded) > 8 * 1024 * 1024)
            throw new InvalidDataException("HTML 剪贴板图片合计超出 8 MB。");
        _assets.TryAdd(asset.Id, asset);
        double aspect = (double)asset.PixelWidth / asset.PixelHeight;
        double width = style.Width ?? (style.Height is { } h ? h * aspect : asset.PixelWidth * .75);
        double height = style.Height ?? width / aspect;
        double scale = Math.Min(1, 520 / Math.Max(width, height));
        if (href is not null) _unsafeLinks = true;
        target.Picture(new(Guid.NewGuid(), asset.Id, Math.Max(.1, width * scale), Math.Max(.1, height * scale), AlternateText: alt), style);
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
                content.Append(ClipboardHtmlReader.Space((char)rune.Value) ? ' ' : '\uFFFD');
            else if (rune.IsBmp) content.Append((char)rune.Value);
            else content.Append(rune.ToString());
        }
        return content.ToString();
    }

    private sealed class ParagraphWriter(ClipboardHtmlProjection owner, Action<TextParagraph> emit,
        Action<WorksRichTable>? table = null)
    {
        private readonly List<TextRun> _runs = [];
        private readonly List<ParagraphLink> _links = [];
        private ClipboardHtmlStyle _style;
        private ClipboardHtmlStyle _spaceStyle;
        private string? _spaceLink;
        private ParagraphRole _role;
        private bool _started, _space;
        private int _length;
        internal Action<WorksRichTable>? Table { get; } = table;

        internal void Begin(ClipboardHtmlStyle style, ParagraphRole role)
        {
            _style = style;
            _role = role;
            _started = true;
        }

        internal void Write(string raw, ClipboardHtmlStyle style, string? href) => WriteDecoded(WebUtility.HtmlDecode(raw), style, href);

        internal void WriteDecoded(string decoded, ClipboardHtmlStyle style, string? href)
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
                if (ClipboardHtmlReader.Space(value))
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

        internal void LineBreak(ClipboardHtmlStyle style, string? href)
        {
            _space = false;
            Add("\n", style, href);
        }

        internal void Picture(TextPicture picture, ClipboardHtmlStyle style)
        {
            if (!_started) Begin(style, ParagraphRole.Body);
            if (_space && _runs.Count > 0 && !_runs[^1].Text.EndsWith('\n')) Add(" ", _spaceStyle, _spaceLink);
            _space = false;
            _runs.Add(TextRun.FromPicture(picture));
        }

        private void Add(string text, ClipboardHtmlStyle style, string? href)
        {
            if ((owner._characters += text.Length) > 2_000_000 || ++owner._runCount > 75_000)
                throw new InvalidDataException("HTML 剪贴板的文字或字样数量超出容量。");
            if (!_started) Begin(style, ParagraphRole.Body);
            if (href is not null)
            {
                if (_links.Count > 0 && _links[^1] is { } last && last.Target == href && last.Start + last.Length == _length)
                    _links[^1] = last with { Length = last.Length + text.Length };
                else if (_links.Count < TextNavigation.MaximumPerParagraph) _links.Add(new(Guid.NewGuid(), _length, text.Length, TextLinkKind.External, href));
                else owner._unsafeLinks = true;
            }
            _length += text.Length;
            _runs.Add(new(text, style.Text));
        }

        internal void Flush()
        {
            if (_runs.Count > 0)
                emit(new(Guid.NewGuid(), _runs.ToImmutableArray(), _role, _style.Alignment)
                {
                    ExplicitAlignment = _style.ExplicitAlignment,
                    Links = _links.ToImmutableArray()
                });
            _runs.Clear();
            _links.Clear();
            _length = 0;
            _space = _started = false;
        }
    }
}
