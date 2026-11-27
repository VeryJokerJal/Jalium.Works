using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Returns editable media objects for a slide. A linked source is returned as data and is never opened.</summary>
    public static ImmutableArray<SlideObject> GetMedia(WorksSession session, Guid slideId, long? revision = null) =>
        MediaSlide(GetDocument(session, revision), slideId).Objects.Where(item => item.Media is not null).ToImmutableArray();

    /// <summary>Inserts or updates a media object, its optional cover and its optional embedded payload as one revision.</summary>
    public static EditResult SetMediaObject(WorksSession session, Guid slideId, SlideObject item,
        SlideMediaAsset? asset = null, RasterAsset? cover = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(item);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("仅演示文稿支持幻灯片媒体。", nameof(session));
        var slide = MediaSlide(deck, slideId);
        if (item is not { Kind: SlideObjectKind.Media, Media: not null } ||
            asset is not null && item.Media.EmbeddedAssetId != asset.Id || cover is not null && item.AssetId != cover.Id)
            throw new ArgumentException("媒体对象或引用的媒体资料无效。", nameof(item));
        var existing = slide.Objects.FirstOrDefault(value => value.Id == item.Id);
        if (existing is not null && existing.Kind != SlideObjectKind.Media)
            throw new ArgumentException("对象标识已被其他幻灯片内容使用。", nameof(item));
        var objects = existing is null ? slide.Objects.Add(item) : slide.Objects.Replace(existing, item);
        var slides = deck.Slides.Replace(slide, slide with { Objects = objects });
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.media",
            [new SetSlides(slides, cover is null ? [] : [cover], asset is null ? [] : [asset])]));
    }

    private static Slide MediaSlide(PresentationDocument deck, Guid id) => deck.Slides.FirstOrDefault(slide => slide.Id == id)
        ?? throw new ArgumentException("演示文稿没有此幻灯片。", nameof(id));
}
