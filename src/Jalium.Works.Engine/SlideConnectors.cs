using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>The route of a connection shape in the connector's DrawingML frame.</summary>
public enum SlideConnectorKind
{
    Straight,
    Elbow,
    OffsetElbow
}

/// <summary>A point in the same coordinate space as a slide object, measured in points.</summary>
public readonly record struct SlideConnectorPoint(double X, double Y);

/// <summary>A connection to a shape in the same layer at a zero-based DrawingML site index.</summary>
public sealed record SlideConnectorAnchor(Guid ShapeId, int Site);

/// <summary>Editable endpoints and routing for a slide line. A free end uses the object's stored geometry.</summary>
public sealed record SlideConnector(SlideConnectorKind Kind, SlideConnectorAnchor? Start = null,
    SlideConnectorAnchor? End = null, int BendAdjustment = 50_000)
{
    public const int MaximumBendAdjustment = 1_000_000;

    internal bool IsValid => Enum.IsDefined(Kind) &&
        (Kind == SlideConnectorKind.OffsetElbow
            ? BendAdjustment is >= -MaximumBendAdjustment and <= MaximumBendAdjustment : BendAdjustment == 50_000) &&
        ValidAnchor(Start) && ValidAnchor(End);

    private static bool ValidAnchor(SlideConnectorAnchor? anchor) =>
        anchor is null || anchor.ShapeId != Guid.Empty && anchor.Site >= 0;
}

/// <summary>The shared geometry used for drawing, editing and exporting slide connections.</summary>
public static class SlideConnectorGeometry
{
    private static readonly double Diagonal = Math.Sqrt(.5) / 2;
    private static readonly ImmutableArray<SlideConnectorPoint> RectangleSites =
        [new(.5, 0), new(0, .5), new(.5, 1), new(1, .5)];
    private static readonly ImmutableArray<SlideConnectorPoint> EllipseSites =
    [
        new(.5, 0), new(.5 - Diagonal, .5 - Diagonal), new(0, .5), new(.5 - Diagonal, .5 + Diagonal),
        new(.5, 1), new(.5 + Diagonal, .5 + Diagonal), new(1, .5), new(.5 + Diagonal, .5 - Diagonal)
    ];

    /// <summary>Returns path vertices relative to the stored frame before reflection or rotation.</summary>
    public static ImmutableArray<SlideConnectorPoint> GetPath(SlideObject item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var bounds = item.Bounds;
        var end = new SlideConnectorPoint(bounds.Width, bounds.Height);
        if (item.Connector is { Kind: SlideConnectorKind.OffsetElbow } connector)
        {
            double middleX = bounds.Width * (connector.BendAdjustment / 100_000d);
            return [default, new(middleX, 0), new(middleX, bounds.Height), end];
        }
        return item.Connector is { Kind: SlideConnectorKind.Elbow }
            ? [default, new(bounds.Width, 0), end] : [default, end];
    }

    /// <summary>Returns the full path in the item's containing coordinate space.</summary>
    public static ImmutableArray<SlideConnectorPoint> GetTransformedPath(SlideObject item) =>
        GetPath(item).Select(point => Transform(item, point.X, point.Y)).ToImmutableArray();

    /// <summary>Returns both endpoints with frame offsets, reflection and rotation applied.</summary>
    public static (SlideConnectorPoint Start, SlideConnectorPoint End) GetEndpoints(SlideObject item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return (Transform(item, 0, 0), Transform(item, item.Bounds.Width, item.Bounds.Height));
    }

