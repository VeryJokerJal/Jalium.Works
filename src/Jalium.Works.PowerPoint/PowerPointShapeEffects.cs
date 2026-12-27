using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Replaces a shape's local effects as one undoable edit. Pass null to clear them.
    /// Replacing an effect that cannot be previewed requires an explicit decision by the caller.</summary>
    public static EditResult SetShapeEffects(WorksSession session, Guid slideId, Guid objectId,
        SlideShapeEffects? effects, long? expectedRevision = null, bool replacePreservedEffects = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var deck = GetDocument(session, snapshot.Revision);
        var slide = VisualSlide(deck, slideId);
        var change = ShapeEffectChange(deck, slide, objectId, effects, replacePreservedEffects);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.shape.effects", [change]));
    }

    /// <summary>Authorizes a Works-only preview of a preserved effect at the reviewed revision.
    /// Pass null to restore the default. Never replaces native effects or rasterizes the source.</summary>
    public static EditResult SetStaticEffectPreview(WorksSession session, Guid slideId, Guid objectId,
        SlideShapeEffects? approvedAppearance, long expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var deck = GetDocument(session, expectedRevision);
        var change = StaticPreviewChange(deck, VisualSlide(deck, slideId), objectId, approvedAppearance);
        return session.ApplyCommands(new(session.DocumentId, expectedRevision, Guid.NewGuid(), "powerpoint.shape.preview", [change]));
    }

    internal static SetSlides StaticPreviewChange(PresentationDocument deck, Slide slide, Guid objectId,
        SlideShapeEffects? preview)
    {
        var item = SlideObjectTree.All(slide.Objects).FirstOrDefault(shape => shape.Id == objectId)
            ?? throw new ArgumentException("找不到目标形状。", nameof(objectId));
        if (item.Effects is not { } original || original.RequiresSourcePackage ||
            preview is not null && (!SlideShapeEffects.SupportsSilhouette(item) ||
                original.Capabilities(item).PreservedOnly == SlideEffectKind.None))
            throw new InvalidOperationException("此对象无法使用替代预览。");
        var updated = original.WithApprovedPreview(preview);
        if (updated == original) return new(deck.Slides);
        var objects = SlideObjectTree.Map(slide.Objects, shape => shape.Id == objectId ? shape with { Effects = updated } : shape);
        return new(deck.Slides.Replace(slide, slide with { Objects = objects }));
    }

    internal static SetSlides ShapeEffectChange(PresentationDocument deck, Slide slide, Guid objectId,
        SlideShapeEffects? effects, bool replacePreservedEffects = false)
    {
        var shape = SlideObjectTree.All(slide.Objects).FirstOrDefault(item => item.Id == objectId)
            ?? throw new ArgumentException("找不到目标形状。", nameof(objectId));
        if (shape.Effects == effects) return new(deck.Slides);
        if (effects is not null && (!SlideShapeEffects.SupportsSilhouette(shape) || effects.RequiresSourcePackage ||
            effects.Capabilities(shape).PreservedOnly != SlideEffectKind.None))
            throw new ArgumentException("请选择有纯色填充的矩形、椭圆或文本框，并使用可预览的效果。", nameof(effects));
        if (shape.Effects is { } original && original.Capabilities(shape).PreservedOnly != SlideEffectKind.None &&
            !replacePreservedEffects)
            throw new InvalidOperationException("此对象包含只能保留的效果。替换前请确认将删除这些参数。");
        var objects = SlideObjectTree.Map(slide.Objects, item => item.Id == objectId ? item with { Effects = effects } : item);
        return new(deck.Slides.Replace(slide, slide with { Objects = objects }));
    }
}
