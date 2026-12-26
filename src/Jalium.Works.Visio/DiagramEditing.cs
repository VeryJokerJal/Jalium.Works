using System.Collections.Immutable;

namespace Jalium.Works.Visio;

public enum DiagramAlignment { Left, Center, Right, Top, Middle, Bottom }

public static partial class VisioSdk
{
    /// <summary>Returns a checked draft at the current revision. Commit once with DiagramSession.ApplyAsync.</summary>
    public static DiagramDocument WithPage(DiagramDocument document, DiagramPage page)
    {
        var original = Page(document, page.Id);
        if (page == original) return document;
        var result = document with { Pages = document.Pages.Replace(original, page) };
        Validate(result);
        CheckLocks(document, result);
        return result;
    }

    public static DiagramDocument AddPage(DiagramDocument document, string name, DiagramTemplate template = DiagramTemplate.Blank)
    {
        var next = document with { Pages = document.Pages.Add(CreatePage(name, document.Masters, template)) };
        Validate(next);
        return next;
    }

    public static DiagramDocument WithMaster(DiagramDocument document, DiagramMaster master)
    {
        var old = document.Masters.FirstOrDefault(item => item.Id == master.Id);
        if (old == master) return document;
        var next = document with
        {
            Masters = old is null ? document.Masters.Add(master) : document.Masters.Replace(old, master)
        };
        Validate(next);
        CheckLocks(document, next);
        return next;
    }

    public static DiagramDocument WithLayer(DiagramDocument document, Guid pageId, DiagramLayer layer)
    {
        var page = Page(document, pageId);
        var old = page.Layers.FirstOrDefault(item => item.Id == layer.Id);
        if (old == layer) return document;
        return WithPage(document, page with { Layers = old is null ? page.Layers.Add(layer) : page.Layers.Replace(old, layer) });
    }

    public static DiagramDocument WithShape(DiagramDocument document, Guid pageId, DiagramShape shape)
    {
        var page = Page(document, pageId);
        var old = page.Shapes.FirstOrDefault(item => item.Id == shape.Id);
        if (old == shape) return document;
        if (old is not null && old.SheetId != 0 && shape.SheetId != old.SheetId)
            throw new InvalidOperationException("已分配的形状编号不能更改。");
        int last = page.LastSheetId;
        if (old is null)
        {
            if (!page.Shapes.IsEmpty) last = Math.Max(last, page.Shapes.Max(item => item.SheetId));
            if (shape.SheetId == 0) shape = shape with { SheetId = checked(last + 1) };
            else if (shape.SheetId <= last) throw new InvalidOperationException("请指定未使用的新编号，或使用零自动分配。");
        }
        return WithPage(document, page with
        {
            LastSheetId = Math.Max(last, shape.SheetId),
            Shapes = old is null ? page.Shapes.Add(shape) : page.Shapes.Replace(old, shape)
        });
    }

    public static DiagramDocument WithConnector(DiagramDocument document, Guid pageId, DiagramConnector connector)
    {
        var page = Page(document, pageId);
        var old = page.Connectors.FirstOrDefault(item => item.Id == connector.Id);
        if (old == connector) return document;
        return WithPage(document, page with
        {
            Connectors = old is null ? page.Connectors.Add(connector) : page.Connectors.Replace(old, connector)
        });
    }

    /// <summary>Deleting a node removes the connections incident to it, or fails as a whole if one of them is locked.</summary>
    public static DiagramDocument Remove(DiagramDocument document, Guid pageId, Guid elementId)
    {
        var page = Page(document, pageId);
        var shapes = page.Shapes.RemoveAll(item => item.Id == elementId);
        var edges = page.Connectors.RemoveAll(item => item.Id == elementId ||
            item.From.ShapeId == elementId || item.To.ShapeId == elementId);
        if (shapes.Length == page.Shapes.Length && edges.Length == page.Connectors.Length)
            throw new ArgumentException("待删除的形状或连线不存在。", nameof(elementId));
        // Keep discussions recoverable when the annotated shape or one of its connectors is removed.
        var retained = shapes.Select(s => s.Id).Concat(edges.Select(e => e.Id)).Append(page.Id).ToHashSet();
        var comments = page.Comments;
        if (comments.Any(c => !retained.Contains(c.TargetId)))
            comments = [.. comments.Select(c => retained.Contains(c.TargetId) ? c : c with { TargetId = page.Id })];
        return WithPage(document, page with { Shapes = shapes, Connectors = edges, Comments = comments });
    }

