using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Inserts SVG bytes as a vector picture with an optional link and raster compatibility preview.</summary>
    public static EditResult InsertSvgPicture(WorksSession session, TextRangePoint position, SvgImageAsset source, double width, double height,
        string alternateText = "", string? linkTarget = null, RasterAsset? compatibilityPreview = null, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(position);
        ArgumentNullException.ThrowIfNull(source);
        var snapshot = session.GetSnapshot(revision);
        var preview = compatibilityPreview ?? DocumentOutput.CreateSvgPreview(source.Drawing);
        var picture = new TextPicture(Guid.NewGuid(), preview?.Id ?? Guid.Empty, width, height, AlternateText: alternateText)
        {
            Svg = source, LinkTarget = linkTarget is null ? null : NormalizePictureSource(linkTarget), IsSvgLink = linkTarget is not null
        };
        return ApplyPictureSourceEdit(session, snapshot, new SetParagraphPicture(position.ParagraphId, picture, position.Offset, preview));
    }

    /// <summary>Inserts the frame for a linked SVG without retrieving the external resource.</summary>
    public static EditResult InsertLinkedSvgPicture(WorksSession session, TextRangePoint position, string target,
        double width, double height, string alternateText = "", long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(position);
        var snapshot = session.GetSnapshot(revision);
        var picture = new TextPicture(Guid.NewGuid(), Guid.Empty, width, height, AlternateText: alternateText)
        {
            LinkTarget = NormalizePictureSource(target), IsSvgLink = true
        };
        return ApplyPictureSourceEdit(session, snapshot, new SetParagraphPicture(position.ParagraphId, picture, position.Offset));
    }

    /// <summary>Explicitly reads a local or HTTP(S) SVG source. Relative targets use the supplied document path.</summary>
    public static async Task<SvgImageAsset> ReadLinkedSvgPictureAsync(string target, string? documentPath = null,
        CancellationToken cancellationToken = default)
    {
        var source = PictureSourceUri(target, documentPath);
        if (source.IsFile) return await SvgImageAsset.OpenAsync(LocalPicturePath(source), cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(PictureSourceClient.Timeout);
        using var response = await PictureSourceClient.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(SvgImageAsset.MaximumBytes, timeout.Token).ConfigureAwait(false);
        return SvgImageAsset.Read(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
    }

    /// <summary>Updates an SVG link's vector source and preview in one undoable edit.</summary>
    public static EditResult UpdateLinkedSvgPicture(WorksSession session, Guid paragraphId, Guid pictureId, SvgImageAsset source,
        string? newTarget = null, RasterAsset? compatibilityPreview = null, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(source);
        var snapshot = session.GetSnapshot(revision);
        var picture = LinkedPicture(snapshot, paragraphId, pictureId);
        var preview = compatibilityPreview ?? DocumentOutput.CreateSvgPreview(source.Drawing);
        var next = UpdateSvgPreview(picture, source, preview, newTarget);
        return ApplyPictureSourceEdit(session, snapshot, new SetParagraphPicture(paragraphId, next, Asset: preview));
    }

    internal static TextPicture UpdateSvgPreview(TextPicture picture, SvgImageAsset source, RasterAsset? preview, string? newTarget) =>
        picture.WithPreview(source, preview) with { LinkTarget = newTarget is null ? picture.LinkTarget : NormalizePictureSource(newTarget) };
}
