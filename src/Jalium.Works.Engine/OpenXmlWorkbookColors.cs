using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly string[] WorkbookThemeKeys = ["lt1", "dk1", "lt2", "dk2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink"];
    internal static string DefaultIndexedWorkbookColor(int index) => "#" + WorkbookCellPalette.DefaultIndexed[index];

    internal static ImmutableArray<string> WorkbookThemeColors(XElement? theme)
    {
        var scheme = ChildrenDeep(theme, "clrScheme").FirstOrDefault();
        return scheme is null ? [] : WorkbookThemeKeys.Select((name, index) =>
        {
            var node = Child(scheme, name)?.Elements().FirstOrDefault();
            return HexColor(Attr(node, "lastClr") ?? Attr(node, "val")) ?? WorkbookCellPalette.DefaultTheme[index];
        }).ToImmutableArray();
    }

    private sealed class WorkbookColors
    {
        public WorkbookCellPalette? Palette { get; }

        public WorkbookColors(XElement? theme, XElement? styles)
        {
            var colors = WorkbookThemeColors(theme);
            var indexed = Items(Child(Child(styles, "colors"), "indexedColors"), "rgbColor").Take(64)
                .Select((node, index) => HexColor(Attr(node, "rgb")) ?? DefaultIndexedWorkbookColor(index)).ToImmutableArray();
            if (!colors.IsEmpty || !indexed.IsEmpty) Palette = new(colors, indexed);
        }

        public static bool IsAutomatic(XElement? node) =>
            node is not null && (Flag(node, "auto") || Attr(node, "indexed") == "64");

        public string? Resolve(XElement? node)
        {
            if (IsAutomatic(node) || ReadWorksheetCellColor(node) is not { } color) return null;
            return (Palette ?? WorkbookCellPalette.Default).Resolve(color);
        }

    }

    private static WorksheetCellColor? ReadWorksheetCellColor(XElement? node)
    {
        if (node is null || !HasOnlyAttributes(node, "auto", "rgb", "theme", "indexed", "tint")) return null;
        double tint = Attr(node, "tint") is { } tintText ? Number(tintText, double.NaN) : 0;
        WorksheetCellColor? color = Flag(node, "auto") ? new(WorksheetColorSource.Automatic, Tint: tint) :
            HexColor(Attr(node, "rgb")) is { } rgb ? new(WorksheetColorSource.Rgb, rgb, Tint: tint) :
            Attr(node, "theme") is { } theme ? new(WorksheetColorSource.Theme, Index: Integer(theme, -1), Tint: tint) :
            Attr(node, "indexed") is { } index ? new(WorksheetColorSource.Indexed, Index: Integer(index, -1), Tint: tint) : null;
        return color is { IsValid: true } ? color : null;
    }

    private static XElement? WriteWorksheetCellColor(string element, WorksheetCellColor? color)
    {
        if (color is null) return null;
        var reference = color.Source switch
        {
            WorksheetColorSource.Rgb => new XAttribute("rgb", "FF" + ColorValue(color.Rgb)),
            WorksheetColorSource.Theme => new XAttribute("theme", color.Index),
            WorksheetColorSource.Indexed => new XAttribute("indexed", color.Index),
            _ => new XAttribute("auto", 1)
        };
        return new XElement(S + element, reference, color.Tint == 0 ? null : new XAttribute("tint", color.Tint));
    }

    private static XElement WriteWorkbookCellTheme(WorkbookCellPalette? palette, WorkbookFontTheme? fontTheme, WorkbookGridFont? font)
    {
        var theme = DeckTheme();
        var elements = Child(theme, "themeElements")!;
        var colors = Child(elements, "clrScheme")!;
        for (int index = 0; index < WorkbookThemeKeys.Length; index++)
        {
            string value = (palette ?? WorkbookCellPalette.Default).Resolve(new(WorksheetColorSource.Theme, Index: index));
            Child(colors, WorkbookThemeKeys[index])!.ReplaceNodes(new XElement(A + "srgbClr", new XAttribute("val", value[1..])));
        }
        var scheme = Child(elements, "fontScheme")!;
        var fonts = fontTheme ?? WorkbookFontTheme.Default;
        Family("majorFont", fonts.Major);
        Family("minorFont", fonts.Minor);
        return theme;

        void Family(string name, WorksheetThemeFontFamily family)
        {
            var element = Child(scheme, name)!;
            Child(element, "latin")?.SetAttributeValue("typeface",
                fontTheme is null && font is { Theme: WorksheetThemeFontRole.None } && name == "minorFont" ? font.Family : family.Latin);
            Child(element, "ea")?.SetAttributeValue("typeface", family.EastAsian ?? "");
            Child(element, "cs")?.SetAttributeValue("typeface", family.ComplexScript ?? "");
            if (fontTheme is not null)
            {
                Items(element, "font").Remove();
                element.Add(family.Scripts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new XElement(A + "font",
                    new XAttribute("script", pair.Key), new XAttribute("typeface", pair.Value))));
            }
        }
    }
}
