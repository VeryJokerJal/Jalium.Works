using System.Collections.Immutable;

namespace Jalium.Works.Visio;

public sealed record DiagramLayoutPlan(DiagramDocument Draft, ImmutableArray<DiagramIssue> Issues)
{
    public bool CanApply => Issues.IsEmpty;
}

public static partial class VisioSdk
{
    /// <summary>Checks visible objects. Issues use stable object IDs and can be selected in an editor.</summary>
    public static ImmutableArray<DiagramIssue> Inspect(DiagramDocument document, Guid pageId, CancellationToken token = default)
    {
        var scene = GetScene(document, pageId, token: token);
        var issues = scene.Issues.ToBuilder();
        var members = scene.Figures.Select(f => f.Shape.Id).ToHashSet();
        issues.AddRange(Calculate(document, token).Issues.Where(issue => members.Contains(issue.TargetId)));
        foreach (var f in scene.Figures)
        {
            if (f.Shape.Indicator is not null && !TryIndicator(f.Shape, out _))
                issues.Add(new("DATA_INDICATOR", f.Shape.Id, "数据图形的字段缺失或不是数值，已使用原配色。"));
            foreach (var field in f.Shape.Fields)
                if (field.Link is { Status: not DiagramLinkStatus.Current } link)
                    issues.Add(LinkProblem(f.Shape.Id, field.Name, link.Status));
        }
        foreach (var artwork in DiagramArtwork.Build(scene, token))
            if (artwork.Labels.Any(label => label.Truncated))
                issues.Add(new("LABEL_CLIPPED", artwork.Id, "显示文字超出可用空间，请缩短文字或扩大形状。"));
        var connected = new HashSet<Guid>();
        var pairs = new HashSet<(DiagramEndpoint, DiagramEndpoint)>();
        foreach (var route in scene.Routes)
        {
            var edge = route.Connector;
            connected.Add(edge.From.ShapeId);
            connected.Add(edge.To.ShapeId);
            if (!pairs.Add((edge.From, edge.To)))
                issues.Add(new("DUPLICATE_CONNECTION", edge.Id, "这两个连接点之间已有同向连线。"));
        }
        var figures = scene.Figures.Where(f => !f.Shape.IsContainer).ToArray();
        var locked = scene.Page.Layers.Where(l => l.Locked).Select(l => l.Id).ToHashSet();
        for (int i = 0; i < figures.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var f = figures[i];
            if (connected.Count > 0 && !connected.Contains(f.Shape.Id) && !locked.Contains(f.Shape.LayerId))
                issues.Add(new("DISCONNECTED", f.Shape.Id, "此形状没有可见的连线。"));
            for (int j = 0; j < i; j++)
                if (f.Bounds.Intersects(figures[j].Bounds))
                {
                    issues.Add(new("OVERLAP", f.Shape.Id, "此形状与其他形状重叠。"));
                    break;
                }
        }
        return issues.ToImmutable();
    }

