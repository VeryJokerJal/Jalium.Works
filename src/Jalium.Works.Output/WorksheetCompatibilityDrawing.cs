using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private sealed class FixedWorksheetPageDrawing(PageRenderer renderer, FixedPageCanvas canvas) : WorksheetPageDrawing
        {
            internal override void Save() => canvas.Save();
            internal override void Restore() => canvas.Restore();
            internal override void ClipRect(FixedPageRect bounds) => canvas.ClipRect(bounds);
            internal override void Translate(float x, float y) => canvas.Translate(x, y);
            internal override void Scale(float scale) => canvas.Scale(scale);
            internal override void Scale(float sx, float sy, float x, float y) => canvas.Scale(sx, sy, x, y);
            internal override void Rotate(float degrees, float x, float y) => canvas.Rotate(degrees, x, y);

            internal override void DrawSingle(string value, float left, float top, float width, TextPiece style, ParagraphAlignment alignment) =>
                renderer.DrawSingle(canvas, value, left, top, width, style, alignment);

            internal override void DrawLine(TextLine line, float left, float top, float width, ParagraphAlignment alignment, FixedPageRect clip)
            {
                canvas.Save();
                canvas.ClipRect(clip);
                renderer.DrawLine(canvas, line, left, top, width, alignment);
                canvas.Restore();
            }

            internal override void Fill(FixedPageRect bounds, uint color) => canvas.DrawRect(bounds, new(color));
            internal override void HorizontalGradient(FixedPageRect bounds, uint left, uint right) =>
                canvas.DrawImage(GradientSamples(left, right), bounds, 255);
            internal override void Stroke(FixedPageRect bounds, uint color, float thickness) =>
                canvas.DrawRect(bounds, new(color, thickness));

            internal override void Line(Vector2 first, Vector2 last, uint color, float thickness) =>
                canvas.DrawLine(first, last, new(color, thickness));

            internal override void RoundRectangle(FixedPageRect bounds, float rx, float ry, uint color, float? thickness) =>
                canvas.DrawRoundRect(bounds, rx, ry, new(color, thickness));

            internal override void Ellipse(Vector2 center, float rx, float ry, uint color, float? thickness) =>
                canvas.DrawOval(center.X, center.Y, rx, ry, new(color, thickness));

            internal override void Polygon(IList<ChartPoint> points, uint color)
            {
                var path = new FixedPathSegment[points.Count + 1];
                path[0] = new(FixedPathVerb.Move, new((float)points[0].X, (float)points[0].Y));
                for (int index = 1; index < points.Count; index++)
                    path[index] = new(FixedPathVerb.Line, new((float)points[index].X, (float)points[index].Y));
                path[^1] = new(FixedPathVerb.Close, path[0].End);
                canvas.DrawPath(path, color, null);
            }

            internal override void Raster(FixedPageRect bounds, RasterAsset picture, ImageCrop? crop, bool monochrome) =>
                renderer.DrawRaster(canvas, bounds, picture, crop, monochrome);
        }
    }
}
