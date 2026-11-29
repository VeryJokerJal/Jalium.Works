using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static bool SpreadsheetFontFlag(XElement? font, string name) =>
        Child(font, name) is { } element && Attr(element, "val") is not ("0" or "false");

    private static WorksheetThemeFontRole ReadWorksheetFontRole(XElement? font) => Attr(Child(font, "scheme"), "val") switch
    {
        "major" => WorksheetThemeFontRole.Major, "minor" => WorksheetThemeFontRole.Minor, _ => WorksheetThemeFontRole.None
    };

    private static WorksheetFontDetails? ReadWorksheetFontDetails(XElement? font, bool gridFont, WorkbookFontTheme? fontTheme, ref bool limited)
    {
        if (font is null) return null;
        var underline = Child(font, "u");
        string? underlineValue = Attr(underline, "val");
        string? baseline = Attr(Child(font, "vertAlign"), "val");
        var color = ReadWorksheetCellColor(Child(font, "color"));
        limited |= font.Elements().Any(node => node.Name.LocalName is not
            ("name" or "sz" or "family" or "color" or "scheme" or "charset" or "b" or "i" or "u" or "strike" or "vertAlign")) ||
            underlineValue is not (null or "none" or "single" or "double" or "singleAccounting" or "doubleAccounting") ||
            baseline is not (null or "baseline" or "superscript" or "subscript") || color is null && Child(font, "color") is not null;
        var decoration = underlineValue switch
        {
            "double" => WorksheetUnderline.Double, "singleAccounting" => WorksheetUnderline.SingleAccounting,
            "doubleAccounting" => WorksheetUnderline.DoubleAccounting, "none" => WorksheetUnderline.None,
            _ => underline is null ? WorksheetUnderline.None : WorksheetUnderline.Single
        };
        var alignment = baseline switch
        {
            "superscript" => WorksheetFontBaseline.Superscript, "subscript" => WorksheetFontBaseline.Subscript,
            _ => WorksheetFontBaseline.Baseline
        };
        var role = gridFont ? WorksheetThemeFontRole.None : ReadWorksheetFontRole(font);
        var details = new WorksheetFontDetails(decoration, SpreadsheetFontFlag(font, "strike"), alignment, role,
            gridFont || color is { Source: WorksheetColorSource.Rgb, Tint: 0 } ? null : color)
        {
            ThemeScript = fontTheme?.Identify(role, Attr(Child(font, "name"), "val"))
        };
        return details.IsDefault ? null : details;
    }

    private static XElement WriteWorksheetFont(bool bold, bool italic, string family, double points, WorksheetFontDetails details)
        => new(S + "font", bold ? new XElement(S + "b") : null, italic ? new XElement(S + "i") : null,
            details.StrikeThrough ? new XElement(S + "strike") : null,
            details.Underline == WorksheetUnderline.None ? null : new XElement(S + "u", new XAttribute("val", CellDecorationName(details.Underline))),
            details.Baseline == WorksheetFontBaseline.Baseline ? null : new XElement(S + "vertAlign", new XAttribute("val", CellDecorationName(details.Baseline))),
            new XElement(S + "sz", new XAttribute("val", points)),
            WriteWorksheetCellColor("color", details.Color), new XElement(S + "name", new XAttribute("val", family)),
            details.Theme == WorksheetThemeFontRole.None ? null : new XElement(S + "scheme", new XAttribute("val", CellDecorationName(details.Theme))));

    private static WorkbookFontTheme? ReadWorkbookFontTheme(XElement? theme)
    {
        var scheme = Child(Child(theme, "themeElements"), "fontScheme");
        if (scheme is null) return null;
        return new(Family("majorFont", WorkbookFontTheme.Default.Major), Family("minorFont", WorkbookFontTheme.Default.Minor));

        WorksheetThemeFontFamily Family(string name, WorksheetThemeFontFamily fallback)
        {
            var family = Child(scheme, name);
            var scripts = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (var entry in Items(family, "font"))
                if (Attr(entry, "script") is { } key && WorksheetThemeFontFamily.ValidSupplementalScript(key) &&
                    Attr(entry, "typeface") is { } value && WorksheetThemeFontFamily.ValidFamily(value) && scripts.Count < 128)
                    scripts.TryAdd(key, value);
            return new(Read("latin") ?? fallback.Latin, Read("ea"), Read("cs")) { Scripts = scripts.ToImmutable() };

            string? Read(string slot)
            {
                string? value = Attr(Child(family, slot), "typeface");
                return WorksheetThemeFontFamily.ValidFamily(value) ? value : null;
            }
        }
    }
}