    /// <summary>Builds a reversible hierarchy. A cycle, fixed obstacle or undersized lane leaves every node in place.</summary>
    public static DiagramLayoutPlan PlanLayout(DiagramDocument document, Guid pageId,
        DiagramOrientation orientation = DiagramOrientation.LeftToRight, CancellationToken token = default)
    {
        if (!Enum.IsDefined(orientation)) throw new ArgumentOutOfRangeException(nameof(orientation));
        var scene = GetScene(document, pageId, token: token);
        var page = scene.Page;
        var locked = page.Layers.Where(layer => layer.Locked).Select(layer => layer.Id).ToHashSet();
        var items = scene.Figures.Where(f => !f.Shape.IsContainer && !locked.Contains(f.Shape.LayerId)).ToArray();
        if (items.Length == 0) return new(document, []);
        var fixedItems = scene.Figures.Where(f => !f.Shape.IsContainer && locked.Contains(f.Shape.LayerId)).ToArray();
        var rank = items.ToDictionary(item => item.Shape.Id, _ => 0);
        var degree = new Dictionary<Guid, int>(rank);
        var links = items.ToDictionary(item => item.Shape.Id, _ => new List<Guid>());
        foreach (var path in scene.Routes)
        {
            var source = path.Connector.From.ShapeId;
            var target = path.Connector.To.ShapeId;
            if (!links.TryGetValue(source, out var edges) || !rank.ContainsKey(target)) continue;
            edges.Add(target);
            degree[target]++;
        }
        var ready = new Queue<Guid>(items.Where(f => degree[f.Shape.Id] == 0).Select(f => f.Shape.Id));
        while (ready.TryDequeue(out var id))
        {
            token.ThrowIfCancellationRequested();
            foreach (var target in links[id])
            {
                rank[target] = Math.Max(rank[target], rank[id] + 1);
                if (--degree[target] == 0) ready.Enqueue(target);
            }
        }
        if (degree.Any(item => item.Value != 0))
        {
            // Follow incoming edges until we re-enter the actual cycle, skipping any downstream tails.
            var parent = new Dictionary<Guid, Guid>();
            foreach (var (id, targets) in links)
                if (degree[id] > 0)
                    foreach (var node in targets) parent.TryAdd(node, id);
            var current = degree.First(item => item.Value != 0).Key;
            var seen = new HashSet<Guid>();
            while (seen.Add(current)) current = parent[current];
            return Error("LAYOUT_CYCLE", current, "此形状位于有向循环中，请调整连线后再应用层次布局。");
        }

        bool horizontal = orientation == DiagramOrientation.LeftToRight;
        var laneRegions = scene.Figures.Where(item => item.Shape.IsContainer)
            .OrderBy(item => item.Bounds.Width * item.Bounds.Height).ToArray();
        var whole = new DiagramBounds(0, 0, page.Width, page.Height);
        var positions = new Dictionary<Guid, DiagramBounds>();
        foreach (var group in items.GroupBy(f => laneRegions.FirstOrDefault(lane => Contains(lane.Bounds, f.Bounds))?.Bounds ?? whole))
        {
            token.ThrowIfCancellationRequested();
            var region = LaneInterior(group.Key, fixedItems.Select(f => f.Bounds));
            var levels = group.GroupBy(item => rank[item.Shape.Id]).OrderBy(level => level.Key).ToArray();
            double major = horizontal ? region.Width : region.Height;
            double minor = horizontal ? region.Height : region.Width;
            double needed = levels.Sum(level => level.Max(Major));
            if (needed + Gap * (levels.Length + 1) > major)
                return Error("LAYOUT_SIZE", group.First().Shape.Id, "页面或泳道放不下全部层级，请扩展绘图区或更改方向。");
            double spacing = Math.Min(68, (major - needed) / (levels.Length + 1));
            double u = (major - needed - spacing * (levels.Length - 1)) / 2;
            foreach (var level in levels)
            {
                double span = level.Max(Major);
                double depth = level.Sum(Minor);
                int count = level.Count();
                if (depth + Gap * (count + 1) > minor)
                    return Error("LAYOUT_SIZE", level.First().Shape.Id, "同一层级的形状过多，请扩展绘图区或更改方向。");
                double step = Math.Min(48, (minor - depth) / (count + 1));
                double v = (minor - depth - step * (count - 1)) / 2;
                foreach (var item in level)
                {
                    double centered = u + (span - Major(item)) / 2;
                    var b = item.Bounds with
                    {
                        X = region.X + (horizontal ? centered : v),
                        Y = region.Y + (horizontal ? v : centered)
                    };
                    if (fixedItems.Any(o => b.Intersects(o.Bounds)) || positions.Values.Any(b.Intersects))
                        return Error("LAYOUT_OBSTACLE", item.Shape.Id, "此位置被固定形状或其他泳道占用。");
                    positions.Add(item.Shape.Id, b);
                    v += Minor(item) + step;
                }
                u += span + spacing;
            }
        }
        var shapes = page.Shapes.Select(shape => positions.TryGetValue(shape.Id, out var p)
            ? shape with { X = p.X, Y = p.Y } : shape).ToImmutableArray();
        if (page.Shapes.SequenceEqual(shapes)) return new(document, []);
        return new(WithPage(document, page with { Shapes = shapes }), []);

        DiagramLayoutPlan Error(string code, Guid id, string message) => new(document, [new(code, id, message)]);
        double Major(DiagramFigure f) => horizontal ? f.Bounds.Width : f.Bounds.Height;
        double Minor(DiagramFigure f) => horizontal ? f.Bounds.Height : f.Bounds.Width;
    }

    private const double Gap = 16;
}
