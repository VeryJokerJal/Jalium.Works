using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private static void DrawPrintedSparkline(WorksheetPageDrawing drawing, WorksheetSparklineProjection? plot, FixedPageRect bounds, bool monochrome = false)
        {
            if (plot is not { NumericCount: > 0 } || bounds.Width < 5 || bounds.Height < 5) return;
            float padding = Math.Min(3, Math.Min(bounds.Width, bounds.Height) / 4);
            float width = bounds.Width - 2 * padding, height = bounds.Height - 2 * padding;
            float left = bounds.Left + padding, top = bounds.Top + padding;
            if (plot.AxisY is { } axis)
                drawing.Line(At(0, axis), At(1, axis), Ink(plot.Group.Colors.Axis), .55f);
            var series = Ink(plot.Group.Colors.Series);
            float weight = (float)Math.Clamp(plot.Group.LineWeight, .45, padding);
            foreach (var segment in plot.Segments)
                drawing.Line(At(segment.X1, segment.Y1), At(segment.X2, segment.Y2), series, weight);
            foreach (var bar in plot.Bars)
                drawing.Fill(FixedPageRect.Create(left + (float)(bar.X * width), top + (float)(bar.Top * height),
                    (float)(bar.Width * width), (float)(bar.Height * height)), Ink(bar.Color));
            foreach (var marker in plot.Markers)
                drawing.Ellipse(At(marker.X, marker.Y), Math.Min(1.5f, padding), Math.Min(1.5f, padding), Ink(marker.Color));

            Vector2 At(double x, double y) => new(left + (float)(x * width), top + (float)(y * height));
            uint Ink(string value)
            {
                uint color = FixedPageColor.Parse(value, FixedPageColor.Black);
                return monochrome ? FixedPageColor.Grayscale(color) : color;
            }
        }
    }
}
