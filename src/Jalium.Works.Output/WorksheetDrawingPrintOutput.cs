using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private sealed record WorksheetPrintObject(int Order, LogicalBounds Bounds, WorksheetChart? Chart = null,
            WorksheetDrawing? Drawing = null, WorksheetAdvancedChart? Advanced = null, WorksheetEmbeddedView? Embedded = null)
        {
            internal LogicalBounds VisualBounds { get; } = Drawing is null ? Bounds : WorksheetDrawings.VisualBounds(Drawing, Bounds);
        }

        private void DrawAdvancedWorksheetChart(WorksheetPageDrawing page, WorksheetAdvancedChart? chart, LogicalBounds bounds,
            ChartRect clip, bool monochrome, WorksheetEmbeddedView? embedded = null)
        {
            var rect = FixedPageRect.Create(0, 0, (float)bounds.Width, (float)bounds.Height);
            page.Fill(rect, FixedPageColor.White);
            page.Stroke(rect, FixedPageColor.Rgb(216, 226, 219), .8f);
            var canvas = new FixedChartDrawing(page, clip, monochrome);
            if (embedded is not null)
                WorksheetChartGeometry.DrawEmbedded(canvas, embedded, bounds.Width, bounds.Height, Image);
            else if (chart is not null)
                WorksheetChartGeometry.DrawAdvanced(canvas, chart, bounds.Width, bounds.Height, Image, culture);

            bool Image(RasterAsset picture, ChartRect placement)
            {
                page.Raster(FixedPageRect.Create((float)placement.X, (float)placement.Y, (float)placement.Width,
                    (float)placement.Height), picture, null, monochrome);
                return true;
            }
        }

        private static void DrawWorksheetObject(WorksheetPageDrawing page, WorksheetDrawing drawing, LogicalBounds layout, bool monochrome)
        {
            var bounds = FixedPageRect.Create(0, 0, (float)layout.Width, (float)layout.Height);
            if (drawing.Rotation != 0) page.Rotate((float)drawing.Rotation, bounds.MidX, bounds.MidY);
            if (drawing.FlipHorizontal || drawing.FlipVertical)
                page.Scale(drawing.FlipHorizontal ? -1 : 1, drawing.FlipVertical ? -1 : 1, bounds.MidX, bounds.MidY);
            uint? fill = drawing.Fill is { } background ? Ink(background, monochrome) : null;
            uint? stroke = drawing.Stroke is { } outline && drawing.StrokeWidth > 0 ? Ink(outline, monochrome) : null;
            float thickness = (float)drawing.StrokeWidth;
            switch (drawing.Kind)
            {
                case WorksheetDrawingKind.Picture when drawing.Picture is { } picture:
                    page.Raster(bounds, picture, drawing.Crop, monochrome);
                    if (stroke is { } pictureEdge) page.Stroke(bounds, pictureEdge, thickness);
                    break;
                case WorksheetDrawingKind.Line:
                    if (stroke is { } lineInk) page.Line(new(0, 0), new(bounds.Right, bounds.Bottom), lineInk, thickness);
                    break;
                case WorksheetDrawingKind.Ellipse:
                    var center = new Vector2(bounds.MidX, bounds.MidY);
                    if (fill is { } ovalFill) page.Ellipse(center, bounds.Width / 2, bounds.Height / 2, ovalFill);
                    if (stroke is { } ovalEdge) page.Ellipse(center, bounds.Width / 2, bounds.Height / 2, ovalEdge, thickness);
                    break;
                default:
                    if (fill is { } rectFill) page.Fill(bounds, rectFill);
                    if (stroke is { } rectEdge) page.Stroke(bounds, rectEdge, thickness);
                    break;
            }
            if (drawing.Text.Length != 0 && bounds.Width > 16 && bounds.Height > 12)
            {
                page.ClipRect(bounds);
                var style = new TextPiece("", null, (float)drawing.FontSize, Ink(drawing.TextColor, monochrome));
                float top = 8, height = (float)(drawing.FontSize * 1.25);
                foreach (string line in drawing.Text.ReplaceLineEndings("\n").Split('\n'))
                {
                    if (top > bounds.Bottom) break;
                    page.DrawSingle(line, 8, top, bounds.Width - 16, style);
                    top += height;
                }
            }

            static uint Ink(uint argb, bool gray)
            {
                byte r = (byte)(argb >> 16), g = (byte)(argb >> 8), b = (byte)argb, a = (byte)(argb >> 24);
                if (gray) r = g = b = (byte)Math.Round(.2126 * r + .7152 * g + .0722 * b);
                return FixedPageColor.Rgb(r, g, b, a);
            }
        }
    }
}
