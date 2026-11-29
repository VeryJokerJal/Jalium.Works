using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Adds or updates a guide by ID at the specified position, rounded to one eighth of a point.</summary>
    public static EditResult SetGuide(WorksSession session, SlideGuide guide, long? expectedRevision = null)
    {
        ValidateGuide(guide);
        var (_, view, revision) = GuideSnapshot(session, expectedRevision);
        return ApplyViewSettings(session, SlideGuideLayout.SetGuide(view, guide), revision);
    }

    /// <summary>Places a guide within the slide using its grid and object snapping preferences.</summary>
    public static EditResult PlaceGuide(WorksSession session, Guid slideId, SlideGuide guide, bool bypassSnapping = false,
        double snapTolerance = 6, long? expectedRevision = null)
    {
        ValidateGuide(guide);
        var (deck, view, revision) = GuideSnapshot(session, expectedRevision);
        var plan = GuidePlacement(deck, slideId, view, guide, snapTolerance).Resolve(guide.Position, bypassSnapping);
        return ApplyGuidePlacement(session, view, guide, plan, revision);
    }

    /// <summary>Nudges a guide across its axis by one point or one grid interval, with an optional ten-step increment.</summary>
    public static EditResult NudgeGuide(WorksSession session, Guid slideId, Guid guideId, int direction, bool largeStep = false,
        bool bypassSnapping = false, double snapTolerance = 6, long? expectedRevision = null)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        var (deck, view, revision) = GuideSnapshot(session, expectedRevision);
        var guide = SlideGuideLayout.Find(view, guideId) ?? throw new ArgumentException("找不到此参考线。", nameof(guideId));
        var plan = GuidePlacement(deck, slideId, view, guide, snapTolerance).Nudge(guide.Position, direction, largeStep, bypassSnapping);
        return plan.Value == guide.Position ? ApplyViewSettings(session, view, revision) : ApplyGuidePlacement(session, view, guide, plan, revision);
    }

    /// <summary>Removes a guide by ID in one undoable edit.</summary>
    public static EditResult RemoveGuide(WorksSession session, Guid guideId, long? expectedRevision = null)
    {
        if (guideId == Guid.Empty) throw new ArgumentException("缺少参考线标识。", nameof(guideId));
        var (_, view, revision) = GuideSnapshot(session, expectedRevision);
        return ApplyViewSettings(session, SlideGuideLayout.RemoveGuide(view, guideId), revision);
    }

    private static (PresentationDocument Deck, SlideViewSettings View, long Revision) GuideSnapshot(WorksSession session, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument deck) throw new ArgumentException("仅演示文稿支持参考线。", nameof(session));
        return (deck, deck.ViewSettings ?? SlideViewSettings.Default, snapshot.Revision);
    }

    private static SlideGuideLayout GuidePlacement(PresentationDocument deck, Guid slideId, SlideViewSettings view, SlideGuide guide, double tolerance)
    {
        if (!double.IsFinite(tolerance) || tolerance is < 0 or > 1_440) throw new ArgumentOutOfRangeException(nameof(tolerance));
        var slide = deck.Slides.FirstOrDefault(item => item.Id == slideId) ?? throw new ArgumentException("找不到此幻灯片。", nameof(slideId));
        return new(slide, view, guide.Orientation, guide.Orientation == SlideGuideOrientation.Vertical ? deck.Width : deck.Height, guide.Id, tolerance);
    }

    private static EditResult ApplyGuidePlacement(WorksSession session, SlideViewSettings view, SlideGuide guide, SlideGuidePosition placement, long revision)
    {
        if (placement.Occupied) throw new ArgumentException("此位置已有同方向的参考线。", nameof(guide));
        return ApplyViewSettings(session, SlideGuideLayout.SetGuide(view, guide with { Position = placement.Value }), revision);
    }

    private static void ValidateGuide(SlideGuide guide)
    {
        ArgumentNullException.ThrowIfNull(guide);
        if (guide.Id == Guid.Empty || !Enum.IsDefined(guide.Orientation) || !double.IsFinite(guide.Position) || guide.Position is < -14_400 or > 14_400)
            throw new ArgumentException("参考线方向、位置或标识无效。", nameof(guide));
    }
}
