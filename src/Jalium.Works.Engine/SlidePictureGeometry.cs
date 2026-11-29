using System.Collections.Immutable;
using System.Numerics;

namespace Jalium.Works.Engine;

internal static class SlidePictureGeometry
{
    // The preset outlines follow the ECMA-376 DrawingML geometry definitions.
    private static readonly Dictionary<SlidePictureMask, Preset> Presets = new()
    {
        [SlidePictureMask.Rectangle] = new("rect", []),
        [SlidePictureMask.Ellipse] = new("ellipse", []),
        [SlidePictureMask.RoundedRectangle] = new("roundRect", ["adj"]),
        [SlidePictureMask.SnippedRectangle] = new("snip1Rect", ["adj"]),
        [SlidePictureMask.Triangle] = new("triangle", ["adj"]),
        [SlidePictureMask.RightTriangle] = new("rtTriangle", []),
        [SlidePictureMask.Diamond] = new("diamond", []),
        [SlidePictureMask.Parallelogram] = new("parallelogram", ["adj"]),
        [SlidePictureMask.Trapezoid] = new("trapezoid", ["adj"]),
        [SlidePictureMask.Pentagon] = new("pentagon", ["hf", "vf"]),
        [SlidePictureMask.Hexagon] = new("hexagon", ["adj", "vf"]),
        [SlidePictureMask.Octagon] = new("octagon", ["adj"]),
        [SlidePictureMask.Chevron] = new("chevron", ["adj"]),
        [SlidePictureMask.RightArrow] = new("rightArrow", ["adj1", "adj2"]),
        [SlidePictureMask.FivePointStar] = new("star5", ["adj", "hf", "vf"]),
        [SlidePictureMask.Heart] = new("heart", []),
        [SlidePictureMask.Plus] = new("plus", ["adj"]),
        [SlidePictureMask.Donut] = new("donut", ["adj"])
    };
    private static readonly Dictionary<string, SlidePictureMask> Masks = Presets.ToDictionary(item => item.Value.Name, item => item.Key, StringComparer.Ordinal);

    internal static string NativeName(SlidePictureMask mask) => Presets[mask].Name;
    internal static bool TryReadMask(string name, out SlidePictureMask mask) => Masks.TryGetValue(name, out mask);

    internal static bool ValidMask(SlideObject item) =>
        ValidAdjustments(item.PictureMask, item.PictureMaskAdjustments) &&
        (!item.HasPictureOutline || item.Kind == SlideObjectKind.Image && item.Visual?.Kind != SlideVisualKind.Model3D) &&
        (item.PictureOutline is null || item.PictureMask == SlidePictureMask.Rectangle && item.PictureOutline.IsValid());

    internal static FixedPathSegment[] Outline(SlideObject item, LogicalBounds bounds) =>
        item.PictureOutline?.ToDrawingPath(bounds) ?? Outline(item.PictureMask, bounds, item.PictureMaskAdjustments);

    internal static bool ValidAdjustments(SlidePictureMask mask, ImmutableArray<SlidePictureMaskAdjustment> adjustments)
    {
        if (!Presets.TryGetValue(mask, out var preset)) return false;
        if (adjustments.IsDefaultOrEmpty) return true;
        if (adjustments.Length > preset.Adjustments.Length) return false;
        int used = 0;
        foreach (var adjustment in adjustments)
        {
            int index = Array.IndexOf(preset.Adjustments, adjustment.Name);
            if (index < 0 || (used & (1 << index)) != 0 ||
                (adjustment.Name is "hf" or "vf" && adjustment.Value is not (>= 1 and <= 200_000))) return false;
            used |= 1 << index;
        }
        return true;
    }

