using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>The top-level selection and the exact member hit in slide coordinates.</summary>
public readonly record struct SlideObjectHit(Guid RootObjectId, Guid ObjectId);

public static partial class PowerPointSdk
{
    /// <summary>Combines two or more objects on a slide, retaining their IDs and layer order within the group.</summary>
    public static EditResult GroupObjects(WorksSession session, Guid slideId, Guid groupId, ImmutableArray<Guid> objectIds,
        string name, long? expectedRevision = null) =>
        ApplyGroupEdit(session, new GroupSlideObjects(slideId, groupId, objectIds, name), expectedRevision);

    /// <summary>Releases the immediate members of a group at their projected placement.</summary>
    public static EditResult UngroupObject(WorksSession session, Guid slideId, Guid groupId, long? expectedRevision = null) =>
        ApplyGroupEdit(session, new UngroupSlideObject(slideId, groupId), expectedRevision);

    /// <summary>Updates the position, dimensions, rotation and reflections of a top-level group.</summary>
    public static EditResult SetGroupGeometry(WorksSession session, Guid slideId, Guid groupId, LogicalBounds frame,
        double rotation, bool flipHorizontal = false, bool flipVertical = false, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!SlideObjectTree.ValidFrame(frame) || !double.IsFinite(rotation))
            throw new ArgumentException("组合的位置、尺寸或旋转角度无效。", nameof(frame));
        var snapshot = session.GetSnapshot(expectedRevision);
        var (deck, slide) = SlideObjectTree.RequireSlide(snapshot.Document, slideId);
        var group = slide.Objects.FirstOrDefault(item => item.Id == groupId && item.Group is not null)
            ?? throw new ArgumentException("找不到此幻灯片组合。", nameof(groupId));
        var updated = group with
        {
            Bounds = frame, Rotation = rotation % 360, FlipHorizontal = flipHorizontal, FlipVertical = flipVertical
        };
        var slides = deck.Slides.Replace(slide, slide with { Objects = slide.Objects.Replace(group, updated) });
        return ApplyGroupEdit(session, new SetSlides(slides), snapshot.Revision);
    }

    /// <summary>Finds the topmost object or group member at a point, with a tolerance for thin lines.</summary>
    public static SlideObjectHit? HitTestObject(WorksSession session, Guid slideId, double x, double y,
        double lineTolerance = 2, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(lineTolerance) || lineTolerance < 0)
            throw new ArgumentOutOfRangeException(nameof(lineTolerance), "命中坐标或线条容差无效。");
        var (_, slide) = SlideObjectTree.RequireSlide(GetDocument(session, revision), slideId);
        return SlideActionHitTest.Find(slide, x, y, lineTolerance) is { } hit ? new(hit.Root.Id, hit.Object.Id) : null;
    }

    private static EditResult ApplyGroupEdit(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.group", [edit]));
    }
}
