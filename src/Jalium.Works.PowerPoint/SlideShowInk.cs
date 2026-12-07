using System.Collections.Immutable;

namespace Jalium.Works.PowerPoint;

internal readonly record struct SlideShowInkPoint(double X, double Y)
{
    internal double DistanceSquared(SlideShowInkPoint other) =>
        (X - other.X) * (X - other.X) + (Y - other.Y) * (Y - other.Y);
}

internal sealed record SlideShowInkStroke(ImmutableArray<SlideShowInkPoint> Points, double Width);

/// <summary>Transient marks in slide coordinates for one presentation session.</summary>
internal sealed class SlideShowInk
{
    private readonly Dictionary<Guid, List<SlideShowInkStroke>> _slides = [];
    private readonly List<SlideShowInkPoint> _draft = [];
    private Guid _slide;

    internal Guid Slide => _slide;
    internal IReadOnlyList<SlideShowInkStroke> Strokes => _slides.TryGetValue(_slide, out var strokes) ? strokes : [];
    internal IReadOnlyList<SlideShowInkPoint> Draft => _draft;
    internal double DraftWidth { get; private set; }

    internal void Visit(Guid slide)
    {
        if (_slide == slide) return;
        Finish();
        _slide = slide;
    }

    internal void Begin(SlideShowInkPoint point, double width)
    {
        Finish();
        DraftWidth = width;
        _draft.Add(point);
    }

    internal bool Append(SlideShowInkPoint point, double minimumDistance)
    {
        if (_draft.Count == 0 || _draft[^1].DistanceSquared(point) <= minimumDistance * minimumDistance) return false;
        _draft.Add(point);
        return true;
    }

    internal bool Finish()
    {
        if (_draft.Count == 0) return false;
        if (!_slides.TryGetValue(_slide, out var strokes))
            _slides.Add(_slide, strokes = []);
        strokes.Add(new(_draft.ToImmutableArray(), DraftWidth));
        _draft.Clear();
        return true;
    }

    internal bool RemoveLast()
    {
        if (_draft.Count != 0)
        {
            _draft.Clear();
            return true;
        }
        if (!_slides.TryGetValue(_slide, out var strokes)) return false;
        strokes.RemoveAt(strokes.Count - 1);
        if (strokes.Count == 0) _slides.Remove(_slide);
        return true;
    }

    internal bool Clear()
    {
        bool changed = _draft.Count != 0;
        _draft.Clear();
        return _slides.Remove(_slide) || changed;
    }

    internal bool Erase(SlideShowInkPoint from, SlideShowInkPoint to, double radius)
    {
        if (!_slides.TryGetValue(_slide, out var strokes)) return false;
        int removed = strokes.RemoveAll(stroke => Intersects(stroke, from, to, radius + stroke.Width / 2));
        if (strokes.Count == 0) _slides.Remove(_slide);
        return removed != 0;
    }

    private static bool Intersects(SlideShowInkStroke stroke, SlideShowInkPoint from, SlideShowInkPoint to, double radius)
    {
        double limit = radius * radius;
        var previous = stroke.Points[0];
        if (DistanceToSegment(previous, from, to) <= limit) return true;

        foreach (var point in stroke.Points.AsSpan()[1..])
        {
            if (DistanceToSegment(point, from, to) <= limit ||
                DistanceToSegment(from, previous, point) <= limit ||
                DistanceToSegment(to, previous, point) <= limit ||
                OppositeSides(from, to, previous, point) && OppositeSides(previous, point, from, to))
                return true;
            previous = point;
        }
        return false;
    }

    private static double DistanceToSegment(SlideShowInkPoint point, SlideShowInkPoint start, SlideShowInkPoint end)
    {
        double x = end.X - start.X, y = end.Y - start.Y;
        double length = x * x + y * y;
        double fraction = length == 0 ? 0 : Math.Clamp(((point.X - start.X) * x + (point.Y - start.Y) * y) / length, 0, 1);
        return point.DistanceSquared(new(start.X + x * fraction, start.Y + y * fraction));
    }

    private static bool OppositeSides(SlideShowInkPoint start, SlideShowInkPoint end, SlideShowInkPoint a, SlideShowInkPoint b)
    {
        double x = end.X - start.X, y = end.Y - start.Y;
        double first = x * (a.Y - start.Y) - y * (a.X - start.X);
        double second = x * (b.Y - start.Y) - y * (b.X - start.X);
        return first < 0 && second > 0 || first > 0 && second < 0;
    }
}
