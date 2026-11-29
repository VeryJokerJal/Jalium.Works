using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

internal static class SlidePictureVisuals
{
    internal static Geometry Outline(SlidePictureMask mask, Rect bounds) => mask == SlidePictureMask.Rectangle
        ? new RectangleGeometry(bounds) : Geometry(SlidePictureGeometry.Outline(mask, Frame(bounds)));

    internal static Geometry Outline(SlideObject item, Rect bounds) => item.HasPictureOutline
        ? Geometry(SlidePictureGeometry.Outline(item, Frame(bounds))) : new RectangleGeometry(bounds);

    private static LogicalBounds Frame(Rect bounds) => new(bounds.X, bounds.Y, bounds.Width, bounds.Height);

    private static PathGeometry Geometry(FixedPathSegment[] segments)
    {
        // The native clip consumes PathGeometry figures, including the opposite winding of holes.
        var geometry = new PathGeometry { FillRule = FillRule.Nonzero };
        PathFigure? figure = null;
        foreach (var segment in segments)
        {
            var end = new Point(segment.End.X, segment.End.Y);
            switch (segment.Verb)
            {
                case FixedPathVerb.Move:
                    figure = new PathFigure { StartPoint = end, IsFilled = true, IsClosed = true };
                    geometry.Figures.Add(figure);
                    break;
                case FixedPathVerb.Line: figure!.Segments.Add(new LineSegment { Point = end }); break;
                case FixedPathVerb.Cubic:
                    figure!.Segments.Add(new BezierSegment
                    {
                        Point1 = new(segment.Control1.X, segment.Control1.Y),
                        Point2 = new(segment.Control2.X, segment.Control2.Y),
                        Point3 = end
                    });
                    break;
            }
        }
        return geometry;
    }
}
