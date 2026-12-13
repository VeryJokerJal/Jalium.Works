using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>A single visual's raster fallback, bound to a session and revision for confirmation.</summary>
public sealed record SlidePosterConversion(Guid DocumentId, long Revision, Guid SlideId, Guid ObjectId,
    SlideVisualKind VisualKind, RasterAsset Poster)
{
    internal Guid SessionId { get; init; }
}

public static partial class PowerPointSdk
{
    /// <summary>Previews replacing a three-dimensional model or a limited SVG with its rendered fallback image.</summary>
    public static SlidePosterConversion? PreviewPosterConversion(WorksSession session, Guid slideId, Guid objectId)
    {
        ArgumentNullException.ThrowIfNull(session);
        var original = session.GetEditorSession();
        if (original.IsReadOnly) return null;
        var snapshot = session.GetSnapshot();
        if (snapshot.Document is not PresentationDocument deck) return null;
        var slide = deck.Slides.FirstOrDefault(item => item.Id == slideId);
        if (slide is null || !SlidePosterConversions.TryGetPoster(deck, slide, objectId, out var picture, out var poster))
            return null;

        return new(deck.Id, snapshot.Revision, slideId, objectId, picture!.Visual!.Kind, poster!)
        {
            SessionId = original.SaveSessionId
        };
    }

    /// <summary>Replaces the visual while retaining its identity, geometry, actions and references. The edit is undoable.</summary>
    public static EditResult ConvertToPoster(WorksSession session, SlidePosterConversion plan)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(plan);
        if (PreviewPosterConversion(session, plan.SlideId, plan.ObjectId) != plan)
            throw WorksSdk.Error("REVISION_CONFLICT", "poster-conversion", "演示文稿或对象已变化，请重新预览转换。", "重新打开兼容性报告。", true);

        var deck = GetDocument(session, plan.Revision);
        var slide = VisualSlide(deck, plan.SlideId);
        var picture = SlideObjectTree.Find(slide.Objects, plan.ObjectId)!.Value.Source;
        var edit = PictureChange(deck, slide, picture with { Visual = null });
        return session.ApplyCommands(new(deck.Id, plan.Revision, Guid.NewGuid(), "powerpoint.poster", [edit]));
    }
}