    internal static FixedPathSegment[] Outline(SlidePictureMask mask, LogicalBounds bounds,
        ImmutableArray<SlidePictureMaskAdjustment> adjustments = default)
    {
        var path = new OutlineWriter(bounds.X, bounds.Y);
        double w = bounds.Width, h = bounds.Height, halfWidth = w / 2, halfHeight = h / 2, shortSide = Math.Min(w, h);
        double Inset(int fallback, double maximum, string name = "adj") =>
            Math.Clamp(shortSide * Adjustment(name, fallback) / 100_000, 0, maximum);

        switch (mask)
        {
            case SlidePictureMask.Rectangle:
                path.Polygon((0, 0), (w, 0), (w, h), (0, h));
                break;
            case SlidePictureMask.Ellipse:
                path.Ellipse(halfWidth, halfHeight, halfWidth, halfHeight);
                break;
            case SlidePictureMask.RoundedRectangle:
                path.RoundedRectangle(w, h, Inset(16_667, shortSide / 2));
                break;
            case SlidePictureMask.SnippedRectangle:
                double snip = Inset(16_667, shortSide / 2);
                path.Polygon((0, 0), (w - snip, 0), (w, snip), (w, h), (0, h));
                break;
            case SlidePictureMask.Triangle:
                path.Polygon((0, h), (w * Math.Clamp(Adjustment("adj", 50_000), 0, 100_000) / 100_000, 0), (w, h));
                break;
            case SlidePictureMask.RightTriangle:
                path.Polygon((0, h), (0, 0), (w, h));
                break;
            case SlidePictureMask.Diamond:
                path.Polygon((0, halfHeight), (halfWidth, 0), (w, halfHeight), (halfWidth, h));
                break;
            case SlidePictureMask.Parallelogram:
                double slope = Inset(25_000, w);
                path.Polygon((0, h), (slope, 0), (w, 0), (w - slope, h));
                break;
            case SlidePictureMask.Trapezoid:
                double top = Inset(25_000, halfWidth);
                path.Polygon((0, h), (top, 0), (w - top, 0), (w, h));
                break;
            case SlidePictureMask.Pentagon:
            case SlidePictureMask.FivePointStar:
                bool star = mask == SlidePictureMask.FivePointStar;
                double radiusX = halfWidth * Adjustment("hf", 105_146) / 100_000;
                double radiusY = halfHeight * Adjustment("vf", 110_557) / 100_000;
                double innerRadius = Math.Clamp(Adjustment("adj", 19_098), 0, 50_000) / 50_000;
                int points = star ? 10 : 5;
                path.Move(halfWidth, 0);
                for (int index = 1; index < points; index++)
                {
                    double angle = -Math.PI / 2 + Math.Tau * index / points;
                    double ratio = star && index % 2 != 0 ? innerRadius : 1;
                    path.Line(halfWidth + radiusX * ratio * Math.Cos(angle), radiusY + radiusY * ratio * Math.Sin(angle));
                }
                path.Close();
                break;
            case SlidePictureMask.Hexagon:
                double shoulder = Inset(25_000, halfWidth);
                double rise = halfHeight * Adjustment("vf", 115_470) / 100_000 * Math.Sin(Math.PI / 3);
                path.Polygon((0, halfHeight), (shoulder, halfHeight - rise), (w - shoulder, halfHeight - rise),
                    (w, halfHeight), (w - shoulder, halfHeight + rise), (shoulder, halfHeight + rise));
                break;
            case SlidePictureMask.Octagon:
                double bevel = Inset(29_289, shortSide / 2);
                path.Polygon((0, bevel), (bevel, 0), (w - bevel, 0), (w, bevel), (w, h - bevel),
                    (w - bevel, h), (bevel, h), (0, h - bevel));
                break;
            case SlidePictureMask.Chevron:
                double cut = Inset(50_000, w);
                path.Polygon((0, 0), (w - cut, 0), (w, halfHeight), (w - cut, h), (0, h), (cut, halfHeight));
                break;
            case SlidePictureMask.RightArrow:
                double neck = w - Inset(50_000, w, "adj2");
                double shaft = halfHeight * Math.Clamp(Adjustment("adj1", 50_000), 0, 100_000) / 100_000;
                path.Polygon((0, halfHeight - shaft), (neck, halfHeight - shaft), (neck, 0), (w, halfHeight),
                    (neck, h), (neck, halfHeight + shaft), (0, halfHeight + shaft));
                break;
            case SlidePictureMask.Heart:
                path.Move(halfWidth, h / 4);
                path.Cubic(halfWidth + w * 10 / 48, -h / 3, halfWidth + w * 49 / 48, h / 4, halfWidth, h);
                path.Cubic(halfWidth - w * 49 / 48, h / 4, halfWidth - w * 10 / 48, -h / 3, halfWidth, h / 4);
                path.Close();
                break;
            case SlidePictureMask.Plus:
                double arm = Inset(25_000, shortSide / 2);
                path.Polygon((0, arm), (arm, arm), (arm, 0), (w - arm, 0), (w - arm, arm), (w, arm),
                    (w, h - arm), (w - arm, h - arm), (w - arm, h), (arm, h), (arm, h - arm), (0, h - arm));
                break;
            case SlidePictureMask.Donut:
                double band = Inset(25_000, shortSide / 2);
                path.Ellipse(halfWidth, halfHeight, halfWidth, halfHeight);
                if (band < shortSide / 2)
                    path.Ellipse(halfWidth, halfHeight, halfWidth - band, halfHeight - band, reverse: true);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(mask));
        }
        return path.Segments.ToArray();

