using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Builds a reusable object morph between two slides of the same immutable revision.</summary>
    public static SlideMorphPlan CreateMorphPlan(WorksSession session, Guid outgoingSlideId, Guid incomingSlideId, long? revision = null)
    {
        var deck = GetDocument(session, revision);
        if (outgoingSlideId == incomingSlideId) throw new ArgumentException("请选择两张不同的幻灯片。", nameof(incomingSlideId));
        return new(RequireMorphSlide(deck, outgoingSlideId), RequireMorphSlide(deck, incomingSlideId));
    }

    /// <summary>Sets the effect used when entering a slide, or clears it with null.</summary>
    public static EditResult SetTransition(WorksSession session, Guid slideId, SlideTransition? transition, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument deck) throw new ArgumentException("仅演示文稿支持幻灯片切换。", nameof(session));
        var slide = RequireMorphSlide(deck, slideId);
        return ApplyMorphEdit(session, snapshot, deck, slide, slide with { Transition = transition });
    }

    /// <summary>Sets a shape's explicit Morph name. Assign the same key on another slide to establish a correspondence.</summary>
    public static EditResult SetMorphKey(WorksSession session, Guid slideId, Guid objectId, string? key, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument deck) throw new ArgumentException("仅演示文稿支持变形标识。", nameof(session));
        var slide = RequireMorphSlide(deck, slideId);
        var item = slide.Objects.FirstOrDefault(candidate => candidate.Id == objectId) ?? throw new ArgumentException("找不到此对象。", nameof(objectId));
        var changed = slide with { Objects = slide.Objects.Replace(item, item with { MorphKey = key }) };
        return ApplyMorphEdit(session, snapshot, deck, slide, changed);
    }

    private static Slide RequireMorphSlide(PresentationDocument deck, Guid id) => deck.Slides.FirstOrDefault(slide => slide.Id == id)
        ?? throw new ArgumentException("找不到此幻灯片。", nameof(id));

    private static EditResult ApplyMorphEdit(WorksSession session, DocumentSnapshot snapshot, PresentationDocument deck, Slide before, Slide after) =>
        session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.morph",
            [new SetSlides(deck.Slides.Replace(before, after))]));
}
