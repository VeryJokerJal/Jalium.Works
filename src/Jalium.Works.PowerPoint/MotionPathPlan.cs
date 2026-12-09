using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

/// <summary>Samples a path by distance so successive segments can have different lengths without changing the speed.</summary>
internal sealed class MotionPathPlan
{
    private readonly (double Distance, SlideMotionPoint Point)[] _samples;

    internal MotionPathPlan(SlideMotionPath path, double width, double height)
    {
        var previous = ToPoints(path.Start);
        var samples = new List<(double, SlideMotionPoint)> { (0, previous) };
        double distance = 0;
        foreach (var segment in path.Segments)
        {
            var end = ToPoints(segment.End);
            if (segment.Control1 is { } first && segment.Control2 is { } second)
            {
                var origin = previous;
                var c1 = ToPoints(first);
                var c2 = ToPoints(second);
                const int subdivisions = 24;
                for (int i = 1; i < subdivisions; i++)
                    Add(Cubic(origin, c1, c2, end, (double)i / subdivisions));
            }
            Add(end);
        }
        if (path.Closed) Add(ToPoints(path.Start));
        _samples = samples.ToArray();

        SlideMotionPoint ToPoints(SlideMotionPoint point) => new(point.X * width, point.Y * height);
        void Add(SlideMotionPoint point)
        {
            double x = point.X - previous.X, y = point.Y - previous.Y;
            distance += Math.Sqrt(x * x + y * y);
            samples.Add((distance, point));
            previous = point;
        }
    }

    internal SlideMotionPoint At(double progress)
    {
        if (progress <= 0) return _samples[0].Point;
        if (progress >= 1) return _samples[^1].Point;
        double distance = _samples[^1].Distance * progress;
        int low = 0, high = _samples.Length - 1;
        while (low + 1 < high)
        {
            int middle = low + (high - low) / 2;
            if (_samples[middle].Distance < distance) low = middle;
            else high = middle;
        }
        var start = _samples[low];
        var end = _samples[high];
        double fraction = end.Distance == start.Distance ? 1 : (distance - start.Distance) / (end.Distance - start.Distance);
        return new(start.Point.X + (end.Point.X - start.Point.X) * fraction, start.Point.Y + (end.Point.Y - start.Point.Y) * fraction);
    }

    private static SlideMotionPoint Cubic(SlideMotionPoint start, SlideMotionPoint first, SlideMotionPoint second, SlideMotionPoint end, double t)
    {
        double u = 1 - t;
        double a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
        return new(start.X * a + first.X * b + second.X * c + end.X * d, start.Y * a + first.Y * b + second.Y * c + end.Y * d);
    }
}