    public static DiagramDocument Move(DiagramDocument document, Guid pageId, Guid shapeId, DiagramPoint position,
        double snap = 0, bool keepInLane = true)
    {
        if (snap is not (>= 0 and <= 14400)) throw new ArgumentOutOfRangeException(nameof(snap));
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y)) throw new ArgumentOutOfRangeException(nameof(position));
        var page = Page(document, pageId);
        var shape = page.Shapes.FirstOrDefault(item => item.Id == shapeId)
            ?? throw new ArgumentException("待移动的形状不存在。", nameof(shapeId));
        var b = Resolve(shape, document.Masters.First(master => master.Id == shape.MasterId)).Bounds;
        var area = keepInLane && !shape.IsContainer ? LaneArea(document, page)(b) : new(0, 0, page.Width, page.Height);
        var next = MoveBounds(b, area, position, snap);
        return WithShape(document, pageId, shape with { X = next.X, Y = next.Y });
    }

    internal static DiagramBounds MoveBounds(DiagramBounds b, DiagramBounds area, DiagramPoint position, double snap)
    {
        double Snap(double coordinate) => snap == 0 ? coordinate : Math.Round(coordinate / snap, MidpointRounding.AwayFromZero) * snap;
        double x = Math.Clamp(Snap(position.X), area.X, Math.Max(area.X, area.Right - b.Width));
        double y = Math.Clamp(Snap(position.Y), area.Y, Math.Max(area.Y, area.Bottom - b.Height));
        return b with { X = x, Y = y };
    }

    /// <summary>Aligns all selected figures against the first selected figure, preserving lane membership.</summary>
    public static DiagramDocument Align(DiagramDocument document, Guid pageId, ImmutableArray<Guid> selection, DiagramAlignment alignment)
    {
        if (!Enum.IsDefined(alignment)) throw new ArgumentOutOfRangeException(nameof(alignment));
        var page = Page(document, pageId);
        if (selection.IsDefaultOrEmpty || selection.Length < 2 || selection.Length > page.Shapes.Length)
            throw new ArgumentException("请选择至少两个不同的形状。", nameof(selection));
        var ids = selection.ToHashSet();
        var selected = page.Shapes.Where(item => ids.Contains(item.Id)).ToDictionary(item => item.Id);
        if (selected.Count != selection.Length) throw new ArgumentException("选择包含重复或不存在的形状。", nameof(selection));
        var masters = document.Masters.ToDictionary(item => item.Id);
        var anchor = selected[selection[0]];
        var basis = Resolve(anchor, masters[anchor.MasterId]).Bounds;
        var area = LaneArea(document, page);
        var updated = page.Shapes.ToBuilder();
        bool changed = false;
        for (int i = 0; i < updated.Count; i++)
        {
            var item = updated[i];
            if (!ids.Contains(item.Id) || item == anchor) continue;
            var b = Resolve(item, masters[item.MasterId]).Bounds;
            var next = alignment switch
            {
                DiagramAlignment.Left => item with { X = basis.X },
                DiagramAlignment.Center => item with { X = basis.Center.X - b.Width / 2 },
                DiagramAlignment.Right => item with { X = basis.Right - b.Width },
                DiagramAlignment.Top => item with { Y = basis.Y },
                DiagramAlignment.Middle => item with { Y = basis.Center.Y - b.Height / 2 },
                _ => item with { Y = basis.Bottom - b.Height }
            };
            if (next == item) continue;
            if (!Contains(area(b), b with { X = next.X, Y = next.Y }))
                throw new InvalidOperationException("对齐会使形状超出页面或泳道。");
            updated[i] = next;
            changed = true;
        }
        return changed ? WithPage(document, page with { Shapes = updated.ToImmutable() }) : document;
    }

    internal static Func<DiagramBounds, DiagramBounds> LaneArea(DiagramDocument doc, DiagramPage page)
    {
        var full = new DiagramBounds(0, 0, page.Width, page.Height);
        if (page.Shapes.All(shape => !shape.IsContainer)) return _ => full;
        var masters = doc.Masters.ToDictionary(master => master.Id);
        var locked = page.Layers.Where(l => l.Locked).Select(l => l.Id).ToHashSet();
        var headers = page.Shapes.Where(s => !s.IsContainer && locked.Contains(s.LayerId))
            .Select(shape => Resolve(shape, masters[shape.MasterId]).Bounds).ToArray();
        var regions = page.Shapes.Where(s => s.IsContainer)
            .Select(shape => Resolve(shape, masters[shape.MasterId]).Bounds)
            .OrderBy(b => b.Width * b.Height).Select(b => LaneInterior(b, headers)).ToArray();
        return bounds => regions.FirstOrDefault(region => Contains(region, bounds), full);
    }

    private static DiagramBounds LaneInterior(DiagramBounds region, IEnumerable<DiagramBounds> headers)
    {
        foreach (var header in headers)
            if (Contains(region, header) && header.X == region.X && header.Height == region.Height)
                region = region with { X = header.Right, Width = region.Width - header.Width };
        return region;
    }

    private static bool Contains(DiagramBounds outer, DiagramBounds inner) =>
        inner.X >= outer.X && inner.Y >= outer.Y && inner.Right <= outer.Right && inner.Bottom <= outer.Bottom;
}
