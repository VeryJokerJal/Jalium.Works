using System.Collections.Immutable;

namespace Jalium.Works.Visio;

/// <summary>Orthogonal visibility graph over the obstacle edges encountered on the current path.</summary>
internal sealed class DiagramRouter(DiagramPage page, ImmutableArray<DiagramFigure> figures, CancellationToken token)
{
    private const double Clearance = 6;
    private readonly (Guid Id, DiagramBounds Bounds)[] _obstacles = figures.Where(f => !f.Shape.IsContainer)
        .Select(f => (f.Shape.Id, f.Bounds.Expand(Clearance))).ToArray();
    // Bound pathological, dense files across the entire page, including all user-specified waypoints.
    private int _probes = 64_000_000, _states = 300_000;

    internal ImmutableArray<DiagramPoint> Route(DiagramConnector edge, DiagramFigure from, DiagramFigure to, out bool clear)
    {
        var handles = edge.Waypoints;
        var first = Side(edge.From.Port, from, handles.IsEmpty ? to.Bounds.Center : handles[0]);
        var last = Side(edge.To.Port, to, handles.IsEmpty ? from.Bounds.Center : handles[^1]);
        var a = from.Port(first);
        var b = to.Port(last);
        var start = Departure(from, first);
        var end = Departure(to, last);
        var points = new List<DiagramPoint> { a };
        bool success = start != a && end != b && Free(a, start, from.Shape.Id) && Free(end, b, to.Shape.Id);
        Add(start);
        foreach (var p in handles) Connect(p);
        Connect(end);
        Add(b);
        clear = success && points.Count >= 2;
        return [.. points];

        void Add(DiagramPoint p)
        {
            if (points[^1] == p) return;
            while (points.Count >= 2)
            {
                var u = points[^2];
                var v = points[^1];
                if (!(u.X == v.X && v.X == p.X && (v.Y - u.Y) * (p.Y - v.Y) >= 0 ||
                      u.Y == v.Y && v.Y == p.Y && (v.X - u.X) * (p.X - v.X) >= 0)) break;
                points.RemoveAt(points.Count - 1);
            }
            points.Add(p);
        }

        void Connect(DiagramPoint target)
        {
            var source = points[^1];
            if (source == target) return;
            var path = Find(source, target, handles.IsEmpty ? first : DiagramPort.Auto, handles.IsEmpty ? last : DiagramPort.Auto);
            if (path is null)
            {
                success = false;
                Add(new(target.X, source.Y));
                Add(target);
                return;
            }
            foreach (var point in path) Add(point);
        }
    }

    private static DiagramPort Side(DiagramPort port, DiagramFigure figure, DiagramPoint other)
    {
        if (port != DiagramPort.Auto) return port;
        var b = figure.Bounds;
        double dx = other.X - b.Center.X, dy = other.Y - b.Center.Y;
        return Math.Abs(dx) * b.Height >= Math.Abs(dy) * b.Width
            ? dx > 0 ? DiagramPort.Right : DiagramPort.Left
            : dy > 0 ? DiagramPort.Bottom : DiagramPort.Top;
    }

    private DiagramPoint Departure(DiagramFigure figure, DiagramPort side)
    {
        var port = figure.Port(side);
        var b = figure.Bounds.Expand(Clearance);
        return side switch
        {
            DiagramPort.Left => port with { X = Math.Max(b.X, 0) },
            DiagramPort.Right => port with { X = Math.Min(b.Right, page.Width) },
            DiagramPort.Top => port with { Y = Math.Max(b.Y, 0) },
            _ => port with { Y = Math.Min(b.Bottom, page.Height) }
        };
    }

    private static bool Blocked(DiagramPoint a, DiagramPoint b, DiagramBounds box) =>
        a.Y == b.Y
            ? a.Y > box.Y && a.Y < box.Bottom && Math.Max(a.X, b.X) > box.X && Math.Min(a.X, b.X) < box.Right
            : a.X > box.X && a.X < box.Right && Math.Max(a.Y, b.Y) > box.Y && Math.Min(a.Y, b.Y) < box.Bottom;

    private bool Free(DiagramPoint a, DiagramPoint b, Guid except)
    {
        if ((_probes -= _obstacles.Length) < 0) return false;
        foreach (var item in _obstacles)
            if (item.Id != except && Blocked(a, b, item.Bounds)) return false;
        return true;
    }

