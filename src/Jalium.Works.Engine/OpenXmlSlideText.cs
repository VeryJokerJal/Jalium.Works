using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static SlideTextBox? ReadSlideTextBox(XElement? body, XElement? inheritedBody, XElement? runProperties,
        XElement? fontScheme, SlideObjectKind kind, XElement? placeholder, out bool limited)
    {
        limited = false;
        if (body is null)
            return null;
        var properties = Child(body, "bodyPr");
        var inherited = Child(inheritedBody, "bodyPr");
        var autoFit = AutoFit(properties) ?? AutoFit(inherited);
        var fit = autoFit?.Name.LocalName switch
        {
            "noAutofit" => SlideTextFit.None,
            "normAutofit" => SlideTextFit.ShrinkText,
            "spAutoFit" => SlideTextFit.GrowShape,
            _ => SlideTextFit.Default
        };
        var spacing = Items(body, "p").Select(p => ReadSlideParagraphLineSpacing(
            Child(Child(p, "pPr"), "lnSpc") ?? Child(Child(Child(body, "lstStyle"), "lvl1pPr"), "lnSpc") ??
            Child(Child(Items(inheritedBody, "p").FirstOrDefault(), "pPr"), "lnSpc"))).Distinct().Take(2).ToArray();
        bool rich = HasRichSlideText(body);
        var (points, ratio) = rich ? ReadSlideParagraphLineSpacing(Child(SlideTextDefaultParagraph(body), "lnSpc")) : spacing.FirstOrDefault();
        var direction = ReadSlideTextDirection(Setting("vert"));
        var columnOrder = ReadSlideColumnOrder(Setting("rtlCol"));
        limited = (Setting("vert") is not null && direction is null) || (Setting("rtlCol") is not null && columnOrder is null) ||
            Setting("anchor") is "just" or "dist" || Setting("rot") is not (null or "0") ||
            Setting("anchorCtr") is "1" or "true";
        bool major = Attr(placeholder, "type") is "title" or "ctrTitle";
        var box = new SlideTextBox(Inset("lIns", 7.2), Inset("tIns", 3.6), Inset("rIns", 7.2), Inset("bIns", 3.6),
            Setting("anchor") switch { "ctr" => SlideTextAnchor.Center, "b" => SlideTextAnchor.Bottom, _ => SlideTextAnchor.Top },
            Setting("wrap") != "none", fit,
            Math.Clamp(Ratio(Attr(autoFit, "fontScale"), 1), 0.01, 1),
            Math.Clamp(Ratio(Attr(autoFit, "lnSpcReduction"), 0), 0, 132), points, ratio,
            FontName("latin", SlideTextBox.DefaultLatinFont), FontName("ea", SlideTextBox.DefaultEastAsianFont),
            (int)Math.Clamp(Number(Setting("numCol"), 1), 1, 16), Math.Clamp(Number(Setting("spcCol")) / EmuPerPoint, 0, 4_032))
        {
            Direction = direction ?? SlideTextDirection.Horizontal,
            RightToLeftColumns = columnOrder ?? false
        };
        return box == SlideTextBox.DefaultFor(kind) ? null : box;

        string? Setting(string name) => Attr(properties, name) ?? Attr(inherited, name);
        double Inset(string name, double fallback) =>
            Math.Clamp(Number(Setting(name), fallback * EmuPerPoint), int.MinValue, int.MaxValue) / EmuPerPoint;
        static XElement? AutoFit(XElement? node) =>
            node?.Elements().FirstOrDefault(element => element.Name.LocalName is "noAutofit" or "normAutofit" or "spAutoFit");
        string? FontName(string script, string defaultName)
        {
            var explicitName = Attr(Child(runProperties, script), "typeface");
            if (!string.IsNullOrWhiteSpace(explicitName) && !explicitName.StartsWith('+'))
                return explicitName is { Length: <= 127 } && explicitName != defaultName ? explicitName : null;
            bool referenceMajor = explicitName?.StartsWith("+mj-", StringComparison.Ordinal) == true ||
                (explicitName is null && major);
            var collection = Child(fontScheme, referenceMajor ? "majorFont" : "minorFont");
            var name = Attr(Child(collection, script), "typeface");
            if (script == "ea" && string.IsNullOrWhiteSpace(name))
                name = Attr(Items(collection, "font").FirstOrDefault(item => Attr(item, "script") == "Hans"), "typeface");
            return !string.IsNullOrWhiteSpace(name) && name.Length <= 127 && name != defaultName ? name : null;
        }
    }

    private static XElement WriteSlideTextBox(SlideObject item, SlideTextBox box)
    {
        if (item.Design?.TextBody is { } body) return WriteTextBodyFormatting(body);
        if (item.Design?.PlaceholderIndex is not null)
            return WriteTextBodyFormatting(new(box.LeftInset, box.TopInset, box.RightInset, box.BottomInset,
                box.Anchor, box.Wrap, new(box.Fit == SlideTextFit.Default ? SlideTextFit.None : box.Fit,
                    box.FontScale, box.LineSpaceReduction), box.Columns, box.ColumnGap)
            {
                Direction = box.Direction,
                RightToLeftColumns = box.RightToLeftColumns
            });
        return WriteSlideTextBox(box);
    }

    private static XElement WriteSlideTextBox(SlideTextBox box) => new(A + "bodyPr",
        new XAttribute("lIns", Emu(box.LeftInset)), new XAttribute("rIns", Emu(box.RightInset)),
        new XAttribute("tIns", Emu(box.TopInset)), new XAttribute("bIns", Emu(box.BottomInset)),
        box.Wrap ? null : new XAttribute("wrap", "none"),
        box.Anchor == SlideTextAnchor.Top ? null : new XAttribute("anchor", box.Anchor == SlideTextAnchor.Center ? "ctr" : "b"),
        box.Direction == SlideTextDirection.Horizontal ? null : new XAttribute("vert", SlideTextDirectionToken(box.Direction)),
        box.RightToLeftColumns ? new XAttribute("rtlCol", "1") : null,
        box.Columns != 1 ? new XAttribute("numCol", box.Columns) : null,
        box.ColumnGap != 0 ? new XAttribute("spcCol", Emu(box.ColumnGap)) : null,
        box.Fit switch
        {
            SlideTextFit.None => new XElement(A + "noAutofit"),
            SlideTextFit.ShrinkText => new XElement(A + "normAutofit",
                new XAttribute("fontScale", (int)Math.Round(100_000 * box.FontScale)),
                new XAttribute("lnSpcReduction", (int)Math.Round(100_000 * box.LineSpaceReduction))),
            SlideTextFit.GrowShape => new XElement(A + "spAutoFit"),
            _ => null
        });

    private static SlideTextDirection? ReadSlideTextDirection(string? value) => value switch
    {
        "horz" => SlideTextDirection.Horizontal,
        "vert" => SlideTextDirection.Rotate90,
        "vert270" => SlideTextDirection.Rotate270,
        "eaVert" => SlideTextDirection.EastAsianVertical,
        "mongolianVert" => SlideTextDirection.MongolianVertical,
        "wordArtVert" => SlideTextDirection.Stacked,
        "wordArtVertRtl" => SlideTextDirection.StackedRightToLeft,
        _ => null
    };

    private static string SlideTextDirectionToken(SlideTextDirection direction) => direction switch
    {
        SlideTextDirection.Horizontal => "horz",
        SlideTextDirection.Rotate90 => "vert",
        SlideTextDirection.Rotate270 => "vert270",
        SlideTextDirection.EastAsianVertical => "eaVert",
        SlideTextDirection.MongolianVertical => "mongolianVert",
        SlideTextDirection.Stacked => "wordArtVert",
        SlideTextDirection.StackedRightToLeft => "wordArtVertRtl",
        _ => throw new ArgumentOutOfRangeException(nameof(direction))
    };

    private static bool? ReadSlideColumnOrder(string? raw) => raw switch
    {
        "1" or "true" => true,
        "0" or "false" => false,
        _ => null
    };

    private static XElement? WriteSlideLineSpacing(SlideTextBox box) =>
        box.LineSpacingPoints is { } points ? new XElement(A + "lnSpc", new XElement(A + "spcPts", new XAttribute("val", (int)Math.Round(points * 100)))) :
        box.LineSpacingRatio is { } ratio ? new XElement(A + "lnSpc", new XElement(A + "spcPct", new XAttribute("val", (int)Math.Round(ratio * 100_000)))) :
        null;

    private static XElement? WriteSlideFont(string script, string? family) =>
        family is null ? null : new XElement(A + script, new XAttribute("typeface", family));

    private static (double? Points, double? Ratio) ReadSlideParagraphLineSpacing(XElement? spacing) =>
        Child(spacing, "spcPts") is { } absolute ? (Math.Clamp(Number(Attr(absolute, "val")) / 100, 0, 1_584), null) :
        Child(spacing, "spcPct") is { } relative ? (null, Math.Clamp(Ratio(Attr(relative, "val"), 1), 0, 132)) : (null, null);

    private static double Ratio(string? raw, double fallback) => raw is not null && raw.EndsWith('%')
        ? Number(raw[..^1], fallback * 100) / 100 : Number(raw, fallback * 100_000) / 100_000;
}
