using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private abstract class WorksheetPageDrawing
        {
            internal virtual void ReserveText(string text) { }
            internal abstract void Save();
            internal abstract void Restore();
            internal abstract void ClipRect(FixedPageRect bounds);
            internal abstract void Translate(float x, float y);
            internal abstract void Scale(float scale);
            internal abstract void Scale(float sx, float sy, float x, float y);
            internal abstract void Rotate(float degrees, float x, float y);
            internal abstract void DrawSingle(string value, float left, float top, float width, TextPiece style,
                ParagraphAlignment alignment = ParagraphAlignment.Left);
            internal abstract void DrawLine(TextLine line, float left, float top, float width, ParagraphAlignment alignment, FixedPageRect clip);
            internal abstract void Fill(FixedPageRect bounds, uint color);
            internal abstract void Stroke(FixedPageRect bounds, uint color, float thickness);
            internal abstract void Line(Vector2 first, Vector2 last, uint color, float thickness);
            internal abstract void RoundRectangle(FixedPageRect bounds, float rx, float ry, uint color, float? thickness = null);
            internal abstract void Ellipse(Vector2 center, float rx, float ry, uint color, float? thickness = null);
            internal abstract void Polygon(IList<ChartPoint> points, uint color);
            internal abstract void Raster(FixedPageRect bounds, RasterAsset picture, ImageCrop? crop, bool monochrome);
        }
    }
}
