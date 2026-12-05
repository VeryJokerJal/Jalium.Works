using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct WorksheetMeasuredLine(string Text, float Width, float Ascent, float Height,
    ImmutableArray<WorksheetMeasuredFragment> Fragments = default);
internal readonly record struct WorksheetTextRun(string Text, Vector2 Baseline, float Width, CellStyle? Format = null, float? Points = null);
internal readonly record struct WorksheetTextRule(Vector2 Start, Vector2 End, float Width, string? Color = null);
internal readonly record struct WorksheetRichTextInput(WorksheetRichText Value, WorkbookFontTheme? Theme, WorkbookCellPalette? Palette);

internal sealed record WorksheetTextPlan(ImmutableArray<WorksheetTextRun> Runs, float Points, float Rotation,
    Vector2 Origin, float RequiredHeight, float TextLeft, float TextRight, float RequiredWidth);

/// <summary>Arranges measured worksheet text in points before the viewport or paper transform.</summary>
internal static class WorksheetCellTextLayout
{
    internal const float HorizontalPadding = 2.25f;
    private const float VerticalPadding = .75f;
    private const float DefaultPoints = 11;

    internal delegate IEnumerable<WorksheetMeasuredLine> Measure(string text, float width, float points, CellStyle style);
    internal delegate IEnumerable<WorksheetMeasuredLine> MeasureRich(ImmutableArray<WorksheetMeasurableRun> runs, float width,
        float scale, float fallbackPoints);

    internal static bool Wraps(CellStyle style) => style.WrapText ||
        style.HorizontalAlignment is CellHorizontalAlignment.Justify or CellHorizontalAlignment.Distributed ||
        style.VerticalAlignment is CellVerticalAlignment.Justify or CellVerticalAlignment.Distributed;

    internal static bool UsesLayout(CellStyle? style) => style is not null &&
        (style.HorizontalAlignment != CellHorizontalAlignment.General || style.VerticalAlignment != CellVerticalAlignment.Bottom ||
            style.Indent != 0 || style.WrapText || style.ShrinkToFit || style.TextRotation != 0 ||
            style.FontFamily is not null || style.PointSize is not null || style.FontDetails is not null || style.NamedStyle is not null);

    internal static bool NeedsAutoHeight(CellStyle? style) => style is not null &&
        (Wraps(style) || style.TextRotation != 0 || style.PointSize.HasValue || style.FontFamily is not null ||
            style.FontDetails is { Baseline: not WorksheetFontBaseline.Baseline } or { Underline: not WorksheetUnderline.None });

    internal static bool PermitsOverflow(CellStyle? style, FormulaValueKind kind) =>
        kind == FormulaValueKind.Text && (style is null || !Wraps(style) && !style.ShrinkToFit && style.TextRotation == 0 &&
            style.HorizontalAlignment is CellHorizontalAlignment.General or CellHorizontalAlignment.Left or
                CellHorizontalAlignment.Center or CellHorizontalAlignment.Right);

    internal static bool CanOverflowInto(Worksheet sheet, WorkbookCalculation calculation, CellAddress address, HashSet<CellAddress> sparklines)
    {
        if (sheet.Cells.GetValueOrDefault(address) is { } cell && (cell.Input.Length != 0 || cell.ValueKind != CellValueKind.Auto) ||
            sheet.MergeAt(address) is not null || sheet.PivotAt(address) is not null ||
            calculation.IsCalculatedDestination(sheet.Id, address) || sparklines.Contains(address)) return false;
        var appearance = calculation.GetCellAppearance(sheet.Id, address);
        return appearance.Style?.Fill is null && appearance.Icon is null && appearance.DataBar is null;
    }

