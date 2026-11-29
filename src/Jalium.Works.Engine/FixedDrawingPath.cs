using System.Numerics;

namespace Jalium.Works.Engine;

internal enum FixedPathVerb { Move, Line, Cubic, Close }

internal readonly record struct FixedPathSegment(FixedPathVerb Verb, Vector2 End, Vector2 Control1 = default, Vector2 Control2 = default);
internal sealed record FixedPathContour(List<Vector2> Points, bool Closed);

internal static class FixedDrawingPath
{
    internal static List<FixedPathContour> Flatten(ReadOnlySpan<FixedPathSegment> path, Matrix3x2 transform, int maximumPoints, int maximumDepth = 12)
    {
        var contours = new List<FixedPathContour>();
        List<Vector2>? points = null;
        Vector2 pen = default;
        int count = 0;
        foreach (var segment in path)
        {
            switch (segment.Verb)
            {
                case FixedPathVerb.Move:
                    EndContour(false);
                    points = [];
                    Add(segment.End);
                    break;
                case FixedPathVerb.Line: Add(segment.End); break;
                case FixedPathVerb.Cubic: Cubic(pen, segment.Control1, segment.Control2, segment.End, 0); break;
                case FixedPathVerb.Close: EndContour(true); break;
            }
            pen = segment.End;
        }
        EndContour(false);
        return contours;

        void Add(Vector2 point)
        {
            if (++count > maximumPoints) throw new InvalidDataException("曲线路径超出绘图预算。");
            points!.Add(point);
        }

        void EndContour(bool closed)
        {
            if (points is { Count: > 1 }) contours.Add(new(points, closed));
            points = null;
        }

        void Cubic(Vector2 a, Vector2 b, Vector2 c, Vector2 d, int depth)
        {
            var first = Vector2.TransformNormal(b - Vector2.Lerp(a, d, 1f / 3), transform);
            var second = Vector2.TransformNormal(c - Vector2.Lerp(a, d, 2f / 3), transform);
            if (depth == maximumDepth || MathF.Max(first.LengthSquared(), second.LengthSquared()) <= .16f * .16f)
            {
                Add(d);
                return;
            }
            var ab = (a + b) * .5f;
            var bc = (b + c) * .5f;
            var cd = (c + d) * .5f;
            var left = (ab + bc) * .5f;
            var right = (bc + cd) * .5f;
            var mid = (left + right) * .5f;
            Cubic(a, ab, left, mid, depth + 1);
            Cubic(mid, right, cd, d, depth + 1);
        }
    }
}