        double Adjustment(string name, int fallback)
        {
            if (!adjustments.IsDefaultOrEmpty)
                foreach (var adjustment in adjustments)
                    if (adjustment.Name == name) return adjustment.Value;
            return fallback;
        }
    }

    internal static bool Contains(SlideObject item, double x, double y)
    {
        double width = item.Bounds.Width, height = item.Bounds.Height;
        if (x < 0 || x > width || y < 0 || y > height) return false;
        if (!item.HasPictureOutline) return true;
        if (item.PictureMask == SlidePictureMask.Ellipse)
        {
            double nx = x * 2 / width - 1, ny = y * 2 / height - 1;
            return nx * nx + ny * ny <= 1;
        }
        if (item.PictureMask == SlidePictureMask.Donut)
        {
            double radiusX = width / 2, radiusY = height / 2;
            double band = Math.Min(radiusX, radiusY) / 2;
            if (!item.PictureMaskAdjustments.IsDefaultOrEmpty)
                band = Math.Min(width, height) * Math.Clamp(item.PictureMaskAdjustments[0].Value, 0, 50_000) / 100_000;
            double dx = x - radiusX, dy = y - radiusY;
            if (!InEllipse(radiusX, radiusY, dx, dy)) return false;
            return band >= Math.Min(radiusX, radiusY) || !InEllipse(radiusX - band, radiusY - band, dx, dy);
        }

        int winding = 0;
        var outline = Outline(item, new(0, 0, width, height));
        foreach (var contour in FixedDrawingPath.Flatten(outline, Matrix3x2.CreateScale(2), 32_768, maximumDepth: 7))
        {
            Vector2 previous = contour.Points[^1];
            foreach (var point in contour.Points)
            {
                if ((previous.Y <= y) != (point.Y <= y) &&
                    x < previous.X + (y - previous.Y) * (point.X - previous.X) / (point.Y - previous.Y))
                    winding += previous.Y < point.Y ? 1 : -1;
                previous = point;
            }
        }
        return winding != 0;

        static bool InEllipse(double rx, double ry, double x, double y) =>
            (x / rx) * (x / rx) + (y / ry) * (y / ry) <= 1;
    }

    private sealed record Preset(string Name, string[] Adjustments);

    private sealed class OutlineWriter(double left, double top)
    {
        private const double Kappa = .5522847498307936;
        private Vector2 _start;
        internal List<FixedPathSegment> Segments { get; } = [];

        internal void Move(double x, double y) => Segments.Add(new(FixedPathVerb.Move, _start = Point(x, y)));
        internal void Line(double x, double y) => Segments.Add(new(FixedPathVerb.Line, Point(x, y)));
        internal void Cubic(double x1, double y1, double x2, double y2, double x, double y) =>
            Segments.Add(new(FixedPathVerb.Cubic, Point(x, y), Point(x1, y1), Point(x2, y2)));
        internal void Close() => Segments.Add(new(FixedPathVerb.Close, _start));
        private Vector2 Point(double x, double y) => new((float)(left + x), (float)(top + y));

        internal void Polygon(params (double X, double Y)[] vertices)
        {
            Move(vertices[0].X, vertices[0].Y);
            foreach (var (x, y) in vertices.AsSpan(1)) Line(x, y);
            Close();
        }

        internal void RoundedRectangle(double w, double h, double radius)
        {
            double tangent = radius * Kappa;
            Move(radius, 0);
            Line(w - radius, 0);
            Cubic(w - radius + tangent, 0, w, radius - tangent, w, radius);
            Line(w, h - radius);
            Cubic(w, h - radius + tangent, w - radius + tangent, h, w - radius, h);
            Line(radius, h);
            Cubic(radius - tangent, h, 0, h - radius + tangent, 0, h - radius);
            Line(0, radius);
            Cubic(0, radius - tangent, radius - tangent, 0, radius, 0);
            Close();
        }

        internal void Ellipse(double x, double y, double rx, double ry, bool reverse = false)
        {
            if (reverse) ry = -ry;
            double dx = rx * Kappa, dy = ry * Kappa;
            Move(x + rx, y);
            Cubic(x + rx, y + dy, x + dx, y + ry, x, y + ry);
            Cubic(x - dx, y + ry, x - rx, y + dy, x - rx, y);
            Cubic(x - rx, y - dy, x - dx, y - ry, x, y - ry);
            Cubic(x + dx, y - ry, x + rx, y - dy, x + rx, y);
            Close();
        }
    }
}
