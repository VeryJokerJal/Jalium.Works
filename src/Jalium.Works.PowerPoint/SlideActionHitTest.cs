using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

internal static class SlideActionHitTest
{
    internal static SlideObject? ObjectAt(Slide slide, double x, double y, double lineTolerance, Func<Guid, bool>? isVisible = null)
    {
        for (int index = slide.Objects.Length - 1; index >= 0; index--)
        {
            var item = slide.Objects[index];
            if (isVisible?.Invoke(item.Id) == false) continue;
            var bounds = item.Bounds;
            double cx = bounds.X + bounds.Width / 2, cy = bounds.Y + bounds.Height / 2;
            double dx = x - cx, dy = y - cy;
            if (item.Rotation != 0)
            {
                double angle = -item.Rotation * Math.PI / 180;
                double cosine = Math.Cos(angle), sine = Math.Sin(angle);
                (dx, dy) = (dx * cosine - dy * sine, dx * sine + dy * cosine);
            }
            double nx = dx / (bounds.Width / 2), ny = dy / (bounds.Height / 2);
            bool contains = item.Kind switch
            {
                SlideObjectKind.Ellipse => nx * nx + ny * ny <= 1,
                SlideObjectKind.Line => OnLine(dx + bounds.Width / 2, dy + bounds.Height / 2, bounds.Width, bounds.Height, lineTolerance),
                _ => Math.Abs(nx) <= 1 && Math.Abs(ny) <= 1
            };
            if (contains) return item;
        }
        return null;
    }

    private static bool OnLine(double x, double y, double width, double height, double tolerance)
    {
        double along = Math.Clamp((x * width + y * height) / (width * width + height * height), 0, 1);
        double dx = x - along * width, dy = y - along * height;
        return dx * dx + dy * dy <= tolerance * tolerance;
    }
}
