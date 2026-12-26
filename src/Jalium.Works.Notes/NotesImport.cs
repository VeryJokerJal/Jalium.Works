using System.Collections.Immutable;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Notes;

public sealed record NotesImportResult(NotesSnapshot Snapshot, Guid PageId);

/// <summary>Validated immutable input. Review the report before adding this new page to a notebook.</summary>
public sealed class NotesImportPreview
{
    public NotesMigrationReport Report { get; }
    internal Guid PageId { get; }
    internal ImmutableArray<NotesObject> Objects { get; } = [];
    internal ImmutableArray<NotesAsset> Files { get; } = [];

    internal NotesImportPreview(NotesFormat format, string title, string problem) =>
        Report = new(format, title, false, 0, 0, [problem]);

    internal NotesImportPreview(NotesFormat format, string title, Guid pageId, ImmutableArray<NotesObject> objects,
        ImmutableArray<NotesAsset> files, ImmutableArray<string> notices)
    {
        var empty = NotesSdk.CreateSnapshot();
        var page = empty.Nodes[2] with { Id = pageId, Title = title };
        var candidate = empty with { Nodes = empty.Nodes.SetItem(2, page), Objects = objects, Assets = files };
        NotesValidation.Validate(candidate);
        var referenced = objects.SelectMany(o => NotesSdk.AssetIds(o.Content)).ToHashSet();
        if (!referenced.SetEquals(files.Select(f => f.Id))) throw new InvalidDataException("页面包包含未引用的附件。");
        long pixels = 0;
        foreach (var file in files.Where(f => f.MediaType is "image/png" or "image/jpeg"))
        {
            var image = RasterAsset.Read(file.Bytes.AsSpan());
            if ((image.Format == RasterFormat.Png) != (file.MediaType == "image/png") ||
                (pixels += (long)image.PixelWidth * image.PixelHeight) > 32_000_000)
                throw new InvalidDataException("图片类型不匹配或超出页面解码预算。");
            _ = RasterAssetDecoder.Decode(image);
        }
        Report = new(format, title, true, objects.Length, files.Length, notices);
        PageId = pageId;
        Objects = objects;
        Files = files;
    }
}

public sealed partial class NotesSession
{
    public NotesImportResult ImportPage(long expectedRevision, Guid sectionId, NotesImportPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!preview.Report.CanProceed) throw new InvalidOperationException(preview.Report.Summary);
        var page = new NotesNode(Guid.NewGuid(), NotesNodeKind.Page, preview.Report.Title, sectionId);
        return new(Apply(expectedRevision, new InsertPage(page, preview)), page.Id);
    }

    private sealed record InsertPage(NotesNode Page, NotesImportPreview Source) : NotesEdit
    {
        internal override NotesSnapshot Apply(NotesSnapshot snapshot)
        {
            if (!snapshot.Nodes.Any(n => n.Id == Page.ParentId && n.Kind == NotesNodeKind.Section) ||
                snapshot.LockedSections.Any(s => s.SectionId == Page.ParentId))
                throw new InvalidOperationException("请先选择已解锁的目标分区。");
            var objects = Source.Objects.ToDictionary(o => o.Id, _ => Guid.NewGuid());
            var assets = Source.Files.ToDictionary(f => f.Id, _ => Guid.NewGuid());
            return snapshot with
            {
                Nodes = snapshot.Nodes.Add(Page),
                Assets = snapshot.Assets.AddRange(Source.Files.Select(file => file with { Id = assets[file.Id] })),
                Objects = snapshot.Objects.AddRange(Source.Objects.Select(item => item with
                {
                    Id = objects[item.Id], PageId = Page.Id, Content = Remap(item.Content)
                }))
            };

            NotesContent Remap(NotesContent content) => content switch
            {
                NotesImage image => image with { AssetId = assets[image.AssetId] },
                NotesAttachment file => file with
                {
                    AssetId = assets[file.AssetId],
                    PreviewAssetId = file.PreviewAssetId is { } id ? assets[id] : null
                },
                NotesText text => new NotesText([.. text.Blocks.Select(block => block.Target is null ? block : block with
                {
                    Target = new NotesTarget(Page.Id, block.Target.ObjectId is { } linked ? objects[linked] : null)
                })]),
                NotesInk ink => new NotesInk([.. ink.Strokes.Select(stroke => stroke with { Id = Guid.NewGuid() })]),
                _ => content
            };
        }
    }
}

