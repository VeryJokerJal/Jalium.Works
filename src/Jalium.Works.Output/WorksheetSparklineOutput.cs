using Jalium.Works.Engine;
using SkiaSharp;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private void DrawPrintedSparkline(SKCanvas canvas, WorksheetSparklineProjection? plot, SKRect bounds, bool monochrome = false)
        {
            if (plot is not { NumericCount: > 0 } || bounds.Width < 5 || bounds.Height < 5) return;
            float padding = Math.Min(3, Math.Min(bounds.Width, bounds.Height) / 4);
            float width = bounds.Width - 2 * padding, height = bounds.Height - 2 * padding;
            float left = bounds.Left + padding, top = bounds.Top + padding;
            if (plot.AxisY is { } axis)
            {
                SetPaint(Ink(plot.Group.Colors.Axis), SKPaintStyle.Stroke, .55f);
                canvas.DrawLine(At(0, axis), At(1, axis), _paint);
            }
            SetPaint(Ink(plot.Group.Colors.Series), SKPaintStyle.Stroke, (float)Math.Clamp(plot.Group.LineWeight, .45, padding));
            foreach (var segment in plot.Segments)
                canvas.DrawLine(At(segment.X1, segment.Y1), At(segment.X2, segment.Y2), _paint);
            foreach (var bar in plot.Bars)
                Fill(canvas, SKRect.Create(left + (float)(bar.X * width), top + (float)(bar.Top * height),
                    (float)(bar.Width * width), (float)(bar.Height * height)), Ink(bar.Color));
            foreach (var marker in plot.Markers)
            {
                SetPaint(Ink(marker.Color));
                canvas.DrawCircle(At(marker.X, marker.Y), Math.Min(1.5f, padding), _paint);
            }

            SKPoint At(double x, double y) => new(left + (float)(x * width), top + (float)(y * height));
            SKColor Ink(string value)
            {
                var color = Color(value, SKColors.Black);
                if (!monochrome) return color;
                byte gray = (byte)((299 * color.Red + 587 * color.Green + 114 * color.Blue) / 1000);
                return new(gray, gray, gray, color.Alpha);
            }
        }
    }
}
