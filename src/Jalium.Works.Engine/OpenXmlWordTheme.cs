using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly ImmutableDictionary<string, string> WordThemeMappingAttributes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bg1"] = "background1", ["t1"] = "text1", ["bg2"] = "background2", ["t2"] = "text2",
            ["accent1"] = "accent1", ["accent2"] = "accent2", ["accent3"] = "accent3", ["accent4"] = "accent4",
            ["accent5"] = "accent5", ["accent6"] = "accent6", ["hyperlink"] = "hyperlink", ["followedHyperlink"] = "followedHyperlink"
        }.ToImmutableDictionary(StringComparer.Ordinal);

    private static TextTheme? ReadWordTheme(PackageReader package, string part, XElement? settings,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (package.Related(part, "theme") is not { } path || package.TryXml(path) is not { } root) return null;
        var elements = Child(root, "themeElements");
        var sourceColors = Child(elements, "clrScheme");
        var sourceFonts = Child(elements, "fontScheme");
        var fallback = TextTheme.CreateDefault();
        var colors = fallback.Colors.ToBuilder();
        bool unsupported = false;
        foreach (var key in SlideDesignProjection.ColorSlots)
        {
            var color = Child(sourceColors, key)?.Elements().FirstOrDefault();
            var value = color?.Name.LocalName switch
            {
                "srgbClr" => HexColor(Attr(color, "val")),
                "sysClr" => HexColor(Attr(color, "lastClr")),
                _ => null
            };
            if (value is null || color!.HasElements) unsupported = true;
            if (value is not null) colors[key] = value;
        }
        var map = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var attribute in Child(settings, "clrSchemeMapping")?.Attributes() ?? [])
        {
            if (attribute.IsNamespaceDeclaration) continue;
            if (!WordThemeMappingAttributes.TryGetValue(attribute.Name.LocalName, out var name) ||
                !TextTheme.ColorNames.TryGetValue(attribute.Value, out var target))
            {
                unsupported = true;
                continue;
            }
            map[name] = target;
        }
        var languages = Child(settings, "themeFontLang");
        string? nameValue = Attr(root, "name");
        var theme = new TextTheme(TextStyleResolver.ValidName(nameValue) ? nameValue! : fallback.Name, colors.ToImmutable(),
            ReadFamily(Child(sourceFonts, "majorFont")), ReadFamily(Child(sourceFonts, "minorFont")))
        {
            ColorMapping = map.ToImmutable(), LatinLanguage = Language("val"),
            EastAsianLanguage = Language("eastAsia"), ComplexScriptLanguage = Language("bidi")
        };
        if (unsupported)
            notices.Add(Loss("DOC-THEME", path, "部分主题颜色、字体映射或颜色效果使用备用值。"));
        return theme;

        TextThemeFontFamily ReadFamily(XElement? family)
        {
            var fonts = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (var child in Items(family, "font"))
            {
                string? script = Attr(child, "script"), typeface = Attr(child, "typeface");
                if (fonts.Count >= 256 || script is not { Length: 4 } || !script.All(char.IsAsciiLetter) ||
                    !TextStyleResolver.ValidName(typeface)) { unsupported = true; continue; }
                fonts[script] = typeface!;
            }
            return new(Typeface("latin"), Typeface("ea"), Typeface("cs")) { SupplementalFonts = fonts.ToImmutable() };

            string? Typeface(string key)
            {
                string? value = Attr(Child(family, key), "typeface");
                if (string.IsNullOrEmpty(value)) return null;
                if (TextStyleResolver.ValidName(value)) return value;
                unsupported = true;
                return null;
            }
        }

        string? Language(string key)
        {
            var value = Attr(languages, key);
            if (value is null || value is { Length: > 0 and <= 63 } && value.All(c => c == '-' || char.IsAsciiLetterOrDigit(c))) return value;
            unsupported = true;
            return null;
        }
    }

    private static XElement WriteWordTheme(TextTheme theme)
    {
        var root = DeckTheme();
        root.SetAttributeValue("name", theme.Name);
        var elements = Child(root, "themeElements")!;
        var colors = Child(elements, "clrScheme")!;
        colors.SetAttributeValue("name", theme.Name);
        foreach (var (slot, color) in theme.Colors)
            Child(colors, slot)!.ReplaceNodes(new XElement(A + "srgbClr", new XAttribute("val", color[1..])));
        Child(elements, "fontScheme")!.ReplaceWith(new XElement(A + "fontScheme", new XAttribute("name", theme.Name),
            Family("majorFont", theme.MajorFonts), Family("minorFont", theme.MinorFonts)));
        return root;

        static XElement Family(string key, TextThemeFontFamily family) => new(A + key,
            Font("latin", family.Latin), Font("ea", family.EastAsian), Font("cs", family.ComplexScript),
            family.SupplementalFonts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new XElement(A + "font",
                new XAttribute("script", pair.Key), new XAttribute("typeface", pair.Value))));

        static XElement Font(string key, string? font) => new(A + key, new XAttribute("typeface", font ?? ""));
    }

    private static IEnumerable<XElement> WriteWordThemeSettings(TextTheme? theme)
    {
        if (theme is null) yield break;
        var languages = new XElement(W + "themeFontLang",
            theme.LatinLanguage is { } latin ? new XAttribute(W + "val", latin) : null,
            theme.EastAsianLanguage is { } east ? new XAttribute(W + "eastAsia", east) : null,
            theme.ComplexScriptLanguage is { } complex ? new XAttribute(W + "bidi", complex) : null);
        if (languages.HasAttributes) yield return languages;
        if (theme.ColorMapping.IsEmpty) yield break;
        var mappings = new XElement(W + "clrSchemeMapping");
        foreach (var (attribute, role) in WordThemeMappingAttributes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            if (theme.ColorMapping.TryGetValue(role, out var slot))
                mappings.Add(new XAttribute(W + attribute, NativeWordColorSlot(slot)));
        if (mappings.HasAttributes) yield return mappings;

        static string NativeWordColorSlot(string slot) => slot switch
        {
            "dk1" => "dark1", "dk2" => "dark2", "lt1" => "light1", "lt2" => "light2",
            "hlink" => "hyperlink", "folHlink" => "followedHyperlink", _ => slot
        };
    }

    private static string? ReadWordFonts(XElement? fonts, out TextScriptFonts? scriptFonts)
    {
        var ascii = Font("ascii", "asciiTheme");
        var high = Font("hAnsi", "hAnsiTheme");
        var latin = ascii ?? high;
        var east = Font("eastAsia", "eastAsiaTheme");
        var complex = Font("cs", "cstheme");
        var distinctHigh = high == latin ? null : high;
        scriptFonts = latin is null && east is null && complex is null ? null : new(latin, east, complex, distinctHigh);
        if (latin is { Family: { } uniform, ThemeRole: null } && east == latin && (complex is null || complex == latin) && distinctHigh is null)
        {
            scriptFonts = null;
            return uniform;
        }
        return null;

        TextFontReference? Font(string name, string theme)
        {
            var family = Attr(fonts, name);
            var role = Attr(fonts, theme) switch
            {
                "majorAscii" or "majorHAnsi" => TextThemeFontRole.MajorLatin,
                "minorAscii" or "minorHAnsi" => TextThemeFontRole.MinorLatin,
                "majorEastAsia" => TextThemeFontRole.MajorEastAsian, "minorEastAsia" => TextThemeFontRole.MinorEastAsian,
                "majorBidi" => TextThemeFontRole.MajorComplexScript, "minorBidi" => TextThemeFontRole.MinorComplexScript,
                _ => (TextThemeFontRole?)null
            };
            // Word also writes the theme labels as font names when they are selected via automation.
            bool? major = family?.Trim().ToUpperInvariant() switch
            {
                "+HEADINGS" => true, "+BODY" => false, _ => null
            };
            if (major is { } heading)
            {
                role ??= name switch
                {
                    "eastAsia" => heading ? TextThemeFontRole.MajorEastAsian : TextThemeFontRole.MinorEastAsian,
                    "cs" => heading ? TextThemeFontRole.MajorComplexScript : TextThemeFontRole.MinorComplexScript,
                    _ => heading ? TextThemeFontRole.MajorLatin : TextThemeFontRole.MinorLatin
                };
                family = null;
            }
            if (!TextStyleResolver.ValidName(family)) family = null;
            return family is not null || role.HasValue ? new(family, role) : null;
        }
    }

    private static TextThemeColor? ReadWordThemeColor(XElement? element)
    {
        string? slot = Attr(element, "themeColor");
        return slot is not null && TextTheme.ColorNames.ContainsKey(slot) ? new(slot, Adjustment("themeTint"), Adjustment("themeShade")) : null;

        byte? Adjustment(string key) =>
            byte.TryParse(Attr(element, key), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte adjustment)
                ? adjustment : null;
    }

    private static XElement? WriteWordFonts(TextFormat format)
    {
        var font = format.Font is { Length: > 0 } direct ? new TextFontReference(direct) : null;
        var latin = format.Fonts?.Latin ?? font;
        var result = new XElement(W + "rFonts", Font("ascii", "asciiTheme", latin, useAscii: true),
            Font("hAnsi", "hAnsiTheme", format.Fonts?.HighAnsi ?? latin),
            Font("eastAsia", "eastAsiaTheme", format.Fonts?.EastAsian ?? font), Font("cs", "cstheme", format.Fonts?.ComplexScript));
        return result.HasAttributes ? result : null;

        static IEnumerable<XAttribute> Font(string key, string themeKey, TextFontReference? reference, bool useAscii = false)
        {
            if (reference?.Family is { } family) yield return new XAttribute(W + key, family);
            if (reference?.ThemeRole is not { } role) yield break;
            yield return new XAttribute(W + themeKey, role switch
            {
                TextThemeFontRole.MajorLatin => useAscii ? "majorAscii" : "majorHAnsi",
                TextThemeFontRole.MinorLatin => useAscii ? "minorAscii" : "minorHAnsi",
                TextThemeFontRole.MajorEastAsian => "majorEastAsia", TextThemeFontRole.MinorEastAsian => "minorEastAsia",
                TextThemeFontRole.MajorComplexScript => "majorBidi", _ => "minorBidi"
            });
        }
    }

    private static XElement? WriteWordColor(TextFormat format)
    {
        var direct = HexColor(format.Color);
        var theme = format.ThemeColor;
        if (direct is null && theme is null) return null;
        return new XElement(W + "color", new XAttribute(W + "val", direct is null ? "auto" : direct[1..]),
            theme is null ? null : new XAttribute(W + "themeColor", theme.Slot),
            theme?.Tint is { } tint ? new XAttribute(W + "themeTint", tint.ToString("X2", CultureInfo.InvariantCulture)) : null,
            theme?.Shade is { } shade ? new XAttribute(W + "themeShade", shade.ToString("X2", CultureInfo.InvariantCulture)) : null);
    }
}
