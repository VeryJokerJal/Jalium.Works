using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>One original sample in page points, with normalized pressure, signed tilt in degrees and elapsed time.</summary>
public readonly record struct TextInkPoint(double X, double Y, float Pressure = .5f, float TiltX = 0,
    float TiltY = 0, int Milliseconds = 0);

/// <summary>Samples are immutable. Placement, rotation, reflection and scaling live on the enclosing figure.</summary>
public sealed record TextInkTrace(ImmutableArray<TextInkPoint> Points)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CommentThreadId { get; init; }
}

/// <summary>The same pressure envelope drives paginated output, hit testing and DrawingML fallback paths.</summary>
public static class TextInk
{
    public const int MaximumSamplesPerStroke = 8192;
    public const int MaximumDocumentSamples = 100_000;

    public static TextFigure Create(Guid id, Guid anchorParagraphId, ImmutableArray<TextInkPoint> samples,
        string color = "#23334E", double width = 2, uint zOrder = 0)
    {
        var ink = new TextInkTrace(samples);
        var bounds = OriginalBounds(ink, width);
        var anchor = new TextPictureAnchor(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page,
            bounds.X, bounds.Y, Wrap: TextPictureWrap.InFrontOfText, ZOrder: zOrder);
        var node = new TextFigureNode(id, TextFigureKind.Ink, bounds with { X = 0, Y = 0 }, "手写墨迹",
            Stroke: color, StrokeWidth: width) { Ink = ink };
        int count = 0;
        TextFigures.ValidateNode(node, [], 0, ref count);
        if (anchorParagraphId == Guid.Empty || !anchor.IsValid) throw new InvalidDataException("墨迹锚点无效。");
        return new(anchorParagraphId, anchor, node);
    }

    internal static LogicalBounds OriginalBounds(TextInkTrace ink, double width)
    {
        if (ink.Points.IsDefaultOrEmpty || ink.Points.Length > MaximumSamplesPerStroke ||
            ink.CommentThreadId == Guid.Empty || width is not (>= .25 and <= 48))
            throw new InvalidDataException("墨迹采样数量、笔宽或批注标识无效。");
        double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
        int previousTime = 0;
        foreach (var sample in ink.Points)
        {
            if (sample.X is not (>= -144_000 and <= 144_000) || sample.Y is not (>= -144_000 and <= 144_000) ||
                sample.Pressure is not (>= 0 and <= 1) || sample.TiltX is not (>= -90 and <= 90) ||
                sample.TiltY is not (>= -90 and <= 90) || sample.Milliseconds < previousTime)
                throw new InvalidDataException("墨迹坐标、压力、倾角或采样时间无效。");
            previousTime = sample.Milliseconds;
            double r = Radius(sample, width);
            left = Math.Min(left, sample.X - r);
            top = Math.Min(top, sample.Y - r);
            right = Math.Max(right, sample.X + r);
            bottom = Math.Max(bottom, sample.Y + r);
        }
        if (right - left > 14_400 || bottom - top > 14_400) throw new InvalidDataException("单笔墨迹跨度超出限制。");
        return new(left, top, right - left, bottom - top);
    }

    private static double Radius(TextInkPoint point, double width) => width * (.15 + .7 * point.Pressure);

    internal static Vector2[] Outline(TextFigureNode node)
    {
        var ink = node.Ink!;
        var bounds = OriginalBounds(ink, node.StrokeWidth);
        var scale = new Vector2((float)(node.Frame.Width / bounds.Width), (float)(node.Frame.Height / bounds.Height));
        var dots = new List<(Vector2 Center, float Radius)>(ink.Points.Length);
        foreach (var p in ink.Points)
        {
            var center = new Vector2((float)(p.X - bounds.X), (float)(p.Y - bounds.Y));
            float radius = (float)Radius(p, node.StrokeWidth);
            if (dots.Count == 0 || Vector2.DistanceSquared(dots[^1].Center, center) > .000001f)
                dots.Add((center, radius));
            else if (dots[^1].Radius < radius) dots[^1] = (center, radius);
        }
        var result = new List<Vector2>(dots.Count * 2 + 16);
        if (dots.Count == 1) Arc(0, Vector2.UnitX, MathF.Tau, 16);
        else
        {
            Side(0, dots.Count - 1, 1);
            Side(dots.Count - 1, 0, -1);
        }
        return result.ToArray();

        void Side(int first, int last, int step)
        {
            Vector2 normal = Normal(first, step);
            result.Add((dots[first].Center + normal * dots[first].Radius) * scale);
            for (int i = first + step; i != last; i += step)
            {
                var next = Normal(i, step);
                var sum = normal + next;
                float dot = Vector2.Dot(normal, next);
                float turn = normal.X * next.Y - normal.Y * next.X;
                // Round the outside of sharp bends. A reversal may have no bisector.
                if (dot < .5f && turn >= 0)
                    Arc(i, normal, MathF.Atan2(MathF.Abs(turn), dot), 4);
                else
                    result.Add((dots[i].Center + (sum.LengthSquared() < 1e-6f ? next : Vector2.Normalize(sum)) * dots[i].Radius) * scale);
                normal = next;
            }
            Arc(last, normal, MathF.PI, 8);
        }

        Vector2 Normal(int i, int step)
        {
            var tangent = Vector2.Normalize(dots[i + step].Center - dots[i].Center);
            return new(tangent.Y, -tangent.X);
        }

        void Arc(int i, Vector2 start, float sweep, int segments)
        {
            var dot = dots[i];
            for (int k = 0; k < segments; k++)
            {
                var (sin, cos) = MathF.SinCos(sweep * k / segments);
                var direction = new Vector2(start.X * cos - start.Y * sin, start.X * sin + start.Y * cos);
                result.Add((dot.Center + direction * dot.Radius) * scale);
            }
        }
    }

    internal static bool Hit(TextFigureNode node, Vector2 point, float radius = 0)
    {
        if (point.X < -radius || point.Y < -radius || point.X > node.Frame.Width + radius ||
            point.Y > node.Frame.Height + radius) return false;
        var path = Outline(node);
        int winding = 0;
        var previous = path[^1];
        foreach (var vertex in path)
        {
            var delta = vertex - previous;
            float length = delta.LengthSquared();
            if (length > 0)
            {
                var rel = point - previous;
                float at = Math.Clamp(Vector2.Dot(rel, delta) / length, 0, 1);
                if ((rel - delta * at).LengthSquared() <= radius * radius) return true;
                float cross = delta.X * rel.Y - delta.Y * rel.X;
                if (previous.Y <= point.Y && vertex.Y > point.Y && cross > 0) winding++;
                if (previous.Y > point.Y && vertex.Y <= point.Y && cross < 0) winding--;
            }
            previous = vertex;
        }
        return winding != 0;
    }
}
