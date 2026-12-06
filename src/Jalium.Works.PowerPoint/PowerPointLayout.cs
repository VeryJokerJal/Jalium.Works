using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Reads the deck's editing aids, including effective defaults for existing presentations.</summary>
    public static SlideViewSettings GetViewSettings(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).ViewSettings ?? SlideViewSettings.Default;

    /// <summary>Updates the presentation's grid, guide and ruler preferences in one revision.</summary>
    public static EditResult SetViewSettings(WorksSession session, SlideViewSettings settings, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(settings);
        return ApplyViewSettings(session, settings, session.GetSnapshot(expectedRevision).Revision);
    }

    private static EditResult ApplyViewSettings(WorksSession session, SlideViewSettings settings, long revision) =>
        session.ApplyCommands(new(session.DocumentId, revision, Guid.NewGuid(), "powerpoint.view", [new SetPresentationView(settings)]));

    /// <summary>Moves selected objects as one group using the presentation's snap and guide settings.</summary>
    public static EditResult MoveObjects(WorksSession session, Guid slideId, ImmutableArray<Guid> objectIds,
        double deltaX, double deltaY, bool bypassSnapping = false, double snapTolerance = 6, long? expectedRevision = null)
    {
        if (!double.IsFinite(deltaX) || !double.IsFinite(deltaY)) throw new ArgumentOutOfRangeException(nameof(deltaX));
        var edit = LayoutChange(session, slideId, objectIds, expectedRevision);
        var plan = LayoutSnap(edit, snapTolerance).Resolve(deltaX, deltaY, bypassSnapping);
        return ApplyLayout(session, edit, SlideObjectLayout.Translate(edit.Slide, edit.Ids, plan));
    }

    /// <summary>Nudges an object selection by one grid interval or one point. Large steps advance ten intervals or points.</summary>
    public static EditResult NudgeObjects(WorksSession session, Guid slideId, ImmutableArray<Guid> objectIds,
        int horizontal, int vertical, bool largeStep = false, bool bypassSnapping = false, double snapTolerance = 6, long? expectedRevision = null)
    {
        if (horizontal is < -1 or > 1 || vertical is < -1 or > 1) throw new ArgumentOutOfRangeException(nameof(horizontal));
        var edit = LayoutChange(session, slideId, objectIds, expectedRevision);
        var plan = LayoutSnap(edit, snapTolerance).Nudge(horizontal, vertical, largeStep, bypassSnapping);
        return ApplyLayout(session, edit, SlideObjectLayout.Translate(edit.Slide, edit.Ids, plan));
    }

    /// <summary>Resizes from a selection handle with a pointer displacement in slide points.</summary>
    public static EditResult ResizeObjects(WorksSession session, Guid slideId, ImmutableArray<Guid> objectIds,
        SlideResizeHandle handle, double deltaX, double deltaY, bool preserveAspectRatio = false, bool fromCenter = false,
        bool bypassSnapping = false, double snapTolerance = 6, long? expectedRevision = null)
    {
        if (!double.IsFinite(deltaX) || !double.IsFinite(deltaY)) throw new ArgumentOutOfRangeException(nameof(deltaX));
        var edit = LayoutChange(session, slideId, objectIds, expectedRevision);
        var snap = LayoutSnap(edit, snapTolerance);
        var transform = new SlideSelectionTransform(FitTextFrames(edit.Slide, edit.Ids), edit.Ids);
        return ApplyLayout(session, edit,
            transform.Resize(handle, deltaX, deltaY, preserveAspectRatio, fromCenter, bypassSnapping ? null : snap).Slide);
    }

    /// <summary>Turns one or more selected objects clockwise around the center of the selection.</summary>
    public static EditResult RotateObjects(WorksSession session, Guid slideId, ImmutableArray<Guid> objectIds,
        double deltaDegrees, bool snapToFifteenDegrees = false, long? expectedRevision = null)
    {
        if (!double.IsFinite(deltaDegrees)) throw new ArgumentOutOfRangeException(nameof(deltaDegrees));
        var edit = LayoutChange(session, slideId, objectIds, expectedRevision);
        var transform = new SlideSelectionTransform(FitTextFrames(edit.Slide, edit.Ids), edit.Ids);
        return ApplyLayout(session, edit, transform.Rotate(deltaDegrees, snapToFifteenDegrees).Slide);
    }

    /// <summary>Aligns projected edges or centers, or equalizes edge-to-edge gaps, in one undoable revision.</summary>
    public static EditResult ArrangeObjects(WorksSession session, Guid slideId, ImmutableArray<Guid> objectIds,
        SlideArrangeKind operation, SlideAlignmentTarget target = SlideAlignmentTarget.Selection, long? expectedRevision = null)
    {
        if (!Enum.IsDefined(operation) || !Enum.IsDefined(target)) throw new ArgumentOutOfRangeException(nameof(operation));
        var edit = LayoutChange(session, slideId, objectIds, expectedRevision);
        var fitted = FitTextFrames(edit.Slide, edit.Ids);
        return ApplyLayout(session, edit, SlideObjectLayout.Arrange(fitted, edit.Ids, operation, target, edit.Deck.Width, edit.Deck.Height));
    }

    private static (PresentationDocument Deck, Slide Slide, HashSet<Guid> Ids, long Revision) LayoutChange(WorksSession session,
        Guid slideId, ImmutableArray<Guid> objectIds, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument deck) throw new ArgumentException("仅演示文稿支持对象布局。", nameof(session));
        var slide = deck.Slides.FirstOrDefault(item => item.Id == slideId) ?? throw new ArgumentException("找不到此幻灯片。", nameof(slideId));
        if (objectIds.IsDefaultOrEmpty || objectIds.Length > slide.Objects.Length)
            throw new ArgumentException("请选择至少一个本页对象。", nameof(objectIds));
        var ids = objectIds.ToHashSet();
        if (ids.Count != objectIds.Length || slide.Objects.Count(item => ids.Contains(item.Id)) != ids.Count)
            throw new ArgumentException("选区包含重复或缺失的对象。", nameof(objectIds));
        return (deck, slide, ids, snapshot.Revision);
    }

    private static SlideSnapLayout LayoutSnap((PresentationDocument Deck, Slide Slide, HashSet<Guid> Ids, long Revision) edit,
        double tolerance)
    {
        if (!double.IsFinite(tolerance) || tolerance is < 0 or > 1_440)
            throw new ArgumentOutOfRangeException(nameof(tolerance));
        return new(FitTextFrames(edit.Slide), edit.Ids, edit.Deck.ViewSettings ?? SlideViewSettings.Default,
            edit.Deck.Width, edit.Deck.Height, tolerance);
    }

    private static EditResult ApplyLayout(WorksSession session, (PresentationDocument Deck, Slide Slide, HashSet<Guid> Ids, long Revision) edit,
        Slide updated) => session.ApplyCommands(new(session.DocumentId, edit.Revision, Guid.NewGuid(), "powerpoint.arrange",
        [new SetSlides(edit.Deck.Slides.Replace(edit.Slide, FitTextFrames(updated, edit.Ids)))]));
}
