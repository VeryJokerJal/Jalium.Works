using Jalium.UI;
using Jalium.UI.Media;

namespace Jalium.Works.Sdk.UI;

internal static class DocumentDrawing
{
    internal static void DrawRectangle(DrawingContext context, Brush? fill, Pen? outline, Rect bounds)
    {
        if (bounds.IsEmpty) return;
        if (fill is not null) context.DrawRectangle(fill, null, bounds);
        if (outline is null) return;

        // A closed path preserves the empty interior of an outline during Vulkan replay.
        var path = new StreamGeometry();
        using (var figure = path.Open())
        {
            figure.BeginFigure(new Point(bounds.Left, bounds.Top), isFilled: false, isClosed: true);
            figure.LineTo(new Point(bounds.Right, bounds.Top), isStroked: true, isSmoothJoin: false);
            figure.LineTo(new Point(bounds.Right, bounds.Bottom), isStroked: true, isSmoothJoin: false);
            figure.LineTo(new Point(bounds.Left, bounds.Bottom), isStroked: true, isSmoothJoin: false);
        }
        context.DrawGeometry(null, outline, path);
    }

    internal static void DrawEllipse(DrawingContext context, Brush? fill, Pen? outline, Point center, double radiusX, double radiusY)
    {
        if ((fill is null && outline is null) || radiusX <= 0 || radiusY <= 0) return;

        // The path keeps the ellipse in local coordinates when the editor rotates the shape.
        var left = new Point(center.X - radiusX, center.Y);
        var right = new Point(center.X + radiusX, center.Y);
        var radii = new Size(radiusX, radiusY);
        var path = new StreamGeometry();
        using (var figure = path.Open())
        {
            figure.BeginFigure(left, isFilled: fill is not null, isClosed: true);
            figure.ArcTo(right, radii, 0, false, SweepDirection.Clockwise, true, false);
            figure.ArcTo(left, radii, 0, false, SweepDirection.Clockwise, true, false);
        }
        context.DrawGeometry(fill, outline, path);
    }
}