public static partial class NotesSdk
{
    public static Task<NotesImportPreview> ReviewImportAsync(string fileName, ReadOnlyMemory<byte> source,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        token.ThrowIfCancellationRequested();
        string name = Path.GetFileName(fileName.Replace('\\', '/'));
        var format = IdentifyFormat(name);
        var profile = Formats.FirstOrDefault(f => f.Format == format);
        if (profile?.CanImportPage != true)
            return Rejected(profile?.Description ?? "无法识别此文件。可选择 HTML、PDF、PNG、JPEG 或 Works 页面包。");
        int maximum = format is NotesFormat.PagePackage or NotesFormat.Html
            ? NotesValidation.MaximumStoreBytes : NotesValidation.MaximumAssetBytes;
        if (source.Length < 1 || source.Length > maximum)
            return Rejected($"文件为空或超过 {maximum / (1024 * 1024)} MiB。");
        if (name.Length > 255 || name.Any(char.IsControl)) return Rejected("文件名过长或包含无效字符。");
        string title = Path.GetFileNameWithoutExtension(name).Trim();
        if (title.Length == 0) title = "导入的笔记";
        byte[] bytes = source.ToArray();
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            try
            {
                switch (format)
                {
                    case NotesFormat.PagePackage: return ReadPagePackage(bytes, token);
                    case NotesFormat.Html: return ReadPageHtml(title, bytes, token);
                    case NotesFormat.Pdf:
                        if (!bytes.AsSpan().StartsWith("%PDF-"u8) ||
                            bytes.AsSpan(Math.Max(0, bytes.Length - 1024)).LastIndexOf("%%EOF"u8) < 0)
                            throw new InvalidDataException("文件与 PDF 格式不符或下载不完整。");
                        var original = NotesAsset.Create(name, "application/pdf", bytes);
                        Guid page = Guid.NewGuid();
                        return new NotesImportPreview(format, title, page,
                            [new(Guid.NewGuid(), page, new(42, 40, 360, 112), new NotesAttachment(original.Id, name))],
                            [original], ["保留原始 PDF 附件。原文、表单与批注不会转换为可编辑对象。"]);
                    default:
                        var image = RasterAsset.Read(bytes);
                        if ((image.Format == RasterFormat.Png) != (format == NotesFormat.Png))
                            throw new InvalidDataException("图片类型与文件扩展名不符。");
                        var file = NotesAsset.Create(name, format == NotesFormat.Png ? "image/png" : "image/jpeg", bytes);
                        Guid imagePage = Guid.NewGuid();
                        return new NotesImportPreview(format, title, imagePage, [new(Guid.NewGuid(), imagePage,
                            ImageBounds(image, 40), new NotesImage(file.Id, name))], [file], [profile.Description]);
                }
            }
            catch (Exception e) when (e is InvalidDataException or IOException or JsonException or ArgumentException or
                FormatException or OverflowException or NotSupportedException or InvalidOperationException)
            {
                return new NotesImportPreview(format, name, e is InvalidDataException ? e.Message : "文件格式无效或内容不受支持，未导入任何内容。");
            }
        }, token);

        Task<NotesImportPreview> Rejected(string message) => Task.FromResult(new NotesImportPreview(format, name, message));
    }

    /// <summary>Associates host-rendered PNGs with the original PDF without copying it for each page.</summary>
    public static NotesImportPreview AddPdfPrintout(NotesImportPreview source, int pageCount,
        IReadOnlyList<ReadOnlyMemory<byte>> pageImages, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(pageImages);
        if (source.Report is not { CanProceed: true, Format: NotesFormat.Pdf } || source.Files.Length != 1 ||
            source.Files[0].MediaType != "application/pdf") throw new ArgumentException("请选择原始 PDF 导入预览。", nameof(source));
        if (pageImages.Count is < 1 or > 24 || pageCount < pageImages.Count)
            throw new ArgumentOutOfRangeException(nameof(pageCount), "打印稿支持前 1 到 24 页。");
        var original = source.Files[0];
        var assets = source.Files.ToBuilder();
        var cards = ImmutableArray.CreateBuilder<NotesObject>();
        double top = 40;
        long length = original.Bytes.Length;
        for (int i = 0; i < pageImages.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var image = pageImages[i].Span;
            if ((length += image.Length) > NotesValidation.MaximumTotalAssets)
                throw new InvalidDataException("PDF 和打印稿超过 32 MiB，请减少预览页数。");
            if (!image.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw new InvalidDataException("打印稿预览应为 PNG。");
            var raster = RasterAsset.Read(image);
            var preview = NotesAsset.Create($"page-{i + 1}.png", "image/png", image);
            var bounds = ImageBounds(raster, top);
            top += bounds.Height + 20;
            var label = $"PDF 第 {i + 1} 页 · 共 {pageCount} 页";
            cards.Add(new(Guid.NewGuid(), source.PageId, bounds, new NotesAttachment(original.Id, label, preview.Id)));
            assets.Add(preview);
        }
        var summary = pageCount == pageImages.Count ? $"生成全部 {pageCount} 页打印稿。" :
            $"仅预览前 {pageImages.Count} 页，共 {pageCount} 页。其余页面保留在原 PDF 中。";
        return new(NotesFormat.Pdf, source.Report.Title, source.PageId, cards.ToImmutable(), assets.ToImmutable(),
            [summary, "每张预览可单独移动，共用一份原始 PDF。原文、表单与批注不会转换为可编辑对象。"]);
    }

    private static NotesBounds ImageBounds(RasterAsset image, double top)
    {
        double factor = Math.Min(1, Math.Min(612d / image.PixelWidth, 720d / image.PixelHeight));
        return new(42, top, Math.Max(210, image.PixelWidth * factor + 24), Math.Max(124, image.PixelHeight * factor + 62));
    }
}
