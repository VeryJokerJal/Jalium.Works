using Jalium.Works.Engine;
using SkiaSharp;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private void DrawRichSlideText(SKCanvas canvas, SlideObject item, SlideTextBox box, SlideRichText text)
        {
            var layout = SlideRichTextLayout.Layout(item, box, text, Measure);
            if (layout.Bounds is { Width: > 0, Height: > 0 } bounds)
            {
                canvas.Save();
                canvas.ClipRect(SKRect.Create((float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height));
                foreach (var line in layout.Lines)
                    DrawLine(canvas, line.Measure.Content with { EndsParagraph = line.EndsParagraph }, (float)line.Left,
                        (float)line.Top, (float)line.AvailableWidth, line.Alignment);
                canvas.Restore();
            }
            if (layout.Overflow)
            {
                float x = (float)(item.Bounds.X + item.Bounds.Width - 15), y = (float)(item.Bounds.Y + item.Bounds.Height - 5);
                SetPaint(new SKColor(166, 85, 29));
                for (int dot = 0; dot < 3; dot++) canvas.DrawCircle(x + 4 * dot, y, 1.35f, _paint);
            }

            SlideTextMeasurement<TextLine> Measure(IReadOnlyList<SlideTextRun> runs, double scale)
            {
                string latin = box.LatinFont ?? SlideTextBox.DefaultLatinFont;
                string eastAsian = box.EastAsianFont ?? SlideTextBox.DefaultEastAsianFont;
                float points = (float)(item.PointSize * scale);
                var pieces = runs.SelectMany(run =>
                {
                    var style = run.Style;
                    var piece = new TextPiece("", style?.LatinFont ?? latin, (float)((style?.PointSize ?? item.PointSize) * scale),
                        Color(style?.Color ?? item.Color, SKColors.Black), style?.Bold ?? item.Bold,
                        style?.Italic ?? false, style?.Underline ?? false);
                    return run.Equation is { } expression
                        ? [piece with { Equation = new TextEquation(Guid.Empty, expression, run.DisplayEquation) }]
                        : SlideTextPieces(run.Text, piece, style?.EastAsianFont ?? eastAsian);
                });
                var line = Lines(pieces, float.PositiveInfinity, points).First();
                return new(line, line.Width, line.Ascent, line.Height);
            }
        }
    }
}
