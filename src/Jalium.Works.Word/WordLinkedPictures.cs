using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    private static readonly HttpClient PictureSourceClient = new(new SocketsHttpHandler { UseCookies = false })
    {
        MaxResponseContentBufferSize = RasterAsset.MaximumImageBytes,
        Timeout = TimeSpan.FromSeconds(20)
    };

    /// <summary>Explicitly reads a local or HTTP(S) linked PNG/JPEG. Relative targets use the supplied document path.</summary>
    public static async Task<RasterAsset> ReadLinkedPictureAsync(string target, string? documentPath = null,
        CancellationToken cancellationToken = default)
    {
        var source = TextPictureLinks.Resolve(target, documentPath)
            ?? throw new InvalidDataException("无法定位图片来源。相对地址需要文档路径。");
        if (source.IsFile)
        {
            string path = source.LocalPath;
            if (!Path.IsPathFullyQualified(path))
                throw new InvalidDataException("此设备无法打开该文件地址。");
            return await RasterAsset.OpenAsync(path, cancellationToken).ConfigureAwait(false);
        }
        byte[] content = await PictureSourceClient.GetByteArrayAsync(source, cancellationToken).ConfigureAwait(false);
        return RasterAsset.Read(content);
    }

    /// <summary>Inserts a linked picture with optional local preview bytes in one undoable edit.</summary>
    public static EditResult InsertLinkedPicture(WorksSession session, TextRangePoint position, string target,
        double width, double height, RasterAsset? preview = null, string alternateText = "", long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(position);
        var snapshot = session.GetSnapshot(revision);
        var picture = new TextPicture(Guid.NewGuid(), preview?.Id ?? Guid.Empty, width, height, AlternateText: alternateText)
        {
            LinkTarget = NormalizePictureSource(target)
        };
        return ApplyPictureSourceEdit(session, snapshot, new SetParagraphPicture(position.ParagraphId, picture, position.Offset, preview));
    }

    /// <summary>Updates the cached image and optionally its link while preserving its layout, crop and alternative text.</summary>
    public static EditResult UpdateLinkedPicture(WorksSession session, Guid paragraphId, Guid pictureId,
        RasterAsset preview, string? newTarget = null, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        var snapshot = session.GetSnapshot(revision);
        var picture = LinkedPicture(snapshot, paragraphId, pictureId);
        var next = UpdatePicturePreview(picture, preview, newTarget);
        return ApplyPictureSourceEdit(session, snapshot, new SetParagraphPicture(paragraphId, next, Asset: preview));
    }

    /// <summary>Converts a linked picture's current preview to a fully embedded picture.</summary>
    public static EditResult EmbedLinkedPicture(WorksSession session, Guid paragraphId, Guid pictureId, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        var picture = LinkedPicture(snapshot, paragraphId, pictureId);
        if (picture.AssetId == Guid.Empty) throw new InvalidDataException("请先读取图片来源。");
        return ApplyPictureSourceEdit(session, snapshot, new SetParagraphPicture(paragraphId, picture with { LinkTarget = null }));
    }

    internal static TextPicture UpdatePicturePreview(TextPicture picture, RasterAsset asset, string? newTarget) =>
        picture.WithPreview(asset) with { LinkTarget = newTarget is null ? picture.LinkTarget : NormalizePictureSource(newTarget) };

    private static string NormalizePictureSource(string target) =>
        TextPictureLinks.Normalize(target) ?? throw new ArgumentException("图片来源需要使用文件路径或 HTTP(S) 地址。", nameof(target));

    private static TextPicture LinkedPicture(DocumentSnapshot snapshot, Guid paragraphId, Guid pictureId)
    {
        var paragraph = (snapshot.Document as TextDocument)?.Paragraphs.FirstOrDefault(item => item.Id == paragraphId);
        return paragraph?.Runs.FirstOrDefault(run => run.Picture?.Id == pictureId)?.Picture is { LinkTarget: not null } picture
            ? picture : throw new ArgumentException("找不到指定的正文链接图片。", nameof(pictureId));
    }

    private static EditResult ApplyPictureSourceEdit(WorksSession session, DocumentSnapshot snapshot, SetParagraphPicture edit) =>
        session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.picture-source", [edit]));
}
