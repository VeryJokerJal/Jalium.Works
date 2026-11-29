using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal static class FixedPageShapes
{
    internal static FixedPathSegment[] Rectangle(FixedPageRect bounds) =>
    [
        new(FixedPathVerb.Move, new(bounds.Left, bounds.Top)), new(FixedPathVerb.Line, new(bounds.Right, bounds.Top)),
        new(FixedPathVerb.Line, new(bounds.Right, bounds.Bottom)), new(FixedPathVerb.Line, new(bounds.Left, bounds.Bottom)),
        new(FixedPathVerb.Close, new(bounds.Left, bounds.Top))
    ];

    internal static FixedPathSegment[] RoundedRectangle(FixedPageRect bounds, float rx, float ry)
    {
        rx = Math.Min(rx, bounds.Width / 2);
        ry = Math.Min(ry, bounds.Height / 2);
        if (rx <= 0 || ry <= 0) return Rectangle(bounds);
        const float kappa = .55228475f;
        float left = bounds.Left, right = bounds.Right, top = bounds.Top, bottom = bounds.Bottom;
        float dx = rx * (1 - kappa), dy = ry * (1 - kappa);
        return
        [
            new(FixedPathVerb.Move, new(left + rx, top)), new(FixedPathVerb.Line, new(right - rx, top)),
            new(FixedPathVerb.Cubic, new(right, top + ry), new(right - dx, top), new(right, top + dy)),
            new(FixedPathVerb.Line, new(right, bottom - ry)),
            new(FixedPathVerb.Cubic, new(right - rx, bottom), new(right, bottom - dy), new(right - dx, bottom)),
            new(FixedPathVerb.Line, new(left + rx, bottom)),
            new(FixedPathVerb.Cubic, new(left, bottom - ry), new(left + dx, bottom), new(left, bottom - dy)),
            new(FixedPathVerb.Line, new(left, top + ry)),
            new(FixedPathVerb.Cubic, new(left + rx, top), new(left, top + dy), new(left + dx, top)),
            new(FixedPathVerb.Close, new(left + rx, top))
        ];
    }

    internal static FixedPathSegment[] DashedRectangle(FixedPageRect bounds, float dash, float gap)
    {
        ReadOnlySpan<Vector2> corners =
        [
            new(bounds.Left, bounds.Top), new(bounds.Right, bounds.Top), new(bounds.Right, bounds.Bottom),
            new(bounds.Left, bounds.Bottom), new(bounds.Left, bounds.Top)
        ];
        var segments = new List<FixedPathSegment>();
        bool drawing = true, continues = false;
        double remaining = dash;
        for (int edge = 0; edge < 4; edge++)
        {
            var origin = corners[edge];
            var delta = corners[edge + 1] - origin;
            double length = delta.Length();
            for (double at = 0; at < length;)
            {
                double next = Math.Min(at + remaining, length);
                if (drawing)
                {
                    if (!continues) segments.Add(new(FixedPathVerb.Move, origin + delta * (float)(at / length)));
                    segments.Add(new(FixedPathVerb.Line, origin + delta * (float)(next / length)));
                    continues = true;
                }
                remaining -= next - at;
                at = next;
                if (remaining > 1e-7) continue;
                drawing = !drawing;
                continues = false;
                remaining = drawing ? dash : gap;
            }
        }
        return [.. segments];
    }
}
