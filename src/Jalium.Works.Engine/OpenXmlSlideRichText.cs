using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static XElement? SlideTextDefaultParagraph(XElement? body) => Child(Child(body, "lstStyle"), "defPPr");

    private static bool HasRichSlideText(XElement body)
    {
        if (SlideTextDefaultParagraph(body) is not null || Number(Attr(Child(body, "bodyPr"), "numCol"), 1) > 1)
            return true;
        var paragraphs = Items(body, "p").ToArray();
        var firstProperties = Child(paragraphs.FirstOrDefault(), "pPr");
        var firstStyle = Child(Child(paragraphs.FirstOrDefault(), "r"), "rPr");
        foreach (var paragraph in paragraphs)
        {
            var properties = Child(paragraph, "pPr");
            var runs = paragraph.Elements().Where(item => item.Name.LocalName is "r" or "br" or "fld" || IsSlideMath(item)).Take(2).ToArray();
            var style = Child(runs.FirstOrDefault(), "rPr");
            if (runs.Length > 1 || runs.Any(item => item.Name.LocalName != "r") ||
                Attr(style, "i") is "1" or "true" || Attr(style, "u") is not (null or "none") ||
                Attr(style, "baseline") is not (null or "0") || Attr(style, "strike") is not (null or "noStrike") ||
                !XNode.DeepEquals(firstStyle, style) || !XNode.DeepEquals(firstProperties, properties) ||
                properties?.Attributes().Any(attribute => attribute.Name.LocalName != "algn" && attribute.Value is not ("0" or "false")) == true ||
                properties?.Elements().Any(element => element.Name.LocalName != "lnSpc") == true)
                return true;
        }
        return false;
    }

    private static SlideRichText ReadSlideRichText(XElement body, Func<XElement?, string?> readColor,
        string part, ImmutableArray<CompatibilityNotice>.Builder notices, ref int equations, out bool limited,
        Func<XElement?, SlidePaint?>? readSourcePaint = null, Func<string?, string?>? resolveFont = null,
        SlideTableCell? tableCell = null)
    {
        bool unsupported = false, defaultItalic = tableCell?.Italic == true;
        var paragraphs = ImmutableArray.CreateBuilder<SlideRichParagraph>();
        int runCount = 0;
        foreach (var paragraph in Items(body, "p"))
        {
            if (paragraphs.Count >= SlideRichText.MaximumParagraphs) throw new InvalidDataException("文本框超出可编辑段落数量。");
            var properties = Child(paragraph, "pPr");
            int level = (int)Math.Clamp(Number(Attr(properties, "lvl")), 0, 8);
            var list = Child(body, "lstStyle");
            var inherited = Child(list, $"lvl{level + 1}pPr");
            var defaults = tableCell is not null ? Child(list, "defPPr") : null;
            var directRun = Child(properties, "defRPr");
            var levelRun = tableCell is not null || directRun is null ? Child(inherited, "defRPr") : null;
            var defaultRun = Child(defaults, "defRPr");
            var runs = ImmutableArray.CreateBuilder<SlideTextRun>();
            foreach (var run in paragraph.Elements())
            {
                if (IsSlideMath(run))
                {
                    if (++runCount > SlideRichText.MaximumRuns) throw new InvalidDataException("文本框超出可编辑字符样式数量。");
                    if (tableCell is not null)
                    {
                        runs.Add(new("□"));
                        unsupported = true;
                        continue;
                    }
                    if (++equations > TextEquations.Maximum)
                    {
                        if (equations == TextEquations.Maximum + 1)
                            notices.Add(Loss("PPT-MATH-BUDGET", part, "部分公式超出文档的可编辑公式数量。"));
                        runs.Add(new("□"));
                        continue;
                    }
                    var (equation, drawing) = ReadSlideEquation(run, part, notices);
                    var equationStyle = ReadStyle(drawing, directRun, levelRun, defaultRun);
                    runs.Add(equation is null ? new("□", equationStyle) :
                        SlideTextRun.FromEquation(equation.Expression, equationStyle, equation.Display));
                    continue;
                }
                string? text = run.Name.LocalName == "br" ? "\n" : Child(run, "t")?.Value.ReplaceLineEndings("\n");
                if (text is null) continue;
                var native = Child(run, "rPr");
                var style = ReadStyle(native, directRun, levelRun, defaultRun);
                if (runs.Count > 0 && runs[^1].Equation is null && runs[^1].Style == style && (run.Name.LocalName == "br" || runs[^1].Text.EndsWith('\n')))
                    runs[^1] = runs[^1] with { Text = runs[^1].Text + text };
                else
                {
                    if (++runCount > SlideRichText.MaximumRuns) throw new InvalidDataException("文本框超出可编辑字符样式数量。");
                    runs.Add(new(text, style));
                }
                unsupported |= run.Name.LocalName == "fld";
            }
            XElement? marker = Marker(properties) ?? Marker(inherited) ?? Marker(defaults);
            if (runs.Count == 0 && tableCell is not null)
                runs.Add(new("", ReadStyle(Child(paragraph, "endParaRPr"), directRun, levelRun, defaultRun)));
            var bullet = marker?.Name.LocalName switch
            {
                "buChar" => SlideBulletKind.Character,
                "buAutoNum" => SlideBulletKind.ArabicPeriod,
                _ => SlideBulletKind.None
            };
            var (points, ratio) = ReadSlideParagraphLineSpacing(ParagraphProperty("lnSpc"));
            string? character = Attr(marker, "char");
            string? alignment = Setting("algn");
            unsupported |= marker?.Name.LocalName == "buBlip" || bullet == SlideBulletKind.ArabicPeriod && Attr(marker, "type") != "arabicPeriod" ||
                alignment is "dist" or "thaiDist" or "justLow" || Setting("rtl") is "1" or "true" ||
                properties?.Elements().Any(item => item.Name.LocalName is "tabLst" or "buSzPct" or "buSzPts" or "buClr" or "buFont") == true;
            paragraphs.Add(new(runs.ToImmutable(), ReadSlideTextAlignment(alignment), Measure("marL", 0), Measure("marR", 0), Measure("indent", -4_032),
                Space("spcBef"), Space("spcAft"), points, ratio, bullet,
                character is { Length: > 0 and <= 16 } && !character.Any(char.IsControl) ? character : "•",
                Attr(marker, "startAt") is { } start && bullet == SlideBulletKind.ArabicPeriod ? (int)Math.Clamp(Number(start, 1), 1, 32_767) : null));

            string? Setting(string name) => Attr(properties, name) ?? Attr(inherited, name) ?? Attr(defaults, name);
            XElement? ParagraphProperty(string name) => Child(properties, name) ?? Child(inherited, name) ?? Child(defaults, name);
            static XElement? Marker(XElement? style) => style?.Elements()
                .FirstOrDefault(item => item.Name.LocalName is "buNone" or "buChar" or "buAutoNum" or "buBlip");
            double Measure(string name, double minimum) => Math.Clamp(Number(Setting(name)) / EmuPerPoint, minimum, 4_032);
            double Space(string name)
            {
                var spacing = ParagraphProperty(name);
                unsupported |= Child(spacing, "spcPct") is not null;
                return Math.Clamp(Number(Attr(Child(spacing, "spcPts"), "val")) / 100, 0, 1_584);
            }
        }
        limited = unsupported;
        return new(paragraphs.Count == 0 ? [SlideRichParagraph.FromPlainText("")] : paragraphs.ToImmutable());

        SlideRunStyle? ReadStyle(XElement? native, XElement? direct, XElement? level, XElement? defaults)
        {
            string? Setting(string name) => Attr(native, name) ?? Attr(direct, name) ?? Attr(level, name) ?? Attr(defaults, name);
            string? Family(string name) => Attr(Child(native, name), "typeface") ?? Attr(Child(direct, name), "typeface") ??
                Attr(Child(level, name), "typeface") ?? Attr(Child(defaults, name), "typeface");
            static string? Direct(string? value)
                => value is { Length: > 0 and <= 127 } && !value.StartsWith('+') && !value.Any(char.IsControl) ? value : null;
            unsupported |= Setting("u") is not (null or "none" or "sng") || Setting("baseline") is not (null or "0") ||
                Setting("strike") is not (null or "noStrike") || native?.Elements().Any(item => item.Name.LocalName is not
                ("solidFill" or "latin" or "ea" or "cs" or "sym")) == true;
            string? latin = Family("latin"), eastAsian = Family("ea");
            var value = new SlideRunStyle(Setting("sz") is { } points ? Math.Clamp(Number(points, 2400) / 100, 1, 400) : null,
                readColor(native) ?? readColor(direct) ?? readColor(level) ?? readColor(defaults), Setting("b") is { } bold ? bold is "1" or "true" : null,
                Setting("i") is { } italic ? italic is "1" or "true" : defaultItalic, Setting("u") is not (null or "none"),
                Direct(resolveFont?.Invoke(latin) ?? latin), Direct(resolveFont?.Invoke(eastAsian) ?? eastAsian));
            if (readSourcePaint is not null)
            {
                var color = readSourcePaint(native) ?? readSourcePaint(direct) ?? readSourcePaint(level) ?? readSourcePaint(defaults);
                var source = new SlideRunTheme(color is { FromTheme: true } || color is not null && !color.Adjustments.IsDefaultOrEmpty ? color : null,
                    latin is "+mj-lt" or "+mn-lt" ? latin : null, eastAsian is "+mj-ea" or "+mn-ea" ? eastAsian : null);
                if (source != new SlideRunTheme()) value = value with { Theme = source };
            }
            return value == SlideRunStyle.Default && !defaultItalic ? null : value;
        }
    }

    private static XElement WriteRichSlideTextBody(SlideObject item, SlideTextBox box, SlideRichText text, bool nativeEquations) => new(P + "txBody",
        WriteSlideTextBox(box), new XElement(A + "lstStyle", new XElement(A + "defPPr",
            Writes(item, SlideInheritedFormatting.Alignment) ? new XAttribute("algn", SlideAlignment(item.Alignment)) : null, WriteSlideLineSpacing(box),
            WriteObjectRunProperties("defRPr", item, box))),
        text.Paragraphs.Select(paragraph => WriteRichParagraph(paragraph, nativeEquations)));

    private static XElement WriteRichParagraph(SlideRichParagraph paragraph, bool nativeEquations, bool explicitItalic = false) => new(A + "p",
        new XElement(A + "pPr", paragraph.Alignment is { } alignment ? new XAttribute("algn", SlideAlignment(alignment)) : null,
            paragraph.LeftIndent != 0 ? new XAttribute("marL", Emu(paragraph.LeftIndent)) : null,
            paragraph.RightIndent != 0 ? new XAttribute("marR", Emu(paragraph.RightIndent)) : null,
            paragraph.FirstLineIndent != 0 ? new XAttribute("indent", Emu(paragraph.FirstLineIndent)) : null,
            paragraph.LineSpacingPoints is { } points ? Spacing("lnSpc", points) : paragraph.LineSpacingRatio is { } ratio ?
                new XElement(A + "lnSpc", new XElement(A + "spcPct", new XAttribute("val", (int)Math.Round(ratio * 100_000)))) : null,
            paragraph.SpaceBefore != 0 ? Spacing("spcBef", paragraph.SpaceBefore) : null,
            paragraph.SpaceAfter != 0 ? Spacing("spcAft", paragraph.SpaceAfter) : null,
            paragraph.Bullet switch
            {
                SlideBulletKind.Character => new XElement(A + "buChar", new XAttribute("char", paragraph.BulletCharacter)),
                SlideBulletKind.ArabicPeriod => new XElement(A + "buAutoNum", new XAttribute("type", "arabicPeriod"),
                    paragraph.StartAt is { } start ? new XAttribute("startAt", start) : null),
                _ => null
            }),
        paragraph.Runs.SelectMany(run => WriteRichRun(run, nativeEquations, explicitItalic)));

    private static IEnumerable<XElement> WriteRichRun(SlideTextRun run, bool nativeEquations, bool explicitItalic)
    {
        if (nativeEquations && run.Equation is not null)
        {
            yield return WriteSlideEquation(run);
            yield break;
        }
        string text = run.Equation is { } equation ? LinearMath.Format(equation) : run.Text;
        string[] segments = text.Split('\n');
        for (int index = 0; index < segments.Length; index++)
        {
            if (index > 0) yield return new XElement(A + "br", WriteSlideRunProperties("rPr", run.Style, explicitItalic));
            if (segments[index].Length > 0 || segments.Length == 1)
                yield return new XElement(A + "r", WriteSlideRunProperties("rPr", run.Style, explicitItalic), Literal(A + "t", segments[index]));
        }
    }

    private static XElement? WriteSlideRunProperties(string name, SlideRunStyle? style, bool explicitItalic = false) => style is null ? null : new(A + name,
        style.PointSize is { } size ? new XAttribute("sz", (int)Math.Round(size * 100)) : null,
        style.Bold is { } bold ? new XAttribute("b", bold ? 1 : 0) : null,
        explicitItalic || style.Italic ? new XAttribute("i", style.Italic ? 1 : 0) : null, style.Underline ? new XAttribute("u", "sng") : null,
        style.Theme?.Color is { } source ? DesignFill(source) : style.Color is { } color ? SolidFill(color) : null,
        WriteSlideFont("latin", style.Theme?.LatinFont ?? style.LatinFont), WriteSlideFont("ea", style.Theme?.EastAsianFont ?? style.EastAsianFont));

    private static XElement Spacing(string name, double points) => new(A + name,
        new XElement(A + "spcPts", new XAttribute("val", (int)Math.Round(points * 100))));

    private static ParagraphAlignment? ReadSlideTextAlignment(string? raw) => raw switch
    {
        "l" => ParagraphAlignment.Left, "ctr" => ParagraphAlignment.Center, "r" => ParagraphAlignment.Right,
        "just" or "justLow" or "dist" or "thaiDist" => ParagraphAlignment.Justify, _ => null
    };

    private static string SlideAlignment(ParagraphAlignment alignment) => alignment switch
    { ParagraphAlignment.Center => "ctr", ParagraphAlignment.Right => "r", ParagraphAlignment.Justify => "just", _ => "l" };
}
