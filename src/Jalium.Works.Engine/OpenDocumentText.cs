using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    internal const string MediaType = "application/vnd.oasis.opendocument.text";
    private const string NamespacePrefix = "urn:oasis:names:tc:opendocument:xmlns:";
    private const string IdentityPrefix = "works-";
    private const string DocumentIdName = "Jalium.Works.DocumentId";
    private static readonly XNamespace Office = NamespacePrefix + "office:1.0", Style = NamespacePrefix + "style:1.0",
        Text = NamespacePrefix + "text:1.0", Table = NamespacePrefix + "table:1.0", Draw = NamespacePrefix + "drawing:1.0",
        Svg = NamespacePrefix + "svg-compatible:1.0", Fo = NamespacePrefix + "xsl-fo-compatible:1.0",
        Meta = NamespacePrefix + "meta:1.0", Link = "http://www.w3.org/1999/xlink";

    internal static (OfficeDocument, DocumentFormat, ImmutableArray<CompatibilityNotice>, bool)
        Read(OpenDocumentPackage package, string identity, CancellationToken token)
    {
        var content = package.Xml("content.xml") ?? throw new InvalidDataException("ODT 缺少 content.xml。");
        if (content.Name != Office + "document-content" ||
            content.Element(Office + "body")?.Element(Office + "text") is not { } body)
            throw new InvalidDataException("ODT 缺少有效的文字正文。");
        var reader = new Reader(package, identity, content, package.Xml("styles.xml"), token);
        var document = reader.Read(body);
        DocumentValidation.Validate(document);
        return (document, DocumentFormat.Odt, reader.Notices, true);
    }

    private sealed partial class Reader(OpenDocumentPackage package, string identity, XElement content, XElement? styles, CancellationToken token)
    {
        private readonly StyleCatalog _styles = new(styles, content);
        private readonly HashSet<Guid> _identities = [];
        private readonly ImmutableArray<TextTable>.Builder _tables = ImmutableArray.CreateBuilder<TextTable>();
        private readonly ImmutableArray<TextPagePicture>.Builder _pagePictures = ImmutableArray.CreateBuilder<TextPagePicture>();
        private readonly ImmutableArray<CompatibilityNotice>.Builder _notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        private readonly HashSet<(string Code, string Location)> _noticeKeys = [];
        private int _paragraphCount;
        private int _paragraphId, _pictureId, _tableId;
        private long _characters;
        private PageSetup _page = new();
        private TextStyleResolver _styleResolver = new(null);

        internal ImmutableArray<CompatibilityNotice> Notices => _notices.ToImmutable();

        internal TextDocument Read(XElement body)
        {
            var sheet = ReadStyles();
            _styleResolver = new(sheet);
            XElement? metadata = package.Xml("meta.xml")?.Element(Office + "meta");
            ReadMasterCatalog(metadata?.Parent);
            var paragraphs = ImmutableArray.CreateBuilder<TextParagraph>();
            ReadBlocks(body, paragraphs, null, 0);
            var (first, sections, binding, background) = FinishSections();

            if (Attr(content, Office + "version") is not (null or "1.0" or "1.1" or "1.2" or OpenDocumentPackage.Version))
                Loss("ODT-VERSION", "ODT", "另存使用 ODF 1.3。源文件的其他版本扩展可能无法往返。");
            if (content.Element(Office + "scripts") is { HasElements: true })
                Loss("ODT-SCRIPTS", "ODT", "源文件包含脚本或事件绑定，写出的文档仅包含可编辑文字内容。");
            if (metadata?.Elements().Any(item => !string.IsNullOrWhiteSpace(item.Value) &&
                    (item.Name.LocalName is "title" or "subject" or "description" or "keyword" ||
                        item.Name == Meta + "user-defined" && !InternalMetadata(Attr(item, Meta + "name")))) == true)
                Loss("ODT-METADATA", "文档属性", "文档属性中的标题、主题、关键词或自定义属性可在 ODT 中保留。");
            package.MarkRead("settings.xml");
            package.MarkRead("Thumbnails/thumbnail.png");
            ReadSemanticMetadata();
            foreach (string path in package.Unread.Take(16))
                Loss(path.StartsWith("META-INF/", StringComparison.Ordinal) && path.Contains("signatures", StringComparison.OrdinalIgnoreCase)
                        ? "ODT-SIGNATURE" : "ODT-PART", path, "此源包部件未经建模，重建文件时会省略。");

            string? storedId = metadata?.Elements(Meta + "user-defined").FirstOrDefault(item => Attr(item, Meta + "name") == DocumentIdName)?.Value;
            Guid documentId = Guid.TryParseExact(storedId, "N", out var parsedId) && parsedId != Guid.Empty && !_identities.Contains(parsedId)
                ? parsedId : StableIds.From(identity, "odt-document");
            return new TextDocument(documentId, paragraphs.Count == 0 ? [EmptyParagraph("empty-body")] : paragraphs.ToImmutable(), first.Page!)
            {
                HeaderFooter = first.HeaderFooter, SectionBreaks = sections, FirstPageNumber = first.PageNumberStart,
                Columns = first.Columns, PageBinding = binding, PageBackgroundColor = background,
                Styles = sheet, Tables = _tables.ToImmutable(), Assets = _assets.ToImmutable(),
                Notes = _notes.ToImmutable(), NoteSettings = ReadNoteSettings(metadata),
                PagePictures = _pagePictures.ToImmutable(),
                ListStyles = [.. _listStyles.Values], Lists = [.. _listInstances.Values],
                DefaultTabWidth = ValidLength(_styles.Get("paragraph", null)[Style + "tab-stop-distance"], TextParagraphLayout.ValidDefaultTab)
            };
        }

        private void ReadBlocks(XElement container, ImmutableArray<TextParagraph>.Builder paragraphs, Guid? cell, int depth)
        {
            if (depth > TextTableHierarchy.MaximumDepth) throw new InvalidDataException("ODT 的正文结构超出嵌套预算。");
            foreach (var block in container.Elements())
            {
                token.ThrowIfCancellationRequested();
                if (block.Name == Text + "p" || block.Name == Text + "h")
                    ReadBodyParagraph(block, paragraphs, cell);
                else if (depth == 0 && block.Name == Draw + "frame" && ReadPagePicture(block))
                    continue;
                else if (block.Name == Table + "table")
                    ReadBodyTable(block, paragraphs, cell, depth + 1);
                else if (block.Name == Text + "list")
                    ReadList(block, paragraphs, cell, depth + 1);
                else if (block.Name == Text + "section")
                    ReadSectionScope(block, paragraphs, cell, depth + 1);
                else if (block.Name != Text + "sequence-decls" && block.Name != Text + "soft-page-break")
                    Loss("ODT-BLOCK", block.Name.LocalName, "此正文对象需要原件保留其原生属性。");
            }
        }

        private void ReadBodyParagraph(XElement paragraph, ImmutableArray<TextParagraph>.Builder paragraphs, Guid? cell,
            TextListAssignment? numbering = null)
        {
            var placement = cell is null ? BeginBlock(paragraph, paragraphs, table: false) : default;
            if (placement.Carrier) return;
            CountParagraph();
            var (format, style) = ReadParagraphFormatting(paragraph, Id(paragraph, $"paragraph:{_paragraphId++}"), numbering, placement);
            paragraphs.Add(ReadInlines(paragraph, format, style, allowFloatingPictures: cell is null));
        }

        private void ReadBodyTable(XElement table, ImmutableArray<TextParagraph>.Builder paragraphs, Guid? cell, int depth)
        {
            if (cell is null) BeginBlock(table, paragraphs, table: true);
            ReadTable(table, paragraphs.Count == 0 ? null : paragraphs[^1].Id, cell, depth);
        }

        private (TextParagraph Format, Properties Style) ReadParagraphFormatting(XElement paragraph, Guid id, TextListAssignment? numbering = null,
            BlockPlacement placement = default)
        {
            string? nativeStyle = Attr(paragraph, Text + "style-name");
            string? named = NamedAncestor("paragraph", nativeStyle);
            string? inheritedName = NativeNamed("paragraph", nativeStyle);
            var inherited = _styles.Get("paragraph", inheritedName);
            var effective = _styles.Get("paragraph", nativeStyle);
            var direct = Difference(effective, inherited);
            int? level = paragraph.Name == Text + "h" ? Math.Clamp(Integer(Attr(paragraph, Text + "outline-level"), 1), 1, 9) : null;
            if (!placement.Body && (effective[Fo + "break-after"] is "page" or "column" || effective[Fo + "break-before"] == "column"))
                Loss("ODT-BREAK", "正文", "段后分页或分栏符需要原件保留其位置。");
            var pagination = ReadPagination(direct);
            if (placement.ConsumesBreak)
            {
                bool? original = placement.PageBreak ?? (inherited[Fo + "break-before"] == "page" ? false : null);
                pagination = (pagination ?? TextParagraphPagination.Empty) with { PageBreakBefore = original };
                if (pagination == TextParagraphPagination.Empty) pagination = null;
            }
            var format = new TextParagraph(id, [],
                level is null ? TextStyleResolver.RoleFor(named) : level == 1 ? ParagraphRole.Heading : ParagraphRole.Subheading,
                Align(direct[Fo + "text-align"]) ?? ParagraphAlignment.Left)
            {
                StyleId = named, ExplicitAlignment = Align(direct[Fo + "text-align"]) == ParagraphAlignment.Left,
                OutlineLevel = level, Layout = ReadLayout(direct, nativeStyle, inheritedName, effective[Style + "writing-mode"]), Pagination = pagination,
                Numbering = numbering
            };
            return (format, effective);
        }

        private TextParagraph EmptyParagraph(string key, XElement? persisted = null)
        {
            CountParagraph();
            return new(Id(persisted, key), [new TextRun("")]);
        }

        private void CountParagraph()
        {
            if (++_paragraphCount > 100_000) throw new InvalidDataException("ODT 超出段落读取预算。");
        }

        private Guid Id(XElement? element, string key) => Id(Attr(element, XNamespace.Xml + "id"), key, _identities);

        private Guid Id(string? value, string key, HashSet<Guid> identities)
        {
            if (value?.StartsWith(IdentityPrefix, StringComparison.Ordinal) == true &&
                Guid.TryParseExact(value.AsSpan(IdentityPrefix.Length), "N", out Guid supplied) && supplied != Guid.Empty &&
                identities.Add(supplied)) return supplied;
            var id = StableIds.From(identity, key);
            if (!identities.Add(id)) throw new InvalidDataException("ODT 包含重复的对象标识。");
            return id;
        }

        private void Loss(string code, string location, string message)
        {
            if (_notices.Count < 128 && _noticeKeys.Add((code, location)))
                _notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
        }
    }

    private static string? Attr(XElement? element, XName name) => (string?)element?.Attribute(name);
    private static int Integer(string? text, int fallback = 0) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;
    private static double Real(string? text, double fallback = 0) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) ? value : fallback;
    private static double Length(string? raw, double fallback = double.NaN)
    {
        if (raw is null) return fallback;
        string value = raw.Trim();
        if (value == "0") return 0;
        if (value.Length <= 2) return fallback;
        double factor = value[^2..] switch { "pt" => 1, "in" => 72, "cm" => 72 / 2.54, "mm" => 72 / 25.4, "pc" => 12, "px" => .75, _ => double.NaN };
        return double.IsNaN(factor) ? fallback : Real(value[..^2], fallback / factor) * factor;
    }

    private static double? ValidLength(string? raw, Func<double, bool> valid)
        => Length(raw) is var value && double.IsFinite(value) && valid(value) ? value : null;
    private static double? Ratio(string? value) => value?.EndsWith('%') == true && Real(value[..^1], double.NaN) is var ratio &&
        double.IsFinite(ratio) ? ratio / 100 : null;
    private static string Point(double value) => value.ToString("0.######", CultureInfo.InvariantCulture) + "pt";
    private static bool True(string? value) => value is "true" or "1";
    private static string? Color(string? value) => SlideDesignProjection.IsRgb(value) ? value!.ToUpperInvariant() : null;

    private static ParagraphAlignment? Align(string? value) => value switch
    {
        "start" => ParagraphAlignment.Start, "end" => ParagraphAlignment.End,
        "left" => ParagraphAlignment.Left, "right" => ParagraphAlignment.Right,
        "center" => ParagraphAlignment.Center, "justify" => ParagraphAlignment.Justify, _ => null
    };

    private static Properties Difference(Properties effective, Properties inherited)
        => new(effective.Attributes.Where(pair => pair.Value != inherited[pair.Key]).ToImmutableDictionary());
}