    /// <summary>Sets free endpoints or fallback positions with the routing axes aligned to their containing layer.</summary>
    public static SlideObject WithEndpoints(SlideObject item, SlideConnectorPoint start, SlideConnectorPoint end)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Kind != SlideObjectKind.Line || !double.IsFinite(start.X) || !double.IsFinite(start.Y) ||
            !double.IsFinite(end.X) || !double.IsFinite(end.Y))
            throw new ArgumentException("线条端点坐标无效。", nameof(item));
        return FrameFromEndpoints(item, start, end, 0);
    }

    /// <summary>Returns connection sites in native index order, with the object's transform applied.</summary>
    public static ImmutableArray<SlideConnectorPoint> GetConnectionSites(SlideObject item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Sites(item).Select(point => ToSite(item, point)).ToImmutableArray();
    }

    /// <summary>Finds a native site on a supported shape.</summary>
    public static bool TryConnectionSite(SlideObject item, int index, out SlideConnectorPoint point)
    {
        ArgumentNullException.ThrowIfNull(item);
        var sites = Sites(item);
        if ((uint)index < (uint)sites.Length)
        {
            point = ToSite(item, sites[index]);
            return true;
        }
        point = default;
        return false;
    }

    internal static ImmutableArray<Slide> Reconcile(ImmutableArray<Slide> slides, ImmutableArray<Slide> previous)
    {
        if (slides == previous || slides.IsDefaultOrEmpty) return slides;
        var prior = previous.ToDictionary(slide => slide.Id);
        ImmutableArray<Slide>.Builder? updates = null;
        for (int index = 0; index < slides.Length; index++)
        {
            var slide = slides[index] ?? throw new InvalidDataException("幻灯片结构无效。");
            var before = prior.GetValueOrDefault(slide.Id)?.Objects ?? [];
            var objects = ReconcileObjects(before, slide.Objects);
            if (objects != slide.Objects) (updates ??= slides.ToBuilder())[index] = slide with { Objects = objects };
        }
        return updates?.MoveToImmutable() ?? slides;
    }

    internal static Slide ReconcileSlide(Slide before, Slide after)
    {
        var objects = ReconcileObjects(before.Objects, after.Objects);
        return objects == after.Objects ? after : after with { Objects = objects };
    }

    internal static ImmutableArray<SlideObject> ReconcileObjects(ImmutableArray<SlideObject> before, ImmutableArray<SlideObject> after)
    {
        if (before == after || !SlideObjectTree.All(after).Any(item => item.Connector is not null)) return after;
        var previous = SlideObjectTree.All(before).ToDictionary(item => item.Id);
        return RewriteLayer(after, previous);
    }

    private static ImmutableArray<SlideObject> RewriteLayer(ImmutableArray<SlideObject> layer, Dictionary<Guid, SlideObject> previous)
    {
        var shapes = layer.Any(item => item.Connector is not null) ? IndexLayer(layer) : null;
        ImmutableArray<SlideObject>.Builder? updates = null;
        for (int index = 0; index < layer.Length; index++)
        {
            var original = layer[index];
            var item = original;
            if (item.Group is { } group)
            {
                var children = RewriteLayer(group.Children, previous);
                if (children != group.Children) item = item with { Group = group with { Children = children } };
            }
            if (item.Connector is { IsValid: true } connector && item.Kind == SlideObjectKind.Line)
            {
                var oldItem = previous.GetValueOrDefault(item.Id);
                var (fallbackStart, fallbackEnd) = GetEndpoints(item);
                var start = Resolve(connector.Start, oldItem?.Connector?.Start, out var startSite);
                var end = Resolve(connector.End, oldItem?.Connector?.End, out var endSite);
                if (start != connector.Start || end != connector.End)
                    item = item with { Connector = connector with { Start = start, End = end } };
                item = Reposition(item, Select(start, startSite, fallbackStart), Select(end, endSite, fallbackEnd));

                SlideConnectorAnchor? Resolve(SlideConnectorAnchor? anchor, SlideConnectorAnchor? old, out SlideConnectorPoint? site)
                {
                    site = null;
                    if (anchor is null) return null;
                    if (TryResolve(shapes!, anchor, out var position))
                    {
                        site = position;
                        return anchor;
                    }
                    // An existing attachment can be lost when its target is removed or moved into another layer.
                    // An explicit replacement must still pass validation.
                    return old == anchor ? null : anchor;
                }

                SlideConnectorPoint? Select(SlideConnectorAnchor? anchor, SlideConnectorPoint? site, SlideConnectorPoint fallback)
                {
                    if (anchor is null || site is null) return null;
                    if (oldItem is null || oldItem.Connector != original.Connector || oldItem.Bounds != original.Bounds ||
                        oldItem.Rotation != original.Rotation || oldItem.FlipHorizontal != original.FlipHorizontal ||
                        oldItem.FlipVertical != original.FlipVertical ||
                        !TryResolve(previous, anchor, out var priorSite) || !Close(priorSite, site.Value))
                        return site;
                    return fallback;
                }
            }
            if (!ReferenceEquals(item, original)) (updates ??= layer.ToBuilder())[index] = item;
        }
        return updates?.MoveToImmutable() ?? layer;
    }

    internal static void ValidateLayer(ImmutableArray<SlideObject> layer)
    {
        var shapes = layer.Any(item => item.Connector is not null) ? IndexLayer(layer) : null;
        foreach (var item in layer)
        {
            if (item.Group is { } group) ValidateLayer(group.Children);
            if (item.Connector is not { } connector) continue;
            if (item.Kind != SlideObjectKind.Line || !connector.IsValid || item.Text.Length != 0 ||
                connector.Start is { } start && !TryResolve(shapes!, start, out _) ||
                connector.End is { } end && !TryResolve(shapes!, end, out _))
                throw new InvalidDataException("连接线必须引用同一图层的有效形状连接点。");
        }
    }

    internal static SlideObject RemapAnchors(SlideObject item, IReadOnlyDictionary<Guid, Guid> ids)
    {
        if (item.Group is { Diagram: { } diagram } group)
            return item with { Group = group with { Diagram = diagram.Remap(ids) } };
        if (item.Connector is not { } connector) return item;
        var start = Map(connector.Start);
        var end = Map(connector.End);
        return start == connector.Start && end == connector.End ? item
            : item with { Connector = connector with { Start = start, End = end } };

        SlideConnectorAnchor? Map(SlideConnectorAnchor? anchor) =>
            anchor is not null && ids.TryGetValue(anchor.ShapeId, out Guid id) ? anchor with { ShapeId = id } : null;
    }

    internal static SlideObject Reposition(SlideObject item, SlideConnectorPoint? start, SlideConnectorPoint? end)
    {
        if (start is null && end is null) return item;
        var (previousStart, previousEnd) = GetEndpoints(item);
        var first = start ?? previousStart;
        var last = end ?? previousEnd;
        return Close(previousStart, first) && Close(previousEnd, last)
            ? item : FrameFromEndpoints(item, first, last, item.Rotation);
    }

    private static SlideObject FrameFromEndpoints(SlideObject item, SlideConnectorPoint start, SlideConnectorPoint end, double rotation)
    {
        var (dx, dy) = SlideObjectTree.Rotate(end.X - start.X, end.Y - start.Y, -rotation);
        double width = Math.Abs(dx), height = Math.Abs(dy);
        return item with
        {
            Bounds = new(start.X + (end.X - start.X - width) / 2, start.Y + (end.Y - start.Y - height) / 2, width, height),
            FlipHorizontal = dx < 0,
            FlipVertical = dy < 0,
            Rotation = rotation
        };
    }

    private static Dictionary<Guid, SlideObject> IndexLayer(ImmutableArray<SlideObject> layer)
    {
        var objects = new Dictionary<Guid, SlideObject>(layer.Length);
        foreach (var item in layer)
            if (!objects.TryAdd(item.Id, item)) throw new InvalidDataException("同一图层包含重复的对象标识。");
        return objects;
    }

    private static bool TryResolve(Dictionary<Guid, SlideObject> shapes, SlideConnectorAnchor anchor, out SlideConnectorPoint point)
    {
        if (shapes.TryGetValue(anchor.ShapeId, out var shape)) return TryConnectionSite(shape, anchor.Site, out point);
        point = default;
        return false;
    }

    private static bool Close(SlideConnectorPoint a, SlideConnectorPoint b) =>
        Math.Abs(a.X - b.X) <= 1e-8 && Math.Abs(a.Y - b.Y) <= 1e-8;

    private static ImmutableArray<SlideConnectorPoint> Sites(SlideObject item) => item.Kind switch
    {
        SlideObjectKind.Rectangle or SlideObjectKind.Text => RectangleSites,
        SlideObjectKind.Ellipse => EllipseSites,
        _ => []
    };

    private static SlideConnectorPoint ToSite(SlideObject item, SlideConnectorPoint point) =>
        Transform(item, item.Bounds.Width * point.X, item.Bounds.Height * point.Y);

    private static SlideConnectorPoint Transform(SlideObject item, double x, double y)
    {
        var bounds = item.Bounds;
        double halfWidth = bounds.Width / 2, halfHeight = bounds.Height / 2;
        var (dx, dy) = SlideObjectTree.Rotate((x - halfWidth) * (item.FlipHorizontal ? -1 : 1),
            (y - halfHeight) * (item.FlipVertical ? -1 : 1), item.Rotation);
        return new(bounds.X + halfWidth + dx, bounds.Y + halfHeight + dy);
    }
}
