using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static XElement? SlideTextDefaultParagraph(XElement? body) => Child(Child(body, "lstStyle"), "defPPr");

    private static bool HasRichSlideText(XElement body)
    {
        if (SlideTextDefaultParagraph(body) is not null || Number(Attr(Child(body, "bodyPr"), "numCol"), 1) > 1 ||
            Child(body, "lstStyle")?.Elements().Any(level =>
                level.Elements().Any(element => element.Name.LocalName.StartsWith("bu", StringComparison.Ordinal))) == true)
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
        SlideTableCell? tableCell = null, bool trackParagraphLayout = false, Func<XElement, SlidePictureBullet?>? readPicture = null)
    {
        bool unsupported = false, defaultItalic = tableCell?.Italic == true;
        var paragraphs = ImmutableArray.CreateBuilder<SlideRichParagraph>();
        var standaloneList = trackParagraphLayout ? null : new SlideListCounter();
        var list = Child(body, "lstStyle");
        var defaults = Child(list, "defPPr");
        int runCount = 0;
        foreach (var paragraph in Items(body, "p"))
        {
            if (paragraphs.Count >= SlideRichText.MaximumParagraphs) throw new InvalidDataException("文本框超出可编辑段落数量。");
            var properties = Child(paragraph, "pPr");
            int level = ParagraphLevel(properties);
            var inherited = Child(list, $"lvl{level + 1}pPr");
            var directRun = Child(properties, "defRPr");
            var levelRun = tableCell is not null || directRun is null ? Child(inherited, "defRPr") : null;
            var defaultRun = tableCell is not null ? Child(defaults, "defRPr") : null;
            var readCharacters = trackParagraphLayout ? readSourcePaint : null;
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
                    var equationRun = CreateRun(equation is null ? "□" : TextEquation.Anchor.ToString(), drawing);
                    runs.Add(equation is null ? equationRun :
                        equationRun with { Equation = equation.Expression, DisplayEquation = equation.Display });
                    continue;
                }
                string? text = run.Name.LocalName == "br" ? "\n" : Child(run, "t")?.Value.ReplaceLineEndings("\n");
                if (text is null) continue;
                var content = CreateRun(text, Child(run, "rPr"));
                if (runs.Count > 0 && runs[^1].Equation is null && runs[^1].Style == content.Style &&
                    runs[^1].LocalFormatting == content.LocalFormatting && (run.Name.LocalName == "br" || runs[^1].Text.EndsWith('\n')))
                    runs[^1] = runs[^1] with { Text = runs[^1].Text + text };
                else
                {
                    if (++runCount > SlideRichText.MaximumRuns) throw new InvalidDataException("文本框超出可编辑字符样式数量。");
                    runs.Add(content);
                }
                unsupported |= run.Name.LocalName == "fld";
            }
            if (runs.Count == 0 && tableCell is not null)
                runs.Add(new("", ReadStyle(Child(paragraph, "endParaRPr"), directRun, levelRun, defaultRun)));
            var local = ReadParagraphFormatting(properties, out bool localLimited, readSourcePaint, readCharacters: trackParagraphLayout,
                readPicture: readPicture);
            var atLevel = ReadParagraphFormatting(inherited, out bool levelLimited, readSourcePaint, readCharacters: false, readPicture: readPicture);
            var baseline = ReadParagraphFormatting(defaults, out bool defaultLimited, readSourcePaint, readCharacters: false, readPicture: readPicture);
            if (tableCell is null && baseline is not null)
                baseline = new(Bullet: baseline.Bullet) { BulletAppearance = baseline.BulletAppearance };
            var baseFormat = atLevel?.Over(baseline) ?? baseline;
            var effective = local?.Over(baseFormat) ?? baseFormat ?? SlideParagraphFormatting.Empty;
            unsupported |= localLimited || levelLimited || defaultLimited;
            SlideCharacterFormatting? end = null;
            if (readCharacters is not null)
            {
                end = ReadCharacterFormatting(Child(paragraph, "endParaRPr"), readCharacters, out bool limitedEnd);
                unsupported |= limitedEnd;
            }
            var item = effective.Apply(new SlideRichParagraph(runs.ToImmutable())
            {
                Placeholder = trackParagraphLayout ? new(level, local) { EndCharacters = end } : null,
                ListLevel = trackParagraphLayout ? 0 : level
            });
            if (standaloneList is not null)
            {
                int? inheritedStart = item.StartAt;
                item = item with { StartAt = local?.Bullet?.StartAt };
                if (standaloneList.Next(item, inheritedStart).NewSequence && item.StartAt is null && inheritedStart is not null)
                    item = item with { StartAt = inheritedStart };
            }
            paragraphs.Add(item);

            SlideTextRun CreateRun(string value, XElement? native)
            {
                if (readCharacters is null) return new(value, ReadStyle(native, directRun, levelRun, defaultRun));
                var source = ReadCharacterFormatting(native, readCharacters, out bool limitedRun);
                unsupported |= limitedRun;
                return new(value) { LocalFormatting = source ?? SlideCharacterFormatting.Empty };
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

    private static XElement WriteRichSlideTextBody(SlideObject item, SlideTextBox box, SlideRichText text, bool nativeEquations,
        PresentationBulletWriter? pictures)
    {
        var baseline = new SlideParagraphFormatting(
            Alignment: Writes(item, SlideInheritedFormatting.Alignment) ? item.Alignment : null,
            LineSpacing: box.LineSpacingPoints is { } points ? new(points, InPoints: true)
                : box.LineSpacingRatio is { } ratio ? new(ratio) : null)
        {
            Characters = SlideCharacterFormatting.FromObject(item)
        };
        return new(P + "txBody", WriteSlideTextBox(item, box),
            new XElement(A + "lstStyle", WriteParagraphStyles(item.Design?.Paragraphs, baseline: baseline, pictures: pictures)),
            text.Paragraphs.Select(paragraph => WriteRichParagraph(paragraph, nativeEquations,
                freezeLayout: item.Design?.PlaceholderIndex is not null, pictures: pictures)));
    }

    private static XElement WriteRichParagraph(SlideRichParagraph paragraph, bool nativeEquations, bool explicitItalic = false,
        bool freezeLayout = false, PresentationBulletWriter? pictures = null)
    {
        var format = paragraph.Placeholder is { } binding ? binding.Local : new SlideParagraphFormatting(
            paragraph.Alignment,
            Value(paragraph.LeftIndent), Value(paragraph.RightIndent), Value(paragraph.FirstLineIndent),
            Value(paragraph.SpaceBefore), Value(paragraph.SpaceAfter), SlideParagraphFormatting.ReadSpacing(paragraph),
            freezeLayout || paragraph.Bullet != SlideBulletKind.None ? paragraph.BulletDeclaration() : null)
        {
            BulletAppearance = paragraph.BulletAppearance
        };
        int? level = paragraph.Placeholder?.Level ?? (paragraph.ListLevel == 0 ? null : paragraph.ListLevel);
        return new(A + "p", WriteParagraphProperties("pPr", format, level, pictures),
            paragraph.Runs.Where(run => run.Text.Length > 0 || paragraph.Placeholder is null)
                .SelectMany(run => WriteRichRun(run, nativeEquations, explicitItalic)),
            WriteCharacterFormatting("endParaRPr", paragraph.Placeholder?.EndCharacters));

        double? Value(double measure) => freezeLayout || measure != 0 ? measure : null;
    }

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
            if (index > 0) yield return new XElement(A + "br", WriteRichRunProperties(run, explicitItalic));
            if (segments[index].Length > 0 || segments.Length == 1)
                yield return new XElement(A + "r", WriteRichRunProperties(run, explicitItalic), Literal(A + "t", segments[index]));
        }
    }

    private static XElement? WriteRichRunProperties(SlideTextRun run, bool explicitItalic = false) =>
        run.LocalFormatting is { } local ? WriteCharacterFormatting("rPr", local) : WriteSlideRunProperties("rPr", run.Style, explicitItalic);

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