    private List<DiagramPoint>? Find(DiagramPoint a, DiagramPoint b, DiagramPort first, DiagramPort last)
    {
        token.ThrowIfCancellationRequested();
        if (_probes <= 0) return null;
        bool vertical = first is DiagramPort.Top or DiagramPort.Bottom;
        if (a.X != b.X && a.Y != b.Y && first != DiagramPort.Auto &&
            vertical == (last is DiagramPort.Top or DiagramPort.Bottom))
        {
            // Center the shared channel when two parallel ports are offset.
            var mid = new DiagramPoint((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            var near = vertical ? a with { Y = mid.Y } : a with { X = mid.X };
            var far = vertical ? b with { Y = mid.Y } : b with { X = mid.X };
            if (Free(a, near, default) && Free(near, far, default) && Free(far, b, default))
                return [near, far, b];
        }
        var corner = vertical ? new DiagramPoint(a.X, b.Y) : new DiagramPoint(b.X, a.Y);
        if (Free(a, corner, default) && Free(corner, b, default)) return [corner, b];
        var other = vertical ? new DiagramPoint(b.X, a.Y) : new DiagramPoint(a.X, b.Y);
        if (Free(a, other, default) && Free(other, b, default)) return [other, b];

        var obstacles = new HashSet<DiagramBounds>();
        List<DiagramPoint> trial = [corner, b];
        while (_states > 0 && _probes > 0)
        {
            int before = obstacles.Count;
            var start = a;
            foreach (var finish in trial)
            {
                if ((_probes -= _obstacles.Length) < 0) return null;
                foreach (var obstacle in _obstacles)
                {
                    var box = obstacle.Bounds;
                    if (!Blocked(start, finish, box)) continue;
                    if (box.Inside(a) || box.Inside(b)) return null;
                    obstacles.Add(box);
                    if (obstacles.Count > 48) return null;
                }
                start = finish;
            }
            if (before == obstacles.Count) return trial;
            var path = Search(a, b, obstacles);
            if (path is null) return null;
            trial = path;
        }
        return null;
    }

    private List<DiagramPoint>? Search(DiagramPoint source, DiagramPoint target, HashSet<DiagramBounds> obstacles)
    {
        var xs = new SortedSet<double> { source.X, target.X };
        var ys = new SortedSet<double> { source.Y, target.Y };
        foreach (var b in obstacles)
        {
            if (b.X >= 0) xs.Add(b.X);
            if (b.Right <= page.Width) xs.Add(b.Right);
            if (b.Y >= 0) ys.Add(b.Y);
            if (b.Bottom <= page.Height) ys.Add(b.Bottom);
        }
        double[] x = [.. xs], y = [.. ys];
        var start = new State(Array.BinarySearch(x, source.X), Array.BinarySearch(y, source.Y), 0);
        var queue = new PriorityQueue<State, (double Estimate, int Order)>();
        var best = new Dictionary<State, (double Cost, State Previous)> { [start] = (0, default) };
        int order = 0;
        queue.Enqueue(start, (source.Distance(target), order++));
        while (queue.TryDequeue(out var state, out var priority))
        {
            if (--_states < 0 || _probes <= 0) return null;
            if (_states % 64 == 0) token.ThrowIfCancellationRequested();
            var point = Point(state);
            double cost = best[state].Cost;
            if (priority.Estimate > cost + point.Distance(target)) continue;
            if (point == target)
            {
                var result = new List<DiagramPoint>();
                // Reconstruct actual corners. A state records the axis on which it was entered.
                int nextAxis = 0;
                for (var item = state; item != start; item = best[item].Previous)
                {
                    if (item.Axis != nextAxis) result.Add(Point(item));
                    nextAxis = item.Axis;
                }
                result.Reverse();
                return result;
            }
            Visit(state.X - 1, state.Y, 1);
            Visit(state.X + 1, state.Y, 1);
            Visit(state.X, state.Y - 1, 2);
            Visit(state.X, state.Y + 1, 2);

            void Visit(int column, int row, int axis)
            {
                if ((uint)column >= (uint)x.Length || (uint)row >= (uint)y.Length) return;
                var item = new State(column, row, axis);
                var next = Point(item);
                double score = cost + point.Distance(next) + (state.Axis != 0 && state.Axis != axis ? 16 : 0);
                if (best.TryGetValue(item, out var old) && old.Cost <= score) return;
                _probes -= obstacles.Count;
                foreach (var box in obstacles)
                    if (Blocked(point, next, box)) return;
                best[item] = (score, state);
                queue.Enqueue(item, (score + next.Distance(target), order++));
            }
        }
        return null;
        DiagramPoint Point(State point) => new(x[point.X], y[point.Y]);
    }

    private readonly record struct State(int X, int Y, int Axis);
}
