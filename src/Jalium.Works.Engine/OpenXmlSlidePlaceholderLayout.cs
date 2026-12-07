using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static SlideTextBodyFormatting ReadTextBodyFormatting(XElement? attributes, out bool limited)
    {
        var direction = ReadSlideTextDirection(Attr(attributes, "vert"));
        var columnOrder = ReadSlideColumnOrder(Attr(attributes, "rtlCol"));
        limited = (Attr(attributes, "vert") is not null && direction is null) || (Attr(attributes, "rtlCol") is not null && columnOrder is null) ||
            Attr(attributes, "anchor") is not (null or "t" or "ctr" or "b") || Attr(attributes, "rot") is not (null or "0") ||
            Attr(attributes, "anchorCtr") is "1" or "true" ||
            attributes?.Elements().Any(el => el.Name.LocalName is not ("noAutofit" or "normAutofit" or "spAutoFit")) == true;
        var autofit = attributes?.Elements().FirstOrDefault(el => el.Name.LocalName is "noAutofit" or "normAutofit" or "spAutoFit");
        return new(Inset("lIns"), Inset("tIns"), Inset("rIns"), Inset("bIns"),
            Attr(attributes, "anchor") switch { "t" => SlideTextAnchor.Top, "ctr" => SlideTextAnchor.Center, "b" => SlideTextAnchor.Bottom, _ => null },
            Attr(attributes, "wrap") is { } wrap ? wrap != "none" : null,
            autofit?.Name.LocalName switch
            {
                "noAutofit" => new(SlideTextFit.None),
                "normAutofit" => new(SlideTextFit.ShrinkText, Math.Clamp(Ratio(Attr(autofit, "fontScale"), 1), .01, 1),
                    Math.Clamp(Ratio(Attr(autofit, "lnSpcReduction"), 0), 0, 132)),
                "spAutoFit" => new(SlideTextFit.GrowShape),
                _ => null
            },
            Attr(attributes, "numCol") is { } columns ? (int)Math.Clamp(Number(columns, 1), 1, 16) : null,
            Attr(attributes, "spcCol") is { } gap ? Math.Clamp(Number(gap) / EmuPerPoint, 0, 4_032) : null)
        {
            Direction = direction,
            RightToLeftColumns = columnOrder
        };

        double? Inset(string name) => Attr(attributes, name) is { } value
            ? Math.Clamp(Number(value), int.MinValue, int.MaxValue) / EmuPerPoint : null;
    }

    private static XElement WriteTextBodyFormatting(SlideTextBodyFormatting? body) => body is null ? new(A + "bodyPr") :
        new(A + "bodyPr",
            Measure("lIns", body.LeftInset), Measure("tIns", body.TopInset), Measure("rIns", body.RightInset), Measure("bIns", body.BottomInset),
            body.Anchor is { } anchor ? new XAttribute("anchor", anchor switch { SlideTextAnchor.Center => "ctr", SlideTextAnchor.Bottom => "b", _ => "t" }) : null,
            body.Wrap is { } wrap ? new XAttribute("wrap", wrap ? "square" : "none") : null,
            body.Direction is { } direction ? new XAttribute("vert", SlideTextDirectionToken(direction)) : null,
            body.RightToLeftColumns is { } rtl ? new XAttribute("rtlCol", rtl ? "1" : "0") : null,
            body.Columns is { } columns ? new XAttribute("numCol", columns) : null,
            Measure("spcCol", body.ColumnGap),
            body.AutoFit switch
            {
                { Mode: SlideTextFit.None } => new XElement(A + "noAutofit"),
                { Mode: SlideTextFit.ShrinkText } fit => new XElement(A + "normAutofit",
                    new XAttribute("fontScale", (int)Math.Round(fit.FontScale * 100_000)),
                    new XAttribute("lnSpcReduction", (int)Math.Round(fit.LineSpaceReduction * 100_000))),
                { Mode: SlideTextFit.GrowShape } => new XElement(A + "spAutoFit"),
                _ => null
            });

    private static XAttribute? Measure(string name, double? points) => points is { } value ? new(name, Emu(value)) : null;

    private static SlideParagraphFormatting? ReadParagraphFormatting(XElement? properties, out bool limited,
        Func<XElement?, SlidePaint?>? readPaint = null, bool readCharacters = true,
        Func<XElement, SlidePictureBullet?>? readPicture = null)
    {
        var bullet = properties?.Elements().FirstOrDefault(el => el.Name.LocalName is "buNone" or "buChar" or "buAutoNum" or "buBlip");
        var blip = bullet?.Element(A + "blip");
        var picture = blip is null ? null : readPicture?.Invoke(blip);
        string? character = Attr(bullet, "char");
        var (points, ratio) = ReadSlideParagraphLineSpacing(Child(properties, "lnSpc"));
        var marker = bullet?.Name.LocalName switch
        {
            "buChar" => new SlideParagraphBullet(SlideBulletKind.Character,
                character is { Length: > 0 and <= 16 } && !character.Any(char.IsControl) ? character : "•"),
            "buAutoNum" => new SlideParagraphBullet(SlideBulletKind.ArabicPeriod, StartAt: Attr(bullet, "startAt") is { } start
                ? (int)Math.Clamp(Number(start, 1), 1, 32_767) : null),
            "buBlip" when picture is not null => new SlideParagraphBullet(SlideBulletKind.Picture) { PictureBullet = picture },
            "buNone" or "buBlip" => new SlideParagraphBullet(SlideBulletKind.None),
            _ => null
        };
        bool knownScheme = SlideNumbering.TryFromDrawingMl(Attr(bullet, "type"), out var scheme);
        if (marker?.Kind == SlideBulletKind.ArabicPeriod) marker = marker with { Numbering = scheme };
        var appearance = ReadBulletAppearance(properties, readPaint, out bool limitedAppearance);
        var result = new SlideParagraphFormatting(ReadSlideTextAlignment(Attr(properties, "algn")), Indent("marL", 0), Indent("marR", 0),
            Indent("indent", -4_032), SpacingPoints("spcBef"), SpacingPoints("spcAft"),
            points is { } fixedSpacing ? new(fixedSpacing, InPoints: true) : ratio is { } multiplier ? new(multiplier) : null, marker)
        {
            BulletAppearance = appearance
        };
        limited = limitedAppearance ||
            bullet?.Name.LocalName == "buBlip" && (picture is null || blip!.HasElements || blip.Attribute(R + "link") is not null) ||
            marker?.Kind == SlideBulletKind.ArabicPeriod && !knownScheme ||
            Attr(properties, "algn") is "dist" or "thaiDist" or "justLow" || Attr(properties, "rtl") is "1" or "true" ||
            Child(Child(properties, "spcBef"), "spcPct") is not null || Child(Child(properties, "spcAft"), "spcPct") is not null ||
            properties?.Elements().Any(el => el.Name.LocalName is not ("lnSpc" or "spcBef" or "spcAft" or "buClrTx" or "buClr"
                or "buSzTx" or "buSzPct" or "buSzPts" or "buFontTx" or "buFont" or "buNone" or "buChar" or "buAutoNum" or "buBlip" or "defRPr")) == true;
        if (readPaint is not null && readCharacters)
        {
            var characters = ReadCharacterFormatting(Child(properties, "defRPr"), readPaint, out bool limitedCharacters);
            result = result with { Characters = characters };
            limited |= limitedCharacters;
        }
        return result == SlideParagraphFormatting.Empty ? null : result;

        double? Indent(string name, double minimum) =>
            Attr(properties, name) is { } value ? Math.Clamp(Number(value) / EmuPerPoint, minimum, 4_032) : null;
        double? SpacingPoints(string name) =>
            Attr(Child(Child(properties, name), "spcPts"), "val") is { } value ? Math.Clamp(Number(value) / 100, 0, 1_584) : null;
    }

    private static int ParagraphLevel(XElement? properties) => (int)Math.Clamp(Number(Attr(properties, "lvl")), 0, 8);

    private static ImmutableDictionary<int, SlideParagraphFormatting>? ReadParagraphStyles(XElement? styles,
        Func<XElement?, SlidePaint?> readPaint, out bool limited, Func<XElement, SlidePictureBullet?>? readPicture = null)
    {
        limited = false;
        if (styles is null) return null;
        var result = ImmutableDictionary.CreateBuilder<int, SlideParagraphFormatting>();
        for (int level = SlideParagraphFormatting.DefaultLevel; level <= 8; level++)
        {
            var element = Child(styles, ParagraphStyleName(level));
            if (ReadParagraphFormatting(element, out bool unsupported, readPaint, readPicture: readPicture) is { } format)
                result.Add(level, format);
            limited |= unsupported;
        }
        return result.Count == 0 ? null : result.ToImmutable();
    }

    private static string ParagraphStyleName(int level) =>
        level == SlideParagraphFormatting.DefaultLevel ? "defPPr" : $"lvl{level + 1}pPr";

    private static IEnumerable<XElement> WriteParagraphStyles(ImmutableDictionary<int, SlideParagraphFormatting>? styles,
        SlideParagraphFormatting? baseline = null, PresentationBulletWriter? pictures = null)
    {
        for (int level = SlideParagraphFormatting.DefaultLevel; level <= 8; level++)
        {
            var format = styles?.GetValueOrDefault(level);
            if (level == SlideParagraphFormatting.DefaultLevel) format = format?.Over(baseline) ?? baseline;
            if (format is not null) yield return WriteParagraphProperties(ParagraphStyleName(level), format, pictures: pictures);
        }
    }

    private static XElement WriteParagraphProperties(string name, SlideParagraphFormatting? format, int? level = null,
        PresentationBulletWriter? pictures = null)
        => new(A + name, level is { } index ? new XAttribute("lvl", index) : null,
        format?.Alignment is { } alignment ? new XAttribute("algn", SlideAlignment(alignment)) : null,
        Measure("marL", format?.LeftIndent), Measure("marR", format?.RightIndent), Measure("indent", format?.FirstLineIndent),
        format?.LineSpacing switch
        {
            { InPoints: true } points => Spacing("lnSpc", points.Value),
            { } ratio => new XElement(A + "lnSpc", new XElement(A + "spcPct", new XAttribute("val", (int)Math.Round(ratio.Value * 100_000)))),
            _ => null
        },
        format?.SpaceBefore is { } before ? Spacing("spcBef", before) : null,
        format?.SpaceAfter is { } after ? Spacing("spcAft", after) : null,
        WriteBulletAppearance(format?.BulletAppearance),
        format?.Bullet switch
        {
            { Kind: SlideBulletKind.Character } bullet => new XElement(A + "buChar", new XAttribute("char", bullet.Character)),
            { Kind: SlideBulletKind.ArabicPeriod } bullet => new XElement(A + "buAutoNum", new XAttribute("type", SlideNumbering.DrawingMl(bullet.Numbering)),
                bullet.StartAt is { } start ? new XAttribute("startAt", start) : null),
            { Kind: SlideBulletKind.Picture, PictureBullet: { } picture } => (pictures ??
                throw new InvalidOperationException("图片项目符号需要所属的 PPTX 部件。")).Write(picture),
            { Kind: SlideBulletKind.None } => new XElement(A + "buNone"),
            _ => null
        }, WriteCharacterFormatting("defRPr", format?.Characters));

    private static SlideBulletAppearance? ReadBulletAppearance(XElement? properties, Func<XElement?, SlidePaint?>? readPaint,
        out bool limited)
    {
        limited = false;
        SlideBulletColor? color = Child(properties, "buClrTx") is not null ? new() : null;
        if (Child(properties, "buClr") is { } source)
        {
            var paint = readPaint?.Invoke(new XElement(A + "rPr", new XElement(A + "solidFill", source.Elements()))) ??
                (HexColor(Attr(Child(source, "srgbClr"), "val")) is { } direct ? new SlidePaint(direct) : null);
            if (paint is { Value: not null }) color = new(paint);
            else limited = true;
        }
        SlideBulletSize? size = Child(properties, "buSzTx") is not null ? new() :
            Attr(Child(properties, "buSzPct"), "val") is { } percent ? new(Ratio: Math.Clamp(Ratio(percent, 1), .25, 4)) :
            Attr(Child(properties, "buSzPts"), "val") is { } points ? new(Points: Math.Clamp(Number(points, 100) / 100, 1, 4_000)) : null;
        SlideBulletFont? font = Child(properties, "buFontTx") is not null ? new() : null;
        if (Child(properties, "buFont") is { } face)
        {
            if (Attr(face, "typeface") is { Length: > 0 and <= 127 } family && !family.Any(char.IsControl))
                font = new(family);
            else limited = true;
            limited |= face.Attributes().Any(attribute => attribute.Name.LocalName is not ("typeface" or "panose" or "pitchFamily" or "charset") &&
                !attribute.IsNamespaceDeclaration);
        }
        return color is null && size is null && font is null ? null : new(color, size, font);
    }

    private static IEnumerable<XElement> WriteBulletAppearance(SlideBulletAppearance? appearance)
    {
        if (appearance?.Color is { } color)
            yield return color.Paint is { } paint
                ? new XElement(A + "buClr", DesignFill(paint)?.Elements())
                : new XElement(A + "buClrTx");
        if (appearance?.Size is { } size)
            yield return size.Points is { } points ? new XElement(A + "buSzPts", new XAttribute("val", (int)Math.Round(points * 100)))
                : size.Ratio is { } ratio ? new XElement(A + "buSzPct", new XAttribute("val", (int)Math.Round(ratio * 100_000)))
                : new XElement(A + "buSzTx");
        if (appearance?.Font is { } font)
            yield return font.Family is { } name ? new XElement(A + "buFont", new XAttribute("typeface", name))
                : new XElement(A + "buFontTx");
    }
}
