using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.PowerPoint;

public sealed partial class SlideArtwork
{
    private readonly Dictionary<(MathExpression Expression, double Size, bool Display), DocumentOutput.SlideEquationMetrics> _equationMetrics = [];
    private readonly Dictionary<(MathExpression Expression, double Size, bool Display, uint Ink), BitmapImage> _equationImages = [];

    public SlideArtwork()
    {
        Unloaded += (_, _) =>
        {
            foreach (var image in _equationImages.Values) image.Dispose();
            _equationImages.Clear();
            _equationMetrics.Clear();
        };
    }

    private void DrawRichText(DrawingContext context, SlideObject item, SlideTextBox box, SlideRichText text, Rect visual, double zoom,
        bool defaultItalic = false, bool showOverflow = true,
        ImmutableDictionary<SlideAnimationPart, SlideAnimationPartFrame>? parts = null)
    {
        if (box.Fit == SlideTextFit.GrowShape) box = box with { Fit = SlideTextFit.None };
        var fonts = new Dictionary<(string Family, bool Bold, bool Italic), Typeface>();
        var layout = SlideRichTextLayout.Layout(item, box, text, Measure);
        var bounds = layout.Bounds;
        if (bounds is { Width: > 0, Height: > 0 })
        {
            var flow = layout.FlowTransform;
            double originX = TranslateX(0), originY = TranslateY(0);
            Transform? rotation = flow.IsIdentity ? null : new MatrixTransform(new Matrix(flow.M11, flow.M12, flow.M21, flow.M22,
                TranslateX(flow.M31) - (originX * flow.M11 + originY * flow.M21),
                TranslateY(flow.M32) - (originX * flow.M12 + originY * flow.M22)));
            bool movingParts = HasMotion(parts);
            var clip = new RectangleGeometry(new Rect(TranslateX(bounds.X), TranslateY(bounds.Y), bounds.Width * zoom, bounds.Height * zoom));
            if (!movingParts) context.PushClip(clip);
            foreach (var line in layout.Lines)
            {
                var appearance = PartAppearance(parts, SlideAnimationPartKind.Paragraph, line.ParagraphIndex);
                if (appearance.Opacity <= 0) continue;
                using var layer = BeginPart(context, appearance, visual, zoom, zoom);
                if (movingParts) context.PushClip(clip);
                bool rotate = rotation is not null && !line.PhysicalCoordinates;
                if (rotate) context.PushTransform(rotation!);
                var measured = line.Measure;
                if (line.PictureAssetId is { } picture)
                {
                    if (Images?.Get(picture) is { } bitmap)
                        context.DrawImage(bitmap, new Rect(TranslateX(line.Left), TranslateY(line.Top),
                            measured.Width * zoom, measured.Height * zoom));
                    if (rotate) context.Pop();
                    if (movingParts) context.Pop();
                    continue;
                }
                double extra = Math.Max(0, (line.AvailableWidth - measured.Width) * zoom);
                double x = TranslateX(line.Left) + (line.Alignment == ParagraphAlignment.Center ? extra / 2 : line.Alignment == ParagraphAlignment.Right ? extra : 0);
                double baseline = TranslateY(line.Top + measured.Ascent);
                var pieces = measured.Content;
                int spaces = line.Alignment == ParagraphAlignment.Justify && !line.EndsParagraph
                    ? pieces.OfType<FormattedSlideSpan>().Sum(piece => piece.Spaces) : 0;
                foreach (var span in pieces)
                {
                    if (span is SlideEquationSpan equation)
                    {
                        var metrics = equation.Metrics;
                        context.DrawImage(EquationImage(equation), new Rect(x - 2 * zoom, baseline - (metrics.Above + 2) * zoom,
                            (metrics.Width + 4) * zoom, (metrics.Above + metrics.Below + 4) * zoom));
                        x += metrics.Width * zoom;
                        continue;
                    }
                    var run = (FormattedSlideSpan)span;
                    if (spaces == 0 || run.Spaces == 0) Draw(run.Text, run, 0);
                    else
                    {
                        int offset = 0;
                        for (int index = 0; index < run.Text.Length; index++)
                        {
                            if (run.Text[index] != ' ') continue;
                            Draw(run.Text[offset..(index + 1)], run, extra / spaces);
                            offset = index + 1;
                        }
                        if (offset < run.Text.Length) Draw(run.Text[offset..], run, 0);
                    }
                }
                if (rotate) context.Pop();
                if (movingParts) context.Pop();

                void Draw(string value, FormattedSlideSpan span, double spacing)
                {
                    FormattedText words = value == span.Text ? span.Layout : FormatTextRun(value, span.Face, span.Size, span.Foreground);
                    context.DrawText(words, new Point(x, baseline - words.Baseline));
                    double width = words.WidthIncludingTrailingWhitespace;
                    if (span.Underline)
                        context.DrawLine(new Pen(span.Foreground, Math.Max(.7, span.Size * .045)),
                            new Point(x, baseline + span.Size * .09), new Point(x + width, baseline + span.Size * .09));
                    x += width + spacing;
                }
            }
            if (!movingParts) context.Pop();
        }
        if (showOverflow && layout.Overflow)
        {
            var ink = ColorOf("#A6551D", DefaultInk)!;
            for (int dot = 0; dot < 3; dot++) context.DrawEllipse(ink, null,
                new Point(visual.Right - 15 + 4 * dot, visual.Bottom - 5), 1.35, 1.35);
        }

        double TranslateX(double x) => visual.X + (x - item.Bounds.X) * zoom;
        double TranslateY(double y) => visual.Y + (y - item.Bounds.Y) * zoom;

        SlideTextMeasurement<List<SlideRichSpan>> Measure(IReadOnlyList<SlideTextRun> runs, double scale)
        {
            var spans = new List<SlideRichSpan>();
            double width = 0, ascent = 0, descent = 0;
            if (runs.Count == 0 || runs.Count == 1 && runs[0].Text.Length == 0)
            {
                var style = runs.FirstOrDefault()?.Style;
                var sample = FormatTextRun("Ag", Face(style?.LatinFont ?? box.LatinFont ?? SlideTextBox.DefaultLatinFont,
                    style?.Bold ?? item.Bold, style?.Italic ?? defaultItalic), (style?.PointSize ?? item.PointSize) * scale * zoom, DefaultInk);
                return new(spans, 0, sample.Baseline / zoom, sample.Height / zoom);
            }
            foreach (var run in runs)
            {
                var style = run.Style;
                if (run.Equation is { } expression)
                {
                    var ink = (ColorOf(style?.Color ?? item.Color, DefaultInk) as SolidColorBrush)?.Color ?? Color.FromRgb(23, 42, 36);
                    uint argb = (uint)ink.A << 24 | (uint)ink.R << 16 | (uint)ink.G << 8 | ink.B;
                    double points = Math.Max(.01, (style?.PointSize ?? item.PointSize) * scale);
                    var key = (expression, points, run.DisplayEquation);
                    if (!_equationMetrics.TryGetValue(key, out var metrics))
                    {
                        if (_equationMetrics.Count >= 96) _equationMetrics.Clear();
                        _equationMetrics[key] = metrics = DocumentOutput.MeasureSlideEquation(expression, points, run.DisplayEquation);
                    }
                    spans.Add(new SlideEquationSpan(expression, points, run.DisplayEquation, argb, metrics));
                    width += metrics.Width * zoom;
                    ascent = Math.Max(ascent, metrics.Above * zoom);
                    descent = Math.Max(descent, metrics.Below * zoom);
                    continue;
                }
                string latin = style?.LatinFont ?? box.LatinFont ?? SlideTextBox.DefaultLatinFont;
                string east = style?.EastAsianFont ?? box.EastAsianFont ?? SlideTextBox.DefaultEastAsianFont;
                string value = run.Text.Replace("\t", "    ", StringComparison.Ordinal);
                string? family = null;
                int start = 0;
                var graphemes = StringInfo.GetTextElementEnumerator(value);
                while (graphemes.MoveNext())
                {
                    string selected = Rune.TryGetRuneAt(value, graphemes.ElementIndex, out var rune) && SlideTextBox.UsesEastAsianFont(rune.Value) ? east : latin;
                    if (family == selected) continue;
                    if (family is not null) Append(value[start..graphemes.ElementIndex], family);
                    family = selected;
                    start = graphemes.ElementIndex;
                }
                if (start < value.Length) Append(value[start..], family!);

                void Append(string segment, string family)
                {
                    var brush = ColorOf(style?.Color ?? item.Color, DefaultInk)!;
                    var face = Face(family, style?.Bold ?? item.Bold, style?.Italic ?? defaultItalic);
                    double size = Math.Max(.01, (style?.PointSize ?? item.PointSize) * scale * zoom);
                    var formatted = FormatTextRun(segment, face, size, brush);
                    spans.Add(new FormattedSlideSpan(segment, formatted, brush, face, size, style?.Underline == true, segment.Count(ch => ch == ' ')));
                    width += formatted.WidthIncludingTrailingWhitespace;
                    ascent = Math.Max(ascent, formatted.Baseline);
                    descent = Math.Max(descent, formatted.Height - formatted.Baseline);
                }
            }
            return new(spans, width / zoom, ascent / zoom, (ascent + descent) / zoom);
        }

        Typeface Face(string family, bool bold, bool italic)
        {
            if (fonts.TryGetValue((family, bold, italic), out var face)) return face;
            return fonts[(family, bold, italic)] = new(new FontFamily(family), italic ? FontStyles.Italic : FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
        }
    }

    private BitmapImage EquationImage(SlideEquationSpan equation)
    {
        var key = (equation.Expression, equation.Points, equation.Display, equation.Ink);
        if (_equationImages.TryGetValue(key, out var existing)) return existing;
        if (_equationImages.Count >= 12)
        {
            var oldest = _equationImages.First();
            _equationImages.Remove(oldest.Key);
            oldest.Value.Dispose();
        }
        return _equationImages[key] = SlideEquationPane.DecodePreview(
            DocumentOutput.RenderSlideEquation(equation.Expression, equation.Points, equation.Display, equation.Ink));
    }

    private static FormattedText FormatTextRun(string value, Typeface face, double points, Brush brush)
    {
        var text = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            face, Math.Max(.01, points), brush, 1) { MaxLineCount = 1 };
        // Wrapping, alignment and the next run's origin all depend on the drawn font's advances.
        Jalium.UI.Interop.TextMeasurement.MeasureText(text);
        return text;
    }

    private abstract record SlideRichSpan;
    private sealed record FormattedSlideSpan(string Text, FormattedText Layout, Brush Foreground, Typeface Face,
        double Size, bool Underline, int Spaces) : SlideRichSpan;
    private sealed record SlideEquationSpan(MathExpression Expression, double Points, bool Display, uint Ink,
        DocumentOutput.SlideEquationMetrics Metrics) : SlideRichSpan;
}
