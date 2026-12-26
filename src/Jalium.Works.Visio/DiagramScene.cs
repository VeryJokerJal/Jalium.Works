using System.Collections.Immutable;

namespace Jalium.Works.Visio;

public static partial class VisioSdk
{
    /// <summary>Projects a page for interactive display or print. The paths are derived and never replace user handles.</summary>
    public static DiagramScene GetScene(DiagramDocument document, Guid pageId, DiagramTarget target = DiagramTarget.Screen,
        CancellationToken token = default)
    {
        if (!Enum.IsDefined(target)) throw new ArgumentOutOfRangeException(nameof(target));
        Validate(document, token);
        return CreateScene(document, Page(document, pageId), target, token);
    }

    private static DiagramScene CreateScene(DiagramDocument document, DiagramPage page, DiagramTarget target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var layers = page.Layers.Where(layer => layer.Visible && (target != DiagramTarget.Print || layer.Printable))
            .Select(layer => layer.Id).ToHashSet();
        var masters = document.Masters.ToDictionary(master => master.Id);
        var figures = page.Shapes.Where(shape => layers.Contains(shape.LayerId))
            .OrderByDescending(shape => shape.IsContainer)
            .Select(shape => ApplyIndicator(Resolve(shape, masters[shape.MasterId]))).ToImmutableArray();
        var byId = figures.ToDictionary(figure => figure.Shape.Id);
        var routes = ImmutableArray.CreateBuilder<DiagramRoute>();
        var issues = ImmutableArray.CreateBuilder<DiagramIssue>();
        var router = new DiagramRouter(page, figures, token);
        var jumps = new DiagramCrossings();
        foreach (var connection in page.Connectors)
        {
            token.ThrowIfCancellationRequested();
            if (!layers.Contains(connection.LayerId) ||
                !byId.TryGetValue(connection.From.ShapeId, out var from) || !byId.TryGetValue(connection.To.ShapeId, out var to))
                continue;
            var points = router.Route(connection, from, to, out bool clear);
            if (!clear)
                issues.Add(new("ROUTE_OBSTRUCTED", connection.Id, "连线可能穿过形状，请移动形状或调整控制点。"));
            var crossings = jumps.Find(points, connection.Jump, token);
            routes.Add(new(connection, points, crossings, LabelPoint(points)));
        }
        if (jumps.Truncated)
            issues.Add(new("CROSSING_LIMIT", page.Id, "页面连线密度过高，部分跳线未显示。"));
        return new(document.Id, document.Revision, page, figures, routes.ToImmutable(), issues.ToImmutable());
    }

    private static DiagramFigure ApplyIndicator(DiagramFigure figure)
    {
        if (!TryIndicator(figure.Shape, out int band)) return figure;
        return band switch
        {
            < 0 => figure with { Fill = "#FDE9E5", Stroke = "#C66B5C", Ink = "#873F32" },
            > 0 => figure with { Fill = "#DDF4ED", Stroke = "#40967E", Ink = "#165948" },
            _ => figure with { Fill = "#FFF1D6", Stroke = "#C98524", Ink = "#774811" }
        };
    }

    internal static DiagramPage Page(DiagramDocument document, Guid pageId) =>
        document.Pages.FirstOrDefault(page => page.Id == pageId) ?? throw new ArgumentException("图示页不存在。", nameof(pageId));

    private static DiagramPoint LabelPoint(ImmutableArray<DiagramPoint> points)
    {
        var best = points[0];
        double score = 0;
        for (int i = 1; i < points.Length; i++)
        {
            var a = points[i - 1];
            var b = points[i];
            double rank = a.Distance(b) * (a.Y == b.Y ? 1.4 : 1);
            if (rank <= score) continue;
            best = new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            score = rank;
        }
        return best;
    }
}

internal sealed class DiagramCrossings
{
    // Query only perpendicular segments. Never count a shared anchor or elbow as a crossing.
    private readonly List<(double At, double Low, double High)> _horizontal = [], _vertical = [];
    private int _remaining = 4_000_000;
    internal bool Truncated => _remaining < 0;

    internal ImmutableArray<DiagramPoint> Find(ImmutableArray<DiagramPoint> points, bool enabled, CancellationToken token)
    {
        if (Truncated) return [];
        var crossings = ImmutableArray.CreateBuilder<DiagramPoint>();
        int rows = _horizontal.Count, columns = _vertical.Count;
        for (int i = 1; i < points.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var a = points[i - 1];
            var b = points[i];
            bool row = a.Y == b.Y;
            double at = row ? a.Y : a.X, start = row ? a.X : a.Y, end = row ? b.X : b.Y;
            double low = Math.Min(start, end), high = Math.Max(start, end);
            if (high - low <= 10) continue;
            (row ? _horizontal : _vertical).Add((at, low, high));
            if (!enabled) continue;
            var perpendicular = row ? _vertical : _horizontal;
            var hits = new List<double>();
            for (int j = 0; j < (row ? columns : rows); j++)
            {
                if (--_remaining < 0) return crossings.ToImmutable();
                var other = perpendicular[j];
                if (other.At > low + 5 && other.At < high - 5 && at > other.Low + 5 && at < other.High - 5)
                    hits.Add(other.At);
            }
            hits.Sort();
            if (start > end) hits.Reverse();
            double previous = double.NegativeInfinity;
            foreach (double x in hits)
            {
                if (Math.Abs(x - previous) < 10) continue;
                crossings.Add(row ? new(x, at) : new(at, x));
                previous = x;
            }
        }
        return crossings.ToImmutable();
    }
}
