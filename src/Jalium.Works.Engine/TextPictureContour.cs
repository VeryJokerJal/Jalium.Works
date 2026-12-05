using System.Globalization;
using System.Numerics;
using System.Text;

namespace Jalium.Works.Engine;

/// <summary>An SVG path defining the even-odd wrap region in the unrotated, cropped picture frame.</summary>
/// <remarks>The top-left is (0, 0) and the bottom-right is (21600, 21600). Open subpaths close for wrapping.</remarks>
public sealed record TextPictureContour(string PathData, bool Edited = true)
{
    public const int CoordinateSize = 21_600;
    internal const int MaximumSegments = 2_048;
    internal const int MaximumDataLength = 98_304;
    private const int MaximumFlattenedPoints = 8_192;

    internal static TextPictureContour Rectangle { get; } = new("M 0 0 L 21600 0 L 21600 21600 L 0 21600 Z", Edited: false);

    internal FixedPathSegment[]? DrawingPath()
    {
        if (PathData is not { Length: > 0 and <= MaximumDataLength } ||
            FixedSvgPath.Parse(PathData) is not { Length: >= 2 and <= MaximumSegments } path)
            return null;
        int reserved = path.Count(segment => segment.Verb == FixedPathVerb.Move) * 2 + 2;
        return path.Length + reserved <= MaximumSegments &&
            path.All(segment => Valid(segment.End) && Valid(segment.Control1) && Valid(segment.Control2)) ? path : null;

        static bool Valid(Vector2 point) => point.X is >= (-4 * CoordinateSize) and <= (5 * CoordinateSize) &&
            point.Y is >= (-4 * CoordinateSize) and <= (5 * CoordinateSize);
    }

    internal List<FixedPathContour> Flatten(Matrix3x2 transform, bool forWordPolygon = false)
    {
        if (DrawingPath() is not { } path) return [];
        int budget = forWordPolygon ? MaximumSegments - 2 * path.Count(segment => segment.Verb == FixedPathVerb.Move) - 2 :
            MaximumFlattenedPoints;
        int curves = path.Count(segment => segment.Verb == FixedPathVerb.Cubic);
        int budgetPerCurve = (budget - path.Length + curves) / Math.Max(curves, 1);
        int depth = Math.Min(12, BitOperations.Log2((uint)budgetPerCurve));
        return FixedDrawingPath.Flatten(path, transform, budget, depth);
    }

    internal static TextPictureContour? FromDrawingPath(
        IEnumerable<FixedPathSegment> path, Matrix3x2 transform, bool edited)
    {
        var data = new StringBuilder();
        foreach (var segment in path)
        {
            if (data.Length != 0) data.Append(' ');
            switch (segment.Verb)
            {
                case FixedPathVerb.Move:
                    data.Append('M');
                    Add(segment.End);
                    break;
                case FixedPathVerb.Line:
                    data.Append('L');
                    Add(segment.End);
                    break;
                case FixedPathVerb.Cubic:
                    data.Append('C');
                    Add(segment.Control1);
                    Add(segment.Control2);
                    Add(segment.End);
                    break;
                case FixedPathVerb.Close:
                    data.Append('Z');
                    break;
            }
            if (data.Length > MaximumDataLength) return null;
        }
        var contour = new TextPictureContour(data.ToString(), edited);
        return contour.DrawingPath() is not null ? contour : null;

        void Add(Vector2 point)
        {
            point = Vector2.Transform(point, transform);
            data.Append(' ').Append(point.X.ToString("0.######", CultureInfo.InvariantCulture));
            data.Append(' ').Append(point.Y.ToString("0.######", CultureInfo.InvariantCulture));
        }
    }

    internal static IEnumerable<FixedPathSegment> Polygon(IEnumerable<Vector2> points)
    {
        bool first = true;
        foreach (var point in points)
        {
            yield return new(first ? FixedPathVerb.Move : FixedPathVerb.Line, point);
            first = false;
        }
        if (!first) yield return new(FixedPathVerb.Close, default);
    }
}
