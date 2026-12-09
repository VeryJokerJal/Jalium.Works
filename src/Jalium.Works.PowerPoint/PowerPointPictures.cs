using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Changes the visible source region and optional mask of a slide picture, including a member of a group.</summary>
    /// <remarks>Source insets are fractions of the original. A null crop restores the full source. A null mask keeps the current outline.</remarks>
    public static EditResult SetPictureCrop(WorksSession session, Guid slideId, Guid pictureId, ImageCrop? crop,
        SlidePictureMask? mask = null, long? expectedRevision = null) =>
        ApplyPictureEdit(session, slideId, pictureId, (deck, slide, picture) => PictureChange(deck, slide,
            new SlidePictureCrop(picture).WithCrop(crop, mask)), expectedRevision);

    /// <summary>Changes the crop and the native DrawingML adjustment values of its preset mask.</summary>
    public static EditResult SetPictureCropWithAdjustments(WorksSession session, Guid slideId, Guid pictureId, ImageCrop? crop,
        SlidePictureMask mask, ImmutableArray<SlidePictureMaskAdjustment> adjustments, long? expectedRevision = null) =>
        ApplyPictureEdit(session, slideId, pictureId, (deck, slide, picture) => PictureChange(deck, slide,
            new SlidePictureCrop(picture).WithCrop(crop, mask, adjustments)), expectedRevision);

    /// <summary>Sets the visible source region and a custom outline while keeping the original picture asset.</summary>
    public static EditResult SetPictureCropWithOutline(WorksSession session, Guid slideId, Guid pictureId, ImageCrop? crop,
        SlidePicturePath outline, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(outline);
        return ApplyPictureEdit(session, slideId, pictureId, (deck, slide, picture) => PictureChange(deck, slide,
            new SlidePictureCrop(picture).WithCrop(crop, SlidePictureMask.Rectangle, default, outline)), expectedRevision);
    }

    /// <summary>Changes picture opacity from zero (transparent) to one (original opacity), including group members.</summary>
    public static EditResult SetPictureOpacity(WorksSession session, Guid slideId, Guid pictureId, double opacity,
        long? expectedRevision = null)
    {
        if (!(opacity is >= 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(opacity));
        return ApplyPictureEdit(session, slideId, pictureId, (deck, slide, picture) =>
            PictureChange(deck, slide, picture with { PictureOpacity = opacity < 1 ? opacity : null }), expectedRevision);
    }

    /// <summary>Replaces a picture with a PNG or JPEG while preserving its layout, crop and object identity.</summary>
    public static EditResult ReplacePicture(WorksSession session, Guid slideId, Guid pictureId, RasterAsset asset,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return ApplyPictureEdit(session, slideId, pictureId, (deck, slide, picture) => RasterReplacement(deck, slide, picture, asset), expectedRevision);
    }

    /// <summary>Replaces a picture with an SVG while preserving its layout, crop and object identity.</summary>
    public static EditResult ReplacePicture(WorksSession session, Guid slideId, Guid pictureId, SlideVisualAsset svg,
        RasterAsset? poster = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(svg);
        return ApplyPictureEdit(session, slideId, pictureId, (deck, slide, picture) => SvgReplacement(deck, slide, picture, svg, poster),
            expectedRevision);
    }

    internal static SetSlides RasterReplacement(PresentationDocument deck, Slide slide, SlideObject picture, RasterAsset asset)
    {
        var edit = PictureChange(deck, slide, picture with
        {
            AssetId = asset.Id, Visual = null, OriginalPictureAssetId = null, ClickAction = CoverAction(picture.ClickAction)
        });
        if (deck.Assets.ContainsKey(asset.Id))
        {
            asset.Validate();
            return edit;
        }
        return edit with { AddAssets = [asset] };
    }

    internal static SetSlides SvgReplacement(PresentationDocument deck, Slide slide, SlideObject picture, SlideVisualAsset svg, RasterAsset? poster)
    {
        if (svg.Kind != SlideVisualKind.Svg) throw new ArgumentException("请选择 SVG 矢量图片。", nameof(svg));
        var (source, preview) = CreateVisualShape(deck, svg, poster, picture.Bounds, picture.AlternateText);
        var edit = PictureChange(deck, slide, picture with
        {
            AssetId = source.AssetId, Visual = source.Visual, OriginalPictureAssetId = null, ClickAction = CoverAction(picture.ClickAction)
        });
        return edit with { AddAssets = preview is null ? [] : [preview], AddVisualAssets = [svg] };
    }

    private static SlideAction? CoverAction(SlideAction? action) =>
        action?.Zoom is { } zoom ? action with { Zoom = zoom with { CustomCover = true } } : action;

    internal static SetSlides PictureChange(PresentationDocument deck, Slide slide, SlideObject picture)
    {
        var objects = SlideObjectTree.Map(slide.Objects, item => item.Id == picture.Id && item != picture ? picture : item);
        return new(objects == slide.Objects ? deck.Slides : deck.Slides.Replace(slide, slide with { Objects = objects }));
    }

    private static EditResult ApplyPictureEdit(WorksSession session, Guid slideId, Guid pictureId,
        Func<PresentationDocument, Slide, SlideObject, SetSlides> prepare, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var deck = GetDocument(session, snapshot.Revision);
        var slide = VisualSlide(deck, slideId);
        var picture = SlideObjectTree.All(slide.Objects).FirstOrDefault(item => item.Id == pictureId);
        if (!SlidePictureCrop.Supports(picture)) throw new ArgumentException("找不到可编辑的幻灯片图片。", nameof(pictureId));
        var edit = prepare(deck, slide, picture!);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "powerpoint.picture", [edit]));
    }
}
