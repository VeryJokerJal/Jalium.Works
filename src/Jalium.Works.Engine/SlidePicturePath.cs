using System.Collections.Immutable;
using System.Numerics;

namespace Jalium.Works.Engine;

public enum SlidePicturePathCommand { MoveTo, LineTo, QuadraticBezierTo, CubicBezierTo, Close }

/// <summary>A point in the picture outline's local integer coordinate system.</summary>
public readonly record struct SlidePicturePathPoint(long X, long Y);

/// <summary>A move, line, curve, or close command. A quadratic curve uses only Control1.</summary>
public readonly record struct SlidePicturePathSegment(SlidePicturePathCommand Command, SlidePicturePathPoint End = default,
    SlidePicturePathPoint Control1 = default, SlidePicturePathPoint Control2 = default);

/// <summary>A nonzero-winding outline scaled from its own coordinate system to the cropped picture frame.</summary>
public sealed record SlidePicturePath(long Width, long Height, ImmutableArray<SlidePicturePathSegment> Segments)
{
    public const int MaximumSegments = 256;
    internal const long MaximumCoordinate = 27_273_042_316_900;

    /// <summary>Creates an outline with one closed polygon. The final point connects to the first.</summary>
    public static SlidePicturePath Polygon(long width, long height, ImmutableArray<SlidePicturePathPoint> vertices) =>
        CreatePolygon(width, height, vertices) ?? throw new ArgumentException("轮廓坐标无效或未围成区域。", nameof(vertices));

    internal static SlidePicturePath? CreatePolygon(long width, long height, ImmutableArray<SlidePicturePathPoint> vertices)
    {
        if (vertices.IsDefault || vertices.Length is < 3 or >= MaximumSegments) return null;
        var segments = ImmutableArray.CreateBuilder<SlidePicturePathSegment>(vertices.Length + 1);
        for (int index = 0; index < vertices.Length; index++)
            segments.Add(new(index == 0 ? SlidePicturePathCommand.MoveTo : SlidePicturePathCommand.LineTo, vertices[index]));
        segments.Add(new(SlidePicturePathCommand.Close));
        var path = new SlidePicturePath(width, height, segments.MoveToImmutable());
        return path.IsValid() ? path : null;
    }

    internal bool SameAs(SlidePicturePath? other) => other is not null && Width == other.Width && Height == other.Height &&
        Segments.AsSpan().SequenceEqual(other.Segments.AsSpan());

    internal bool IsValid()
    {
        if (Width is <= 0 or > MaximumCoordinate || Height is <= 0 or > MaximumCoordinate ||
            Segments.IsDefault || Segments.Length is < 3 or > MaximumSegments) return false;
        bool open = false, area = false;
        SlidePicturePathPoint origin = default, direction = default;
        foreach (var segment in Segments)
        {
            switch (segment.Command)
            {
                case SlidePicturePathCommand.MoveTo when !open && Valid(segment.End) &&
                    segment.Control1 == default && segment.Control2 == default:
                    origin = segment.End;
                    direction = default;
                    open = true;
                    area = false;
                    break;
                case SlidePicturePathCommand.LineTo when open && Valid(segment.End) &&
                    segment.Control1 == default && segment.Control2 == default:
                    Add(segment.End);
                    break;
                case SlidePicturePathCommand.QuadraticBezierTo when open && Valid(segment.End) && Valid(segment.Control1) && segment.Control2 == default:
                    Add(segment.Control1);
                    Add(segment.End);
                    break;
                case SlidePicturePathCommand.CubicBezierTo when open && Valid(segment.End) && Valid(segment.Control1) && Valid(segment.Control2):
                    Add(segment.Control1);
                    Add(segment.Control2);
                    Add(segment.End);
                    break;
                case SlidePicturePathCommand.Close when open && area && segment.End == default &&
                    segment.Control1 == default && segment.Control2 == default:
                    open = false;
                    break;
                default: return false;
            }
        }
        return !open;

        bool Valid(SlidePicturePathPoint point) => point.X >= Math.Max(-MaximumCoordinate, -4 * Width) &&
            point.X <= Math.Min(MaximumCoordinate, 5 * Width) && point.Y >= Math.Max(-MaximumCoordinate, -4 * Height) &&
            point.Y <= Math.Min(MaximumCoordinate, 5 * Height);

        void Add(SlidePicturePathPoint point)
        {
            var delta = new SlidePicturePathPoint(point.X - origin.X, point.Y - origin.Y);
            if (direction == default) direction = delta;
            else if (!area) area = (decimal)direction.X * delta.Y != (decimal)direction.Y * delta.X;
        }
    }

    internal FixedPathSegment[] ToDrawingPath(LogicalBounds bounds)
    {
        var result = new FixedPathSegment[Segments.Length];
        double scaleX = bounds.Width / Width, scaleY = bounds.Height / Height;
        Vector2 start = default, previous = default;
        for (int index = 0; index < Segments.Length; index++)
        {
            var segment = Segments[index];
            var end = Point(segment.End);
            result[index] = segment.Command switch
            {
                SlidePicturePathCommand.MoveTo => new(FixedPathVerb.Move, start = end),
                SlidePicturePathCommand.LineTo => new(FixedPathVerb.Line, end),
                SlidePicturePathCommand.QuadraticBezierTo => Quadratic(end, Point(segment.Control1), previous),
                SlidePicturePathCommand.CubicBezierTo => new(FixedPathVerb.Cubic, end, Point(segment.Control1), Point(segment.Control2)),
                SlidePicturePathCommand.Close => new(FixedPathVerb.Close, start),
                _ => throw new InvalidDataException("图片轮廓包含未知路径命令。")
            };
            previous = result[index].End;
        }
        return result;

        Vector2 Point(SlidePicturePathPoint point) => new((float)(bounds.X + scaleX * point.X), (float)(bounds.Y + scaleY * point.Y));
        static FixedPathSegment Quadratic(Vector2 end, Vector2 control, Vector2 start) =>
            new(FixedPathVerb.Cubic, end, Vector2.Lerp(start, control, 2f / 3), Vector2.Lerp(end, control, 2f / 3));
    }
}