    internal static WorksheetTextPlan Arrange(WorksheetNumberPresentation presentation, CellStyle? cellStyle,
        FormulaValueKind kind, float width, float height, Measure measure, bool preview = false, bool naturalWidth = false,
        WorksheetRichTextInput? rich = null, MeasureRich? measureRich = null)
    {
        var style = cellStyle ?? new CellStyle();
        var font = style.FontDetails;
        var script = font?.Baseline ?? WorksheetFontBaseline.Baseline;
        float factor = script == WorksheetFontBaseline.Baseline ? 1 : .70f;
        float nominalPoints = (float)(style.PointSize ?? DefaultPoints);
        float originalPoints = Math.Max(1, nominalPoints * factor);
        float points = originalPoints;
        bool stacked = style.TextRotation == CellStyle.StackedTextRotation;
        var horizontal = stacked && style.HorizontalAlignment == CellHorizontalAlignment.General
            ? CellHorizontalAlignment.Center : ResolveHorizontal(style.HorizontalAlignment, kind);
        bool wrap = Wraps(style) || stacked;
        float rotation = stacked ? 0 : -style.TextRotation;
        var (sin, cos) = MathF.SinCos(rotation * MathF.PI / 180);
        float leftPadding = HorizontalPadding, rightPadding = HorizontalPadding;
        if (style.Indent > 0 && horizontal is CellHorizontalAlignment.Left or CellHorizontalAlignment.Right or CellHorizontalAlignment.Distributed)
        {
            float indent = Single("   ", points).Width * style.Indent;
            if (horizontal != CellHorizontalAlignment.Right) leftPadding += indent;
            if (horizontal != CellHorizontalAlignment.Left) rightPadding += indent;
        }
        float available = Math.Max(.01f, width - leftPadding - rightPadding);
        float wrapWidth = rotation == 0 ? available :
            Math.Max(available / 2, (available - Math.Abs(sin) * Single("M", points).Height) / Math.Max(.15f, Math.Abs(cos)));
        string text = presentation.HasFill && !wrap && !naturalWidth
            ? presentation.Fit(available, part => Single(part, points).Width)
            : presentation.Text;
        var richRuns = rich is { } input && measureRich is not null && ProjectText(input.Value, text) is { } projected
            ? WorksheetRichTextFormatting.Resolve(projected, style, wrap, stacked, input.Theme, input.Palette) : [];
        text = text.ReplaceLineEndings(wrap ? "\n" : "").Replace("\t", "    ", StringComparison.Ordinal);
        if (stacked) text = string.Join('\n', TextElements(text.Replace("\n", "", StringComparison.Ordinal)));
        var lines = MeasureBody(wrap && !naturalWidth ? wrapWidth : float.PositiveInfinity, points).Take(512).ToArray();
        if (lines.Length == 0)
            return new([], points, rotation, default, 0, 0, 0, 0);

        float maxWidth = lines.Max(line => line.Width);
        float totalHeight = lines.Sum(line => line.Height);
        float visibleWidth = Math.Abs(cos) * maxWidth + Math.Abs(sin) * totalHeight;
        if (!wrap && style.ShrinkToFit && !naturalWidth && visibleWidth > available)
        {
            points = Math.Max(1, points * available / visibleWidth);
            lines[0] = MeasureBody(float.PositiveInfinity, points).First();
            maxWidth = lines[0].Width;
            totalHeight = lines[0].Height;
            visibleWidth = Math.Abs(cos) * maxWidth + Math.Abs(sin) * totalHeight;
        }
        if (!preview && !wrap && kind == FormulaValueKind.Number && visibleWidth > available &&
            horizontal != CellHorizontalAlignment.Fill)
        {
            float hashWidth = Math.Max(1, Single("#", points).Width);
            text = new string('#', Math.Clamp((int)(available / hashWidth), 1, 512));
            lines[0] = Single(text, points);
            maxWidth = lines[0].Width;
            totalHeight = lines[0].Height;
            visibleWidth = Math.Abs(cos) * maxWidth + Math.Abs(sin) * totalHeight;
        }

        float visibleHeight = Math.Abs(sin) * maxWidth + Math.Abs(cos) * totalHeight;
        float requiredHeight = visibleHeight + 2 * VerticalPadding;
        float requiredWidth = visibleWidth + leftPadding + rightPadding;
        if (naturalWidth && wrap && !stacked) requiredWidth = Math.Min(width, requiredWidth);
        if (preview) return new([], points, rotation, default, requiredHeight, 0, 0, requiredWidth);
        float heightSlack = height - 2 * VerticalPadding - visibleHeight;
        float verticalGap = 0, topOffset = 0;
        if (style.VerticalAlignment == CellVerticalAlignment.Bottom) topOffset = heightSlack;
        else if (style.VerticalAlignment == CellVerticalAlignment.Center) topOffset = heightSlack / 2;
        else if (style.VerticalAlignment == CellVerticalAlignment.Justify && lines.Length > 1)
            verticalGap = Math.Max(0, heightSlack) / (lines.Length - 1);
        else if (style.VerticalAlignment == CellVerticalAlignment.Distributed) topOffset = verticalGap = Math.Max(0, heightSlack) / (lines.Length + 1);
        if (rotation != 0) verticalGap = 0;

        bool keepAlignment = !wrap && rotation == 0;
        float widthSlack = keepAlignment ? available - visibleWidth : Math.Max(0, available - visibleWidth);
        float leftOffset = horizontal == CellHorizontalAlignment.Right ? widthSlack :
            horizontal is CellHorizontalAlignment.Center or CellHorizontalAlignment.CenterAcross ? widthSlack / 2 : 0;
        var origin = new Vector2(leftPadding + leftOffset + Math.Max(0, sin * totalHeight),
            VerticalPadding + topOffset + Math.Max(0, -sin * maxWidth));
        float lineBox = rotation != 0 || stacked ? maxWidth : available;
        if (rotation == 0 && !stacked) origin.X = leftPadding;
        var runs = ImmutableArray.CreateBuilder<WorksheetTextRun>();
        float top = 0;
        foreach (var line in lines)
        {
            float lineTop = origin.Y + top;
            if (rotation == 0 && lineTop > height) break;
            float baseline = top + line.Ascent;
            if (line.Text.Length > 0 && (rotation != 0 || lineTop + line.Height >= 0))
            {
                float slack = keepAlignment ? lineBox - line.Width : Math.Max(0, lineBox - line.Width);
                if (horizontal == CellHorizontalAlignment.Fill && rotation == 0 && line.Width > .01f)
                {
                    int count = Math.Clamp((int)(lineBox / line.Width), 1, 512);
                    for (int index = 0; index < count; index++) Add(line, index * line.Width, baseline);
                }
                else if (rotation == 0 && horizontal is CellHorizontalAlignment.Distributed or CellHorizontalAlignment.Justify &&
                    (horizontal == CellHorizontalAlignment.Distributed || top + line.Height + .01f < totalHeight))
                    Distribute(line, lineBox, baseline, horizontal == CellHorizontalAlignment.Distributed);
                else
                {
                    float offset = horizontal switch
                    {
                        CellHorizontalAlignment.Center or CellHorizontalAlignment.CenterAcross => slack / 2,
                        CellHorizontalAlignment.Right => slack,
                        _ => 0
                    };
                    Add(line, offset, baseline);
                }
            }
            top += line.Height + verticalGap;
        }
        return new(runs.ToImmutable(), points, rotation, origin, requiredHeight,
            leftOffset, leftOffset + requiredWidth, requiredWidth);

        WorksheetMeasuredLine Single(string span, float size) =>
            Measured(span, float.PositiveInfinity, size).FirstOrDefault();

        IEnumerable<WorksheetMeasuredLine> Measured(string span, float field, float size)
        {
            float nominal = size / factor;
            float shift = script switch
            {
                WorksheetFontBaseline.Superscript => -.26f * nominal,
                WorksheetFontBaseline.Subscript => .15f * nominal,
                _ => 0
            };
            var underline = font?.Underline ?? WorksheetUnderline.None;
            foreach (var line in measure(span, field, size, style))
            {
                if (factor == 1 && underline == WorksheetUnderline.None)
                {
                    yield return line;
                    continue;
                }
                float ascent = Math.Max(line.Ascent, line.Ascent / factor + shift);
                float height = Math.Max(line.Height / factor, ascent + line.Height - line.Ascent);
                if (underline != WorksheetUnderline.None)
                {
                    var (offset, gap) = UnderlineOffsets(underline, size);
                    height = Math.Max(height, ascent + offset + gap + RuleThickness(size) / 2);
                }
                yield return line with { Ascent = ascent, Height = height };
            }
        }

        IEnumerable<WorksheetMeasuredLine> MeasureBody(float availableWidth, float size) => richRuns.IsEmpty
            ? Measured(text, availableWidth, size) : measureRich!(richRuns, availableWidth, size / originalPoints, nominalPoints);

        void Add(WorksheetMeasuredLine line, float left, float baseline, float wordGap = 0)
        {
            if (line.Fragments.IsDefaultOrEmpty)
            {
                runs.Add(new(line.Text, new(left, baseline), line.Width));
                return;
            }
            float adjustment = 0;
            foreach (var part in line.Fragments)
            {
                if (part.Text.Length != 0)
                    runs.Add(new(part.Text, new(left + part.Offset + adjustment, baseline + part.BaselineShift),
                        part.Width, part.Style, part.Points));
                if (part.JustifyAfter) adjustment += wordGap;
            }
        }

        void Distribute(WorksheetMeasuredLine line, float field, float baseline, bool edges)
        {
            if (!line.Fragments.IsDefaultOrEmpty)
            {
                int spaces = line.Fragments.Take(line.Fragments.Length - 1).Count(part => part.JustifyAfter);
                float extra = Math.Max(0, field - line.Width);
                Add(line, edges && spaces == 0 ? extra / 2 : 0, baseline, spaces == 0 ? 0 : extra / spaces);
                return;
            }
            string[] groups = line.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (groups.Length <= 1 && line.Text.EnumerateRunes().Any(rune => rune.Value is >= 0x2e80 and <= 0xd7ff))
                groups = TextElements(line.Text).ToArray();
            if (groups.Length == 0) return;
            var words = groups.Select(value => Single(value, points)).ToArray();
            float free = Math.Max(0, field - words.Sum(word => word.Width));
            float gap = free / Math.Max(1, words.Length - 1);
            float position = edges && words.Length == 1 ? free / 2 : 0;
            foreach (var word in words)
            {
                Add(word, position, baseline);
                position += word.Width + gap;
            }
        }
    }

