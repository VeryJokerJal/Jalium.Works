using Jalium.Works.Engine;
using SkiaSharp;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private sealed record WorksheetPrintObject(int Order, LogicalBounds Bounds, WorksheetChart? Chart = null,
            WorksheetDrawing? Drawing = null)
        {
            internal LogicalBounds VisualBounds { get; } = Drawing is null ? Bounds : WorksheetDrawings.VisualBounds(Drawing, Bounds);
        }

        private void DrawWorksheetObject(SKCanvas canvas, WorksheetDrawing drawing, LogicalBounds layout, bool monochrome)
        {
            var bounds = SKRect.Create(0, 0, (float)layout.Width, (float)layout.Height);
            if (drawing.Rotation != 0) canvas.RotateDegrees((float)drawing.Rotation, bounds.MidX, bounds.MidY);
            if (drawing.FlipHorizontal || drawing.FlipVertical)
                canvas.Scale(drawing.FlipHorizontal ? -1 : 1, drawing.FlipVertical ? -1 : 1, bounds.MidX, bounds.MidY);
            using var fill = drawing.Fill is { } background ? new SKPaint
            {
                Color = Ink(background, monochrome), IsAntialias = true
            } : null;
            using var stroke = drawing.Stroke is { } outline && drawing.StrokeWidth > 0 ? new SKPaint
            {
                Color = Ink(outline, monochrome), IsAntialias = true, IsStroke = true, StrokeWidth = (float)drawing.StrokeWidth
            } : null;
            switch (drawing.Kind)
            {
                case WorksheetDrawingKind.Picture when drawing.Picture is { } picture:
                    using (var gray = monochrome ? SKColorFilter.CreateColorMatrix(
                        [.2126f, .7152f, .0722f, 0, 0, .2126f, .7152f, .0722f, 0, 0, .2126f, .7152f, .0722f, 0, 0, 0, 0, 0, 1, 0]) : null)
                    using (var paint = gray is not null ? new SKPaint { ColorFilter = gray } : null)
                        DrawRaster(canvas, bounds, picture, drawing.Crop, paint);
                    if (stroke is not null) canvas.DrawRect(bounds, stroke);
                    break;
                case WorksheetDrawingKind.Line:
                    if (stroke is not null) canvas.DrawLine(0, 0, bounds.Right, bounds.Bottom, stroke);
                    break;
                case WorksheetDrawingKind.Ellipse:
                    if (fill is not null) canvas.DrawOval(bounds, fill);
                    if (stroke is not null) canvas.DrawOval(bounds, stroke);
                    break;
                default:
                    if (fill is not null) canvas.DrawRect(bounds, fill);
                    if (stroke is not null) canvas.DrawRect(bounds, stroke);
                    break;
            }
            if (drawing.Text.Length != 0 && bounds.Width > 16 && bounds.Height > 12)
            {
                canvas.ClipRect(bounds);
                var style = new TextPiece("", null, (float)drawing.FontSize, Ink(drawing.TextColor, monochrome));
                float top = 8, height = (float)(drawing.FontSize * 1.25);
                foreach (string line in drawing.Text.ReplaceLineEndings("\n").Split('\n'))
                {
                    if (top > bounds.Bottom) break;
                    DrawSingle(canvas, line, 8, top, bounds.Width - 16, style);
                    top += height;
                }
            }

            static SKColor Ink(uint argb, bool gray)
            {
                byte r = (byte)(argb >> 16), g = (byte)(argb >> 8), b = (byte)argb, a = (byte)(argb >> 24);
                if (gray) r = g = b = (byte)Math.Round(.2126 * r + .7152 * g + .0722 * b);
                return new(r, g, b, a);
            }
        }
    }
}
