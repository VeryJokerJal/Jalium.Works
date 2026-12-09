using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    internal static byte[] Write(TextDocument document, CancellationToken token, XElement? metadata = null)
        => new Writer(document, token).Write(metadata);

    private sealed partial class Writer(TextDocument document, CancellationToken token)
    {
        private const string PageLayoutName = "WorksPageLayout";
        private const string MasterName = "WorksMasterPage";
        private const string PictureStyleName = "WorksBodyPicture";
        private readonly TextStyleSheet _sheet = document.Styles ?? TextStyleResolver.BuiltIn;
        private readonly TextStyleResolver _resolver = new(document.Styles ?? TextStyleResolver.BuiltIn);
        private readonly TextTableHierarchy _tables = new(document.Tables);
        private readonly SortedDictionary<string, (string Media, ImmutableArray<byte> Bytes)> _resources = new(StringComparer.Ordinal);
        private readonly AutomaticStyles _bodyStyles = new("WorksContent", document.Styles ?? TextStyleResolver.BuiltIn);
        private readonly AutomaticStyles _bandStyles = new("WorksBand", document.Styles ?? TextStyleResolver.BuiltIn);
        private bool _pageStyleAssigned;

        internal byte[] Write(XElement? metadata)
        {
            var body = new XElement(Office + "text");
            foreach (var placement in document.PagePictures)
            {
                token.ThrowIfCancellationRequested();
                body.Add(Picture(placement.Picture, placement.PageNumber));
            }
            body.Add(Flow(document.Paragraphs, null));
            var content = Root("document-content", _bodyStyles.Content(ListStyles()), new XElement(Office + "body", body));
            var bands = document.HeaderFooter;
            var master = new XElement(Style + "master-page", Attribute(Style + "name", MasterName),
                Attribute(Style + "page-layout-name", PageLayoutName),
                Band("header", bands?.Header),
                bands?.DifferentEvenPages == true ? Band("header-left", bands.EvenHeader, separate: true) : null,
                bands?.DifferentFirstPage == true ? Band("header-first", bands.FirstHeader, separate: true) : null,
                Band("footer", bands?.Footer),
                bands?.DifferentEvenPages == true ? Band("footer-left", bands.EvenFooter, separate: true) : null,
                bands?.DifferentFirstPage == true ? Band("footer-first", bands.FirstFooter, separate: true) : null);
            var pictureStyle = new XElement(Style + "style", Attribute(Style + "name", PictureStyleName),
                Attribute(Style + "family", "graphic"), new XElement(Style + "graphic-properties", Attribute(Draw + "fill", "none")));
            var styles = Root("document-styles", new XElement(Office + "styles", NamedStyles(), pictureStyle),
                _bandStyles.Content([PageLayout()]), new XElement(Office + "master-styles", master));
            return OpenDocumentPackage.Write(MediaType, content, styles, Metadata(metadata), _resources, token,
                metadataGraph: TextPackageDescription());
        }

        private IEnumerable<XElement> Flow(ImmutableArray<TextParagraph> paragraphs, Guid? owner)
        {
            foreach (var table in _tables.At(owner, null)) yield return WriteTable(table);
            var pending = new List<TextParagraph>();
            foreach (var paragraph in paragraphs)
            {
                token.ThrowIfCancellationRequested();
                if (pending.Count != 0 && pending[0].Numbering?.ListId != paragraph.Numbering?.ListId)
                {
                    yield return WriteList(pending);
                    pending.Clear();
                }
                if (paragraph.Numbering is not null) pending.Add(paragraph);
                else yield return Paragraph(paragraph);
                var tables = _tables.At(owner, paragraph.Id);
                if (tables.Any() && pending.Count != 0)
                {
                    yield return WriteList(pending);
                    pending.Clear();
                }
                foreach (var table in tables) yield return WriteTable(table);
            }
            if (pending.Count != 0) yield return WriteList(pending);
        }

        private XElement Paragraph(TextParagraph paragraph)
        {
            var inherited = _resolver.ForParagraph(paragraph);
            string? style = _bodyStyles.RegisterWithMaster("paragraph", _resolver.StyleFor(paragraph), InitialMaster(),
                ParagraphProperties(paragraph.Layout,
                    paragraph.ExplicitAlignment || paragraph.Alignment != ParagraphAlignment.Left ? paragraph.Alignment : null,
                    paragraph.Pagination));
            int? outline = paragraph.OutlineLevel ?? inherited.OutlineLevel ?? (paragraph.Role switch
            {
                ParagraphRole.Heading => 1, ParagraphRole.Subheading => 2, _ => null
            });
            bool heading = outline > 0;
            return new XElement(Text + (heading ? "h" : "p"), XmlId(paragraph.Id), Attribute(Text + "style-name", style),
                heading ? Attribute(Text + "outline-level", outline) : null, Inline(paragraph, inherited));
        }

        private string? InitialMaster()
        {
            if (_pageStyleAssigned) return null;
            _pageStyleAssigned = true;
            return MasterName;
        }

        private IEnumerable<XElement> NamedStyles()
        {
            yield return new XElement(Style + "default-style", Attribute(Style + "family", "paragraph"),
                ParagraphProperties(StyleLayout(_sheet.Defaults), _sheet.Defaults?.Alignment, _sheet.Defaults?.Pagination, document.DefaultTabWidth),
                CharacterProperties(_sheet.Defaults));
            foreach (var style in _sheet.ParagraphStyles)
                yield return new XElement(Style + "style", Attribute(Style + "name", style.Id), Attribute(Style + "display-name", style.Name),
                    Attribute(Style + "family", "paragraph"), Attribute(Style + "parent-style-name", style.BasedOn),
                    style.Properties?.OutlineLevel > 0 ? Attribute(Style + "default-outline-level", style.Properties.OutlineLevel) : null,
                    ParagraphProperties(StyleLayout(style.Properties), style.Properties?.Alignment, style.Properties?.Pagination),
                    CharacterProperties(style.Properties));
            foreach (var style in _sheet.CharacterStyles)
                yield return new XElement(Style + "style", Attribute(Style + "name", style.Id), Attribute(Style + "display-name", style.Name),
                    Attribute(Style + "family", "text"), Attribute(Style + "parent-style-name", style.BasedOn), CharacterProperties(style.Properties));

            static TextParagraphLayout? StyleLayout(TextStyleProperties? value) => value is null ? null :
                (value.ParagraphLayout ?? TextParagraphLayout.Empty) with
                {
                    SpaceBefore = value.ParagraphLayout?.SpaceBefore ?? value.SpaceBefore,
                    SpaceAfter = value.ParagraphLayout?.SpaceAfter ?? value.SpaceAfter
                };
        }

        private XElement PageLayout()
        {
            var original = document.Page;
            var bands = document.HeaderFooter;
            double top = bands is not null && (bands.Header is not null || bands.FirstHeader is not null || bands.EvenHeader is not null)
                ? Math.Min(original.Top, bands.HeaderDistance) : original.Top;
            double bottom = bands is not null && (bands.Footer is not null || bands.FirstFooter is not null || bands.EvenFooter is not null)
                ? Math.Min(original.Bottom, bands.FooterDistance) : original.Bottom;
            return new XElement(Style + "page-layout", Attribute(Style + "name", PageLayoutName),
                new XElement(Style + "page-layout-properties", Attribute(Fo + "page-width", Point(original.Width)),
                    Attribute(Fo + "page-height", Point(original.Height)),
                    Attribute(Style + "print-orientation", original.Width > original.Height ? "landscape" : "portrait"),
                    Attribute(Fo + "margin-left", Point(original.Left)), Attribute(Fo + "margin-right", Point(original.Right)),
                    Attribute(Fo + "margin-top", Point(top)), Attribute(Fo + "margin-bottom", Point(bottom)),
                    Attribute(Fo + "background-color", document.PageBackgroundColor)),
                BandHeight("header-style", original.Top - top), BandHeight("footer-style", original.Bottom - bottom));

            static XElement? BandHeight(string name, double height) => height <= 0 ? null :
                new XElement(Style + name, new XElement(Style + "header-footer-properties", Attribute(Fo + "min-height", Point(height))));
        }

        private XElement? Band(string name, RunningPageText? band, bool separate = false)
        {
            if (band is null) return separate
                ? new XElement(Style + name, Attribute(Style + "display", "false"), new XElement(Text + "p")) : null;
            return new XElement(Style + name, band.ParagraphsForEditing().Select(BandParagraph));
        }

        private XElement BandParagraph(RunningTextParagraph paragraph)
        {
            var inherited = _resolver.ForParagraph(new TextParagraph(Guid.Empty, []) { StyleId = paragraph.StyleId });
            string? format = _bandStyles.Register("paragraph", paragraph.StyleId,
                ParagraphProperties(paragraph.Layout, paragraph.Alignment, null));
            return new XElement(Text + "p", Attribute(Text + "style-name", format), paragraph.Parts.SelectMany(BandPart));

            IEnumerable<object> BandPart(RunningTextPart part)
            {
                IEnumerable<object> nodes = part.Kind switch
                {
                    RunningField.PageNumber => [new XElement(Text + "page-number", Attribute(Text + "select-page", "current"), "1")],
                    RunningField.PageCount => [new XElement(Text + "page-count", "1")],
                    _ => WhiteText(part.Literal ?? "")
                };
                string? style = part.Format is { } direct ? InlineStyle(direct, inherited, _bandStyles) : null;
                return style is null ? nodes : [new XElement(Text + "span", Attribute(Text + "style-name", style), nodes)];
            }
        }

        private XElement Metadata(XElement? metadata)
        {
            var root = metadata?.Name == Office + "document-meta" ? metadata : Root("document-meta", new XElement(Office + "meta"));
            root.SetAttributeValue(Office + "version", OpenDocumentPackage.Version);
            var values = root.Element(Office + "meta");
            if (values is null) root.Add(values = new XElement(Office + "meta"));
            values.Elements(Meta + "user-defined").Where(item => Attr(item, Meta + "name") == DocumentIdName).Remove();
            values.Elements(Meta + "document-statistic").Remove();
            values.Add(new XElement(Meta + "user-defined", Attribute(Meta + "name", DocumentIdName),
                Attribute(Meta + "value-type", "string"), document.Id.ToString("N")));
            return root;
        }
    }

    private sealed class AutomaticStyles(string prefix, TextStyleSheet sheet)
    {
        private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
        private readonly List<XElement> _styles = [];
        private readonly HashSet<string> _reserved = sheet.ParagraphStyles.Select(item => item.Id)
            .Concat(sheet.CharacterStyles.Select(item => item.Id)).ToHashSet(StringComparer.Ordinal);
        private int _nextName;

        internal string? Register(string family, string? parent, params XElement?[] properties)
            => RegisterWithMaster(family, parent, null, properties);

        internal string? RegisterWithMaster(string family, string? parent, string? master, params XElement?[] properties)
        {
            if (master is null && properties.All(item => item is null)) return parent;
            var definition = new XElement(Style + "style", Attribute(Style + "family", family),
                Attribute(Style + "parent-style-name", parent), Attribute(Style + "master-page-name", master), properties);
            string key = definition.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
            if (_names.TryGetValue(key, out string? previous)) return previous;
            string name;
            do { name = prefix + (++_nextName).ToString(CultureInfo.InvariantCulture); }
            while (!_reserved.Add(name));
            definition.SetAttributeValue(Style + "name", name);
            _names.Add(key, name);
            _styles.Add(definition);
            return name;
        }

        internal XElement Content(IEnumerable<XElement> other) => new(Office + "automatic-styles", _styles, other);
    }

    private static XElement Root(string type, params object?[] children) => new(Office + type,
        new XAttribute(XNamespace.Xmlns + "office", Office.NamespaceName), new XAttribute(XNamespace.Xmlns + "style", Style.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "text", Text.NamespaceName), new XAttribute(XNamespace.Xmlns + "table", Table.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "draw", Draw.NamespaceName), new XAttribute(XNamespace.Xmlns + "svg", Svg.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "fo", Fo.NamespaceName), new XAttribute(XNamespace.Xmlns + "meta", Meta.NamespaceName),
        new XAttribute(XNamespace.Xmlns + "xlink", Link.NamespaceName), Attribute(Office + "version", OpenDocumentPackage.Version), children);

    private static XAttribute? Attribute(XName name, object? value) => value is null ? null : new(name, value);
    private static XAttribute XmlId(Guid id) => new(XNamespace.Xml + "id", IdentityPrefix + id.ToString("N"));
    private static XAttribute? LengthAttribute(XName name, double? value) => value is null ? null : new(name, Point(value.Value));

    private static XElement? CharacterProperties(TextStyleProperties? properties)
    {
        if (properties is null) return null;
        var node = new XElement(Style + "text-properties", Attribute(Fo + "font-family", properties.Font ?? properties.Fonts?.Latin?.Family),
            Attribute(Style + "font-family-asian", properties.Fonts?.EastAsian?.Family),
            Attribute(Style + "font-family-complex", properties.Fonts?.ComplexScript?.Family),
            LengthAttribute(Fo + "font-size", properties.PointSize), Attribute(Fo + "color", Color(properties.Color)),
            Attribute(Fo + "font-weight", properties.Bold is { } bold ? bold ? "bold" : "normal" : null),
            Attribute(Fo + "font-style", properties.Italic is { } italic ? italic ? "italic" : "normal" : null),
            Attribute(Style + "text-underline-style", properties.Underline is { } underline ? underline ? "solid" : "none" : null));
        return node.HasAttributes ? node : null;
    }

    private static XElement? ParagraphProperties(TextParagraphLayout? layout, ParagraphAlignment? alignment,
        TextParagraphPagination? page, double? defaultTab = null)
    {
        var properties = new XElement(Style + "paragraph-properties",
            Attribute(Fo + "text-align", alignment switch
            {
                ParagraphAlignment.Left => "start", ParagraphAlignment.Right => "end", ParagraphAlignment.Center => "center",
                ParagraphAlignment.Justify => "justify", _ => null
            }),
            LengthAttribute(Fo + "margin-left", layout?.LeftIndent), LengthAttribute(Fo + "margin-right", layout?.RightIndent),
            LengthAttribute(Fo + "text-indent", layout?.FirstLineIndent), LengthAttribute(Fo + "margin-top", layout?.SpaceBefore),
            LengthAttribute(Fo + "margin-bottom", layout?.SpaceAfter), LengthAttribute(Style + "tab-stop-distance", defaultTab),
            Attribute(Fo + "break-before", page?.PageBreakBefore is { } split ? split ? "page" : "auto" : null),
            Attribute(Fo + "keep-with-next", page?.KeepWithNext is { } next ? next ? "always" : "auto" : null),
            Attribute(Fo + "keep-together", page?.KeepTogether is { } keep ? keep ? "always" : "auto" : null),
            Attribute(Fo + "widows", page?.WidowControl is { } widows ? widows ? 2 : 0 : null),
            Attribute(Fo + "orphans", page?.WidowControl is { } orphans ? orphans ? 2 : 0 : null));
        if (layout?.LineSpacing is { } leading)
            properties.Add(leading.Rule switch
            {
                TextLineSpacingRule.AtLeast => new XAttribute(Style + "line-height-at-least", Point(leading.Value)),
                TextLineSpacingRule.Exact => new XAttribute(Fo + "line-height", Point(leading.Value)),
                _ => new XAttribute(Fo + "line-height", (leading.Value * 100).ToString("0.####", CultureInfo.InvariantCulture) + "%")
            });
        if (layout is not null && !layout.Tabs.IsEmpty)
        {
            var stops = layout.Tabs.Where(tab => tab.Alignment is not (TextTabAlignment.Clear or TextTabAlignment.Bar)).Select(tab =>
                new XElement(Style + "tab-stop", Attribute(Style + "position", Point(tab.Position)), Attribute(Style + "type", tab.Alignment switch
                {
                    TextTabAlignment.Center => "center", TextTabAlignment.Right => "right",
                    TextTabAlignment.Decimal => "char", _ => "left"
                }), tab.Alignment == TextTabAlignment.Decimal ? Attribute(Style + "char", ".") : null,
                    tab.Leader == TextTabLeader.None ? null : Attribute(Style + "leader-style", "solid"),
                    Attribute(Style + "leader-text", tab.Leader switch
                    {
                        TextTabLeader.Dot => ".", TextTabLeader.Hyphen => "-", TextTabLeader.Underline => "_",
                        TextTabLeader.Heavy => "━", TextTabLeader.MiddleDot => "·", _ => null
                    })));
            properties.Add(new XElement(Style + "tab-stops", stops));
        }
        return properties.HasAttributes || properties.HasElements ? properties : null;
    }
}
