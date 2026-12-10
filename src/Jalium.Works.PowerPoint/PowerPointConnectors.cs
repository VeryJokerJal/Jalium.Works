using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Creates a connector in the slide or the specified group's immediate layer. Anchors override free endpoints.</summary>
    public static Guid CreateConnector(WorksSession session, Guid slideId, SlideConnectorPoint start, SlideConnectorPoint end,
        SlideConnector connector, Guid? parentGroupId = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(connector);
        var snapshot = session.GetSnapshot(expectedRevision);
        var (deck, slide) = SlideObjectTree.RequireSlide(snapshot.Document, slideId);
        Guid id = Guid.NewGuid();
        var updated = SlideConnectorEditing.Add(slide, id, start, end, connector, parentGroupId);
        ApplyConnectorEdit(session, snapshot, deck, slide, updated);
        return id;
    }

    /// <summary>Repositions a connector's endpoints in its immediate layer. Null anchors leave the endpoint free.</summary>
    public static EditResult SetConnectorEndpoints(WorksSession session, Guid slideId, Guid connectorId,
        SlideConnectorPoint start, SlideConnectorPoint end, SlideConnectorAnchor? startAnchor = null,
        SlideConnectorAnchor? endAnchor = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var (deck, slide) = SlideObjectTree.RequireSlide(snapshot.Document, slideId);
        return ApplyConnectorEdit(session, snapshot, deck, slide,
            SlideConnectorEditing.Update(slide, connectorId, start, end, startAnchor, endAnchor));
    }

    /// <summary>Reads a connector and its geometry in the coordinate system of its immediate layer.</summary>
    public static SlideObject GetConnector(WorksSession session, Guid slideId, Guid connectorId, long? revision = null)
    {
        var (_, slide) = SlideObjectTree.RequireSlide(GetDocument(session, revision), slideId);
        return SlideConnectorEditing.RequireConnector(slide, connectorId).Source;
    }

    private static EditResult ApplyConnectorEdit(WorksSession session, DocumentSnapshot snapshot, PresentationDocument deck,
        Slide slide, Slide updated) => session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(),
            "powerpoint.connectors", [new SetSlides(deck.Slides.Replace(slide, updated))]));
}

internal static class SlideConnectorEditing
{
    internal static SlideObjectLocation RequireConnector(Slide slide, Guid id) =>
        SlideObjectTree.Find(slide.Objects, id) is { Source.Connector: not null } location ? location :
            throw new ArgumentException("找不到此幻灯片上的连接线。", nameof(id));

    internal static Slide Add(Slide slide, Guid id, SlideConnectorPoint start, SlideConnectorPoint end, SlideConnector connector,
        Guid? parentGroupId)
    {
        var layer = slide.Objects;
        if (parentGroupId is { } parentId)
        {
            if (SlideObjectTree.Find(slide.Objects, parentId) is not { IsVisible: true, Source.Group: { } group })
                throw new ArgumentException("请选择当前幻灯片中可见的组合。", nameof(parentGroupId));
            layer = group.Children;
        }
        var item = new SlideObject(id, SlideObjectKind.Line, new(0, 0, 1, 1)) { Name = "连接线" };
        var added = Place(item, layer, start, end, connector);
        return slide with
        {
            Objects = parentGroupId is { } groupId
                ? SlideObjectTree.Map(slide.Objects, shape => shape.Id == groupId && shape.Group is { } group
                    ? shape with { Group = group with { Children = layer.Add(added) } } : shape)
                : layer.Add(added)
        };
    }

    internal static Slide Update(Slide slide, Guid id, SlideConnectorPoint start, SlideConnectorPoint end,
        SlideConnectorAnchor? startAnchor, SlideConnectorAnchor? endAnchor)
    {
        var location = RequireConnector(slide, id);
        if (!location.IsVisible) throw new ArgumentException("请选择可见的连接线。", nameof(id));
        var shape = location.Source;
        var updated = Place(shape, location.Layer, start, end, shape.Connector! with { Start = startAnchor, End = endAnchor });
        return updated == shape ? slide :
            slide with { Objects = SlideObjectTree.ReplaceLayer(slide.Objects, location, location.Layer.SetItem(location.Index, updated)) };
    }

    private static SlideObject Place(SlideObject shape, ImmutableArray<SlideObject> layer,
        SlideConnectorPoint start, SlideConnectorPoint end, SlideConnector connector)
    {
        if (!connector.IsValid) throw new ArgumentOutOfRangeException(nameof(connector), "连接线路径类型或连接点无效。");
        start = Resolve(start, connector.Start, shape.Connector?.Start);
        end = Resolve(end, connector.End, shape.Connector?.End);
        if (start == end)
            throw new ArgumentException("连接线的两个端点需要位于不同位置。", nameof(end));
        var placed = SlideConnectorGeometry.WithEndpoints(shape with { Connector = connector }, start, end);
        if (!SlideObjectTree.ValidFrame(placed.Bounds))
            throw new ArgumentException("连接线的尺寸超出支持范围。", nameof(end));
        return placed;

        SlideConnectorPoint Resolve(SlideConnectorPoint free, SlideConnectorAnchor? anchor, SlideConnectorAnchor? previous)
        {
            if (anchor is null)
            {
                if (double.IsFinite(free.X) && double.IsFinite(free.Y)) return free;
                throw new ArgumentException("连接线端点坐标无效。");
            }
            if (layer.FirstOrDefault(item => item.Id == anchor.ShapeId && item.Id != shape.Id) is { } target &&
                (!target.Hidden || previous == anchor) && SlideConnectorGeometry.TryConnectionSite(target, anchor.Site, out var point))
                return point;
            throw new ArgumentException("端点必须连接到同一图层中可用的形状连接点。", nameof(connector));
        }
    }
}
