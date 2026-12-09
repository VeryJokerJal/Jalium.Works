using System.Collections.Immutable;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private sealed partial class Reader
    {
        private readonly Dictionary<string, string> _paragraphNames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _characterNames = new(StringComparer.Ordinal);

        private TextStyleSheet ReadStyles()
        {
            var declarations = _styles.NamedStyles.Where(item => item.Key.Family is "paragraph" or "text").ToArray();
            if (declarations.Length > TextStyleResolver.MaximumStyles * 2)
                throw new InvalidDataException("ODT 超出可编辑段落和字符样式数量。");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ((family, name), _) in declarations)
            {
                string id = name;
                if (!TextStyleResolver.ValidId(id) || !ids.Add(id))
                {
                    id = $"odt-{StableIds.From(family, name):N}";
                    if (!ids.Add(id)) throw new InvalidDataException("ODT 包含重复的样式标识。");
                }
                (family == "paragraph" ? _paragraphNames : _characterNames).Add(name, id);
            }
            var paragraphs = ImmutableArray.CreateBuilder<TextParagraphStyle>();
            var characters = ImmutableArray.CreateBuilder<TextCharacterStyle>();
            foreach (var ((family, name), definition) in declarations)
            {
                var parent = NamedAncestor(family, Attr(definition, Style + "parent-style-name"));
                var properties = StyleCatalog.OwnProperties(definition);
                string label = Attr(definition, Style + "display-name") ?? name;
                if (!TextStyleResolver.ValidName(label)) label = name.Length <= 253 && TextStyleResolver.ValidName(name) ? name : "ODF 样式";
                if (family == "paragraph")
                    paragraphs.Add(new(_paragraphNames[name], label, parent, StyleProperties(properties) with
                    {
                        ParagraphLayout = Layout(properties, Tabs(definition)),
                        Pagination = ReadPagination(properties),
                        Alignment = Align(properties[Fo + "text-align"]),
                        OutlineLevel = Integer(Attr(definition, Style + "default-outline-level")) is > 0 and <= 9 and var level ? level : null
                    }));
                else characters.Add(new(_characterNames[name], label, parent, StyleProperties(properties)));
            }
            var defaults = _styles.Get("paragraph", null);
            return new(paragraphs.ToImmutable(), Defaults: StyleProperties(defaults) with
            {
                Bold = null, Italic = null,
                ParagraphLayout = Layout(defaults, Tabs(_styles.DefaultDefinition("paragraph"))),
                Pagination = ReadPagination(defaults), Alignment = Align(defaults[Fo + "text-align"])
            }) { CharacterStyles = characters.ToImmutable() };
        }

        private string? NamedAncestor(string family, string? name)
        {
            var names = family == "paragraph" ? _paragraphNames : _characterNames;
            for (int depth = 0; name is not null && depth < 64; depth++)
            {
                if (names.TryGetValue(name, out string? stable)) return stable;
                name = Attr(_styles.Definition(family, name), Style + "parent-style-name");
            }
            return null;
        }

        private string? NativeNamed(string family, string? name)
        {
            var names = family == "paragraph" ? _paragraphNames : _characterNames;
            for (int depth = 0; name is not null && depth < 64; depth++)
            {
                if (names.ContainsKey(name)) return name;
                name = Attr(_styles.Definition(family, name), Style + "parent-style-name");
            }
            return null;
        }

        private TextStyleProperties StyleProperties(Properties style)
        {
            var east = _styles.Font(style[Style + "font-family-asian"], style[Style + "font-name-asian"]);
            var complex = _styles.Font(style[Style + "font-family-complex"], style[Style + "font-name-complex"]);
            return new(_styles.Font(style[Fo + "font-family"], style[Style + "font-name"]),
                ValidLength(style[Fo + "font-size"], value => value is >= 1 and <= 400), Color(style[Fo + "color"]),
                Bold(style[Fo + "font-weight"]), FontFlag(style[Fo + "font-style"], "italic", "oblique"),
                FontFlag(style[Style + "text-underline-style"], "solid", "dotted", "dash", "long-dash", "wave"))
            {
                Fonts = east is null && complex is null ? null : new(EastAsian: east is null ? null : new(east),
                    ComplexScript: complex is null ? null : new(complex))
            };

            static bool? Bold(string? value) => value is null ? null : value == "bold" || Integer(value) >= 600;
            static bool? FontFlag(string? value, params string[] active) => value is null ? null : active.Contains(value);
        }

        private TextParagraphLayout? ReadLayout(Properties properties, string? nativeStyle, string? inheritedName)
        {
            ImmutableArray<TextTabStop> tabs = [];
            for (int depth = 0; nativeStyle is not null && nativeStyle != inheritedName && depth < 64; depth++)
            {
                var definition = _styles.Definition("paragraph", nativeStyle);
                if (definition?.Element(Style + "paragraph-properties")?.Element(Style + "tab-stops") is not null)
                {
                    tabs = Tabs(definition);
                    break;
                }
                nativeStyle = Attr(definition, Style + "parent-style-name");
            }
            return Layout(properties, tabs);
        }

        private static ImmutableArray<TextTabStop> Tabs(XElement? definition) =>
            (definition?.Element(Style + "paragraph-properties")?.Element(Style + "tab-stops")?.Elements(Style + "tab-stop") ?? [])
                .Select(item => new TextTabStop(Length(Attr(item, Style + "position")), Attr(item, Style + "type") switch
                {
                    "center" => TextTabAlignment.Center, "right" => TextTabAlignment.Right,
                    "char" => TextTabAlignment.Decimal, _ => TextTabAlignment.Left
                }, Attr(item, Style + "leader-text") switch
                {
                    "." => TextTabLeader.Dot, "-" => TextTabLeader.Hyphen, "_" => TextTabLeader.Underline,
                    "·" => TextTabLeader.MiddleDot, _ => TextTabLeader.None
                })).Where(item => TextParagraphLayout.ValidIndent(item.Position)).GroupBy(item => Math.Round(item.Position * 20))
                .Select(group => group.Last()).OrderBy(item => item.Position).Take(TextParagraphLayout.TabLimit).ToImmutableArray();

        private (PageSetup Page, PageHeaderFooter? Bands) ReadPage(XElement body)
        {
            var masters = styles?.Element(Office + "master-styles")?.Elements(Style + "master-page").ToArray() ?? [];
            var masterNames = new HashSet<string>(StringComparer.Ordinal);
            string? selected = null;
            foreach (var block in body.Elements())
            {
                bool table = block.Name == Table + "table";
                string? name = table || block.Name == Text + "p" || block.Name == Text + "h"
                    ? Attr(block, (table ? Table : Text) + "style-name") : null;
                for (int depth = 0; depth < 64 && name is not null; depth++)
                {
                    var definition = _styles.Definition(table ? "table" : "paragraph", name);
                    if (Attr(definition, Style + "master-page-name") is { } masterName)
                    {
                        selected ??= masterName;
                        masterNames.Add(masterName);
                        break;
                    }
                    name = Attr(definition, Style + "parent-style-name");
                }
            }
            var master = masters.FirstOrDefault(item => Attr(item, Style + "name") == selected) ?? masters.FirstOrDefault();
            if (masterNames.Count > 1)
                Loss("ODT-PAGE-STYLES", "版面", "正文使用多套页样式。编辑模型沿用首套页样式。");
            string? layoutName = Attr(master, Style + "page-layout-name");
            var layouts = new[] { styles, content }.SelectMany(item =>
                item?.Element(Office + "automatic-styles")?.Elements(Style + "page-layout") ?? []);
            var layout = layouts.FirstOrDefault(item => Attr(item, Style + "name") == layoutName) ?? layouts.FirstOrDefault();
            var page = layout?.Element(Style + "page-layout-properties");
            var fallback = new PageSetup();
            double width = Length(Attr(page, Fo + "page-width"), fallback.Width), height = Length(Attr(page, Fo + "page-height"), fallback.Height);
            string? common = Attr(page, Fo + "margin");
            double left = Length(Attr(page, Fo + "margin-left") ?? common, fallback.Left),
                right = Length(Attr(page, Fo + "margin-right") ?? common, fallback.Right),
                top = Length(Attr(page, Fo + "margin-top") ?? common, fallback.Top),
                bottom = Length(Attr(page, Fo + "margin-bottom") ?? common, fallback.Bottom);
            var header = ReadBand(master?.Element(Style + "header"));
            var footer = ReadBand(master?.Element(Style + "footer"));
            var firstHeaderElement = master?.Element(Style + "header-first");
            var firstFooterElement = master?.Element(Style + "footer-first");
            var evenHeaderElement = master?.Element(Style + "header-left");
            var evenFooterElement = master?.Element(Style + "footer-left");
            var firstHeader = firstHeaderElement is null ? header : ReadBand(firstHeaderElement);
            var firstFooter = firstFooterElement is null ? footer : ReadBand(firstFooterElement);
            var evenHeader = evenHeaderElement is null ? header : ReadBand(evenHeaderElement);
            var evenFooter = evenFooterElement is null ? footer : ReadBand(evenFooterElement);
            bool differentFirst = firstHeaderElement is not null || firstFooterElement is not null;
            bool differentEven = evenHeaderElement is not null || evenFooterElement is not null;
            if (!differentFirst) firstHeader = firstFooter = null;
            if (!differentEven) evenHeader = evenFooter = null;
            var bands = new PageHeaderFooter(header, footer, firstHeader, firstFooter, evenHeader, evenFooter,
                differentFirst, differentEven, top, bottom);
            var geometry = new PageSetup(width, height, left, top + BandHeight("header", "margin-bottom", true),
                right, bottom + BandHeight("footer", "margin-top", false));
            DocumentValidation.Page(geometry);
            return (geometry, bands.Bands().Any() || differentFirst || differentEven ? bands : null);

            double BandHeight(string name, string spacing, bool isHeader)
            {
                if (isHeader ? header is null && firstHeader is null && evenHeader is null : footer is null && firstFooter is null && evenFooter is null)
                    return 0;
                var properties = layout?.Element(Style + (name + "-style"))?.Element(Style + "header-footer-properties");
                return Math.Max(0, Length(Attr(properties, Svg + "height") ?? Attr(properties, Fo + "min-height"), 0)) +
                    Math.Max(0, Length(Attr(properties, Fo + spacing), 0));
            }
        }

        private RunningPageText? ReadBand(XElement? band)
        {
            if (band is null || Attr(band, Style + "display") is "false" or "0") return null;
            if (band.Elements().Any(item => item.Name != Text + "p" && item.Name != Text + "h"))
                Loss("ODT-PAGE-BAND", "页眉页脚", "页眉页脚中的表格、区域和其他复杂对象需要原文件保留。");
            var paragraphs = ImmutableArray.CreateBuilder<RunningTextParagraph>();
            int length = -1;
            foreach (var paragraph in band.Elements().Where(item => item.Name == Text + "p" || item.Name == Text + "h"))
            {
                token.ThrowIfCancellationRequested();
                var (format, properties) = ReadParagraphFormatting(paragraph, Guid.Empty);
                var parts = ImmutableArray.CreateBuilder<RunningTextPart>();
                ReadInlines(paragraph, format, properties, allowFloatingPictures: false, parts);
                length += 1 + parts.Sum(part => RunningPageText.PartTemplate(part).Length);
                if (length > RunningPageText.MaximumLength) throw new InvalidDataException("ODT 页眉页脚超出文字预算。");
                paragraphs.Add(new(parts.ToImmutable(), format.ExplicitAlignment || format.Alignment != ParagraphAlignment.Left
                    ? format.Alignment : null, format.StyleId, format.Layout));
            }
            if (paragraphs.Count == 0) return new RunningPageText("");
            return RunningPageText.FromNativeParagraphs(paragraphs.ToImmutable());
        }
    }

    private static TextParagraphLayout? Layout(Properties properties, ImmutableArray<TextTabStop> tabs)
    {
        var margin = properties[Fo + "margin"];
        var line = properties[Fo + "line-height"];
        TextLineSpacing? spacing = Ratio(line) is { } multiple ? new(TextLineSpacingRule.Multiple, multiple) :
            ValidLength(properties[Style + "line-height-at-least"], TextParagraphLayout.ValidSpace) is { } minimum ? new(TextLineSpacingRule.AtLeast, minimum) :
            ValidLength(line, TextParagraphLayout.ValidSpace) is { } exact ? new(TextLineSpacingRule.Exact, exact) : null;
        var result = new TextParagraphLayout(ValidLength(properties[Fo + "margin-left"] ?? margin, TextParagraphLayout.ValidIndent),
            ValidLength(properties[Fo + "margin-right"] ?? margin, TextParagraphLayout.ValidIndent),
            ValidLength(properties[Fo + "text-indent"], TextParagraphLayout.ValidIndent),
            ValidLength(properties[Fo + "margin-top"] ?? margin, TextParagraphLayout.ValidSpace),
            ValidLength(properties[Fo + "margin-bottom"] ?? margin, TextParagraphLayout.ValidSpace),
            spacing is not null && TextParagraphLayout.ValidLeading(spacing) ? spacing : null) { Tabs = tabs };
        return result == TextParagraphLayout.Empty ? null : result;
    }

    private static TextParagraphPagination? ReadPagination(Properties properties)
    {
        string? widows = properties[Fo + "widows"], orphans = properties[Fo + "orphans"];
        var pagination = new TextParagraphPagination(widows is null && orphans is null ? null : Integer(widows, 2) >= 2 && Integer(orphans, 2) >= 2,
            Keep(properties[Fo + "keep-with-next"]), Keep(properties[Fo + "keep-together"]),
            properties[Fo + "break-before"] switch { "page" => true, "auto" => false, _ => null });
        return pagination == TextParagraphPagination.Empty ? null : pagination;

        static bool? Keep(string? value) => value switch { "always" => true, "auto" => false, _ => null };
    }

    private static int Repeat(XElement element, XName name, int maximum)
    {
        string? raw = Attr(element, name);
        int count = raw is null ? 1 : Integer(raw, -1);
        if (count < 1 || count > maximum) throw new InvalidDataException("ODT 的重复内容超出读取预算。");
        return count;
    }
}