    private static WorksheetRichText? ProjectText(WorksheetRichText rich, string display)
    {
        string text = rich.PlainText;
        if (text == display) return rich;
        int start = text.Length == 0 ? -1 : display.IndexOf(text, StringComparison.Ordinal);
        if (start < 0) return null;
        return WorksheetRichText.Join(rich.Runs.Prepend(new(display[..start])).Append(new(display[(start + text.Length)..])));
    }

    internal static float DecorationDescent(WorksheetUnderline? underline, float points)
    {
        if (underline is null or WorksheetUnderline.None) return 0;
        var (offset, gap) = UnderlineOffsets(underline.Value, points);
        return offset + gap + RuleThickness(points) / 2;
    }

    internal static IEnumerable<WorksheetTextRule> DecorationRules(WorksheetTextPlan plan, CellStyle? style, float width)
    {
        if (!plan.Runs.IsEmpty && plan.Runs[0].Format is not null)
        {
            foreach (var run in plan.Runs)
            {
                if (run.Format?.FontDetails is not { } fragment || run.Points is not { } size) continue;
                float left = run.Baseline.X, right = left + run.Width, y = run.Baseline.Y, thickness = RuleThickness(size);
                if (fragment.StrikeThrough) yield return new(new(left, y - size * .28f), new(right, y - size * .28f), thickness, run.Format.Color);
                if (fragment.Underline == WorksheetUnderline.None) continue;
                var (offset, spacing) = UnderlineOffsets(fragment.Underline, size);
                yield return new(new(left, y + offset), new(right, y + offset), thickness, run.Format.Color);
                if (spacing > 0) yield return new(new(left, y + offset + spacing), new(right, y + offset + spacing), thickness, run.Format.Color);
            }
            yield break;
        }
        if (style?.FontDetails is not { } font || plan.Runs.IsEmpty ||
            (!font.StrikeThrough && font.Underline == WorksheetUnderline.None)) yield break;
        float weight = RuleThickness(plan.Points);
        bool accounting = font.Underline is WorksheetUnderline.SingleAccounting or WorksheetUnderline.DoubleAccounting;
        var (underline, gap) = UnderlineOffsets(font.Underline, plan.Points);
        foreach (var run in plan.Runs)
        {
            float x = run.Baseline.X, right = x + run.Width, baseline = run.Baseline.Y;
            if (font.StrikeThrough) yield return Rule(x, right, baseline - plan.Points * .28f);
            if (font.Underline == WorksheetUnderline.None || accounting && plan.Rotation == 0) continue;
            yield return Rule(x, right, baseline + underline);
            if (gap > 0) yield return Rule(x, right, baseline + underline + gap);
        }
        if (accounting && plan.Rotation == 0)
        {
            float x = HorizontalPadding - plan.Origin.X;
            float right = Math.Max(x, width - HorizontalPadding - plan.Origin.X);
            float baseline = plan.Runs[^1].Baseline.Y;
            yield return Rule(x, right, baseline + underline);
            if (gap > 0) yield return Rule(x, right, baseline + underline + gap);
        }

        WorksheetTextRule Rule(float from, float to, float y) => new(new(from, y), new(to, y), weight);
    }

    private static float RuleThickness(float points) => Math.Clamp(points * .053f, .42f, 2.7f);

    private static (float Offset, float Gap) UnderlineOffsets(WorksheetUnderline line, float points)
    {
        float offset = (line is WorksheetUnderline.SingleAccounting or WorksheetUnderline.DoubleAccounting ? .24f : .105f) * points;
        float gap = line is WorksheetUnderline.Double or WorksheetUnderline.DoubleAccounting ? Math.Max(.75f, points * .13f) : 0;
        return (offset, gap);
    }

    private static CellHorizontalAlignment ResolveHorizontal(CellHorizontalAlignment alignment, FormulaValueKind kind) =>
        alignment == CellHorizontalAlignment.General ? kind switch
        {
            FormulaValueKind.Number => CellHorizontalAlignment.Right,
            FormulaValueKind.Boolean or FormulaValueKind.Error => CellHorizontalAlignment.Center,
            _ => CellHorizontalAlignment.Left
        } : alignment;

    private static IEnumerable<string> TextElements(string text)
    {
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext()) yield return elements.GetTextElement();
    }
}
