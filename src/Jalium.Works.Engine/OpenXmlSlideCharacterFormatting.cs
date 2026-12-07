using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static SlideCharacterFormatting? ReadCharacterFormatting(XElement? properties,
        Func<XElement?, SlidePaint?> readPaint, out bool limited)
    {
        var paint = readPaint(properties);
        string? underline = Attr(properties, "u");
        limited = paint is { Value: null } || underline is not (null or "none" or "sng") ||
            Attr(properties, "baseline") is not (null or "0") || Attr(properties, "strike") is not (null or "noStrike") ||
            properties?.Elements().Any(element => element.Name.LocalName is not ("solidFill" or "latin" or "ea" or "cs" or "sym")) == true;
        var style = new SlideCharacterFormatting(
            PointSize: Attr(properties, "sz") is { } size ? Math.Clamp(Number(size, 2400) / 100, 1, 400) : null,
            Color: paint is { Value: not null } ? paint : null,
            Bold: Flag("b"), Italic: Flag("i"), Underline: underline is null ? null : underline != "none",
            LatinFont: Family("latin", eastAsian: false), EastAsianFont: Family("ea", eastAsian: true));
        return style == SlideCharacterFormatting.Empty ? null : style;

        bool? Flag(string name) => Attr(properties, name) switch { "1" or "true" => true, "0" or "false" => false, _ => null };
        string? Family(string script, bool eastAsian) => Attr(Child(properties, script), "typeface") is { Length: > 0 } font &&
            SlideCharacterFormatting.ValidFont(font, eastAsian) ? font : null;
    }

    private static XElement? WriteCharacterFormatting(string name, SlideCharacterFormatting? style) =>
        style is null || style == SlideCharacterFormatting.Empty ? null : new(A + name,
            style.PointSize is { } size ? new XAttribute("sz", (int)Math.Round(size * 100)) : null,
            style.Bold is { } bold ? new XAttribute("b", bold ? 1 : 0) : null,
            style.Italic is { } italic ? new XAttribute("i", italic ? 1 : 0) : null,
            style.Underline is { } underlined ? new XAttribute("u", underlined ? "sng" : "none") : null,
            DesignFill(style.Color), WriteSlideFont("latin", style.LatinFont), WriteSlideFont("ea", style.EastAsianFont));
}
