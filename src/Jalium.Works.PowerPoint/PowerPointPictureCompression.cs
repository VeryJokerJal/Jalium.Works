using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public sealed class PictureCompressionPreview
{
    internal PictureCompressionPreview(PresentationDocument document, long revision, Guid slideId, Guid pictureId,
        RasterAsset displayed, RasterAsset original, RasterAsset? result)
    {
        Document = document;
        Revision = revision;
        SlideId = slideId;
        PictureId = pictureId;
        Displayed = displayed;
        Original = original;
        Result = result;
    }

    public long Revision { get; }
    public Guid SlideId { get; }
    public Guid PictureId { get; }
    public int BeforeWidth => Displayed.PixelWidth;
    public int BeforeHeight => Displayed.PixelHeight;
    public int BeforeBytes => Displayed.Bytes.Length;
    public int AfterWidth => (Result ?? Displayed).PixelWidth;
    public int AfterHeight => (Result ?? Displayed).PixelHeight;
    public int AfterBytes => (Result ?? Displayed).Bytes.Length;
    public bool CanApply => Result is not null;

    internal PresentationDocument Document { get; }
    internal RasterAsset Displayed { get; }
    internal RasterAsset Original { get; }
    internal RasterAsset? Result { get; }
}

public static partial class PowerPointSdk
{
    /// <summary>Prepares a smaller PNG or JPEG at the requested minimum pixel density in the visible frame.</summary>
    /// <remarks>The source is sampled from the stored original. Frame size and crop stay editable.</remarks>
    public static PictureCompressionPreview PreviewPictureCompression(WorksSession session, Guid slideId, Guid pictureId,
        int dotsPerInch = 150, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var deck = GetDocument(session, snapshot.Revision);
        return PreparePictureCompression(deck, snapshot.Revision, VisualSlide(deck, slideId), pictureId, dotsPerInch, cancellationToken);
    }

    /// <summary>Applies the prepared image as one undoable edit while retaining the original asset.</summary>
    public static EditResult ApplyPictureCompression(WorksSession session, PictureCompressionPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        return ApplyPictureEdit(session, preview.SlideId, preview.PictureId,
            (deck, slide, picture) => ApplyPictureCompression(deck, slide, picture, preview), preview.Revision);
    }

    /// <summary>Restores the full-resolution resource without editing the picture geometry or crop.</summary>
    public static EditResult RestorePictureSource(WorksSession session, Guid slideId, Guid pictureId, long? expectedRevision = null) =>
        ApplyPictureEdit(session, slideId, pictureId, (deck, slide, picture) =>
            PictureChange(deck, slide, UseOriginalPicture(picture)), expectedRevision);

    /// <summary>Writes a PPTX or JWORK copy containing the displayed images. The editable session and its originals are retained.</summary>
    public static Task<WriteReceipt> SaveCompactCopyAsync(WorksSession session, Stream output, DocumentFormat format,
        long? expectedRevision = null, bool allowLoss = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.SaveCompactPresentationCopyAsync(output, format, expectedRevision, allowLoss, cancellationToken);
    }

    internal static PictureCompressionPreview PreparePictureCompression(PresentationDocument deck, long revision, Slide slide,
        Guid pictureId, int dotsPerInch, CancellationToken token)
    {
        if (dotsPerInch is < 36 or > 600) throw new ArgumentOutOfRangeException(nameof(dotsPerInch));
        var picture = SlideObjectTree.Project(slide.Objects).FirstOrDefault(item => item.Id == pictureId);
        if (picture is not { Kind: SlideObjectKind.Image, Visual: null, AssetId: { } id })
            throw new ArgumentException("请选择 PNG 或 JPEG 幻灯片图片。", nameof(pictureId));
        var displayed = deck.Assets[id];
        var original = deck.Assets[picture.OriginalPictureAssetId ?? id];
        var crop = picture.Crop;
        double scale = Math.Min(1, Math.Max(
            picture.Bounds.Width * dotsPerInch / (72 * (1 - (crop?.Left ?? 0) - (crop?.Right ?? 0)) * original.PixelWidth),
            picture.Bounds.Height * dotsPerInch / (72 * (1 - (crop?.Top ?? 0) - (crop?.Bottom ?? 0)) * original.PixelHeight)));
        int width = Math.Clamp((int)Math.Ceiling(original.PixelWidth * scale), 1, original.PixelWidth);
        int height = Math.Clamp((int)Math.Ceiling(original.PixelHeight * scale), 1, original.PixelHeight);
        var result = RasterPictureCompression.Encode(original, width, height,
            Math.Min(displayed.Bytes.Length, original.Bytes.Length) - 1, token);
        return new(deck, revision, slide.Id, pictureId, displayed, original, result);
    }

    internal static SetSlides ApplyPictureCompression(PresentationDocument deck, Slide slide, SlideObject picture,
        PictureCompressionPreview preview)
    {
        if (!ReferenceEquals(deck, preview.Document) || slide.Id != preview.SlideId || picture.Id != preview.PictureId)
            throw new EditConflictException("图片已变化，请重新预览压缩效果。");
        if (preview.Result is not { } result) return new(deck.Slides);
        var edit = PictureChange(deck, slide, picture with { AssetId = result.Id, OriginalPictureAssetId = preview.Original.Id });
        return deck.Assets.ContainsKey(result.Id) ? edit : edit with { AddAssets = [result] };
    }

    internal static SlideObject UseOriginalPicture(SlideObject picture) => picture.OriginalPictureAssetId is { } source
        ? picture with { AssetId = source, OriginalPictureAssetId = null } : picture;
}
