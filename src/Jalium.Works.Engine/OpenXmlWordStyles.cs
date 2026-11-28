using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string StyleSheetIdentityKey = "word:styleSheet";
    private static readonly Guid StyleSheetMarker = new("7f1e9d39-de7b-4a98-a49c-60f20dcbbaca");

    private static TextStyleSheet? ReadWordStyles(PackageReader package, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices, out TextTableStyleSheet? tableStyles)
    {
        tableStyles = null;
        if (package.Related(part, "styles") is not { } path || package.TryXml(path) is not { } root)
            return null;
        tableStyles = ReadWordTableStyles(package, root, path, notices);
        if (package.UsesWorksIdentities && package.Identity(StyleSheetIdentityKey) != StyleSheetMarker)
            return null;
        bool unsupported = root.Elements().Any(child => child.Name.LocalName is not ("style" or "docDefaults" or "latentStyles"));
        var defaults = Child(root, "docDefaults");
        var defaultFormat = ReadWordStyleProperties(Child(Child(defaults, "rPrDefault"), "rPr"), Child(Child(defaults, "pPrDefault"), "pPr"), ref unsupported);
        var styles = new Dictionary<string, TextParagraphStyle>(StringComparer.Ordinal);
        string? defaultStyle = null;
        foreach (var definition in Items(root, "style"))
        {
            package.CheckCancellation();
            string? id = Attr(definition, "styleId");
            string? kind = Attr(definition, "type");
            if (kind == "table") continue;
            if (kind != "paragraph")
            {
                if (!package.UsesWorksIdentities || id is not ("Hyperlink" or "FootnoteReference" or "EndnoteReference" or "DefaultParagraphFont"))
                    unsupported = true;
                continue;
            }
            if (styles.Count == TextStyleResolver.MaximumStyles || !TextStyleResolver.ValidId(id) || styles.ContainsKey(id!))
            {
                unsupported = true;
                continue;
            }
            string? name = Attr(Child(definition, "name"), "val");
            var format = ReadWordStyleProperties(Child(definition, "rPr"), Child(definition, "pPr"), ref unsupported);
            if (definition.Elements().Any(child => child.Name.LocalName is not
                ("name" or "basedOn" or "next" or "qFormat" or "uiPriority" or "semiHidden" or "unhideWhenUsed" or "pPr" or "rPr")))
                unsupported = true;
            styles.Add(id!, new(id!, TextStyleResolver.ValidName(name) ? name! : id!, Attr(Child(definition, "basedOn"), "val"), format));
            if (Attr(definition, "default") is "1" or "true" or "on") defaultStyle = id;
        }
        foreach (var style in styles.Values.ToArray())
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { style.Id };
            for (string? next = style.BasedOn; next is not null;)
            {
                if (!visited.Add(next) || !styles.TryGetValue(next, out var parent))
                {
                    styles[style.Id] = style with { BasedOn = null };
                    unsupported = true;
                    break;
                }
                next = parent.BasedOn;
            }
        }
        if (unsupported)
            notices.Add(Loss("DOC-STYLESET", path, "部分样式元数据、主题或链接样式以原文件保留。编辑副本保存受支持的样式。"));
        if (styles.Count == 0 && defaultFormat is null) return null;
        return new([.. styles.Values], defaultStyle, defaultFormat);

    }

    private static TextStyleProperties? ReadWordStyleProperties(XElement? run, XElement? paragraph, ref bool unsupported)
    {
        if (run?.Elements().Any(child => child.Name.LocalName is not
                ("rFonts" or "sz" or "color" or "b" or "i" or "u" or "lang" or "noProof")) == true ||
            paragraph?.Elements().Any(child => child.Name.LocalName is not ("jc" or "spacing" or "outlineLvl")) == true)
            unsupported = true;
        var fonts = Child(run, "rFonts");
        string? font = Attr(fonts, "ascii") ?? Attr(fonts, "hAnsi") ?? Attr(fonts, "eastAsia") ?? Attr(fonts, "cs");
        if (fonts?.Attributes().Any(attribute => attribute.Name.LocalName.EndsWith("Theme", StringComparison.OrdinalIgnoreCase) ||
            (attribute.Name.LocalName is "ascii" or "hAnsi" or "eastAsia" or "cs") && attribute.Value != font) == true ||
            Child(run, "color")?.Attributes().Any(attribute => attribute.Name.LocalName.StartsWith("theme", StringComparison.OrdinalIgnoreCase)) == true)
            unsupported = true;
        if (font is not null && !TextStyleResolver.ValidName(font)) { unsupported = true; font = null; }
        var format = ReadWordRunFormat(run);
        var spacing = Child(paragraph, "spacing");
        if (spacing?.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name.LocalName is not ("before" or "after")) == true)
            unsupported = true;
        var properties = new TextStyleProperties(font, format.PointSize, format.Color,
            StyleFlag(run, "b"), StyleFlag(run, "i"), StyleFlag(run, "u"),
            ReadWordAlignment(Attr(Child(paragraph, "jc"), "val")),
            ReadSpace(spacing, "before", ref unsupported), ReadSpace(spacing, "after", ref unsupported), ReadWordOutline(Attr(Child(paragraph, "outlineLvl"), "val")));
        return properties == new TextStyleProperties() ? null : properties;

        static double? ReadSpace(XElement? spacing, string name, ref bool unsupported)
        {
            if (Attr(spacing, name) is not { } source) return null;
            if (OptionalInt(source) is >= 0 and <= 31680 and var value) return value / 20d;
            unsupported = true;
            return null;
        }
    }

    private static ParagraphAlignment? ReadWordAlignment(string? value) => value switch
    {
        "left" or "start" => ParagraphAlignment.Left, "center" => ParagraphAlignment.Center,
        "right" or "end" => ParagraphAlignment.Right, "both" or "distribute" => ParagraphAlignment.Justify, _ => null
    };

    private static int? ReadWordOutline(string? value) => OptionalInt(value) switch
    {
        >= 0 and < 9 and var level => level + 1, 9 => 0, _ => null
    };

    private static bool? StyleFlag(XElement? properties, string name) => Child(properties, name) is { } property
        ? Attr(property, "val") is not ("0" or "false" or "off" or "none") : null;

    private static XElement? WriteWordStyleAlignment(ParagraphAlignment? alignment) =>
        alignment is { } value ? StyleProperty("jc", value switch
        {
            ParagraphAlignment.Center => "center", ParagraphAlignment.Right => "right",
            ParagraphAlignment.Justify => "both", _ => "left"
        }) : null;

    private static XElement? WriteWordStyleOutline(int? outline) =>
        outline is { } level ? StyleProperty("outlineLvl", level == 0 ? 9 : level - 1) : null;

    private static XElement StyleProperty(string name, object value) => new(W + name, new XAttribute(W + "val", value));

    private static XElement? WriteStyleRunFormat(TextStyleProperties? properties)
    {
        if (properties is null) return null;
        var overrides = TextFormatOverride.None;
        if (properties.Bold == false) overrides |= TextFormatOverride.Bold;
        if (properties.Italic == false) overrides |= TextFormatOverride.Italic;
        if (properties.Underline == false) overrides |= TextFormatOverride.Underline;
        return WriteWordRunFormat(new(properties.Font, properties.PointSize, properties.Color, properties.Bold == true,
            properties.Italic == true, properties.Underline == true) { ExplicitOverrides = overrides });
    }

    private static XElement? WriteStyleParagraphFormat(TextStyleProperties? format)
    {
        if (format is null) return null;
        var space = new XElement(W + "spacing",
            format.SpaceBefore is { } before ? new XAttribute(W + "before", (int)Math.Round(before * 20)) : null,
            format.SpaceAfter is { } after ? new XAttribute(W + "after", (int)Math.Round(after * 20)) : null);
        var result = new XElement(W + "pPr", space.HasAttributes ? space : null,
            WriteWordStyleAlignment(format.Alignment), WriteWordStyleOutline(format.OutlineLevel));
        return result.HasElements ? result : null;
    }

    private static IEnumerable<XElement> WriteNamedParagraphStyles(TextStyleSheet sheet)
    {
        foreach (var style in sheet.ParagraphStyles)
        {
            var run = WriteStyleRunFormat(style.Properties);
            yield return new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", style.Id),
                style.Id == sheet.DefaultStyleId ? new XAttribute(W + "default", 1) : null, StyleProperty("name", style.Name),
                style.BasedOn is { } parent ? StyleProperty("basedOn", parent) : null, new XElement(W + "qFormat"),
                WriteStyleParagraphFormat(style.Properties), run?.HasElements == true ? run : null);
        }
    }
}
