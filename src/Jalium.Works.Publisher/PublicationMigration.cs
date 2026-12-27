using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Publisher;

public enum PublicationImportFormat { Unrecognized, Legacy22, OfficeArt2C }
public enum PublicationImportSeverity { Note, Loss, Blocked }

/// <summary>Page is the one-based reconstructed page, if known. Locations never include input text or local paths.</summary>
public sealed record PublicationImportIssue(PublicationImportSeverity Severity, string Code, string Location,
    string Message, int? Page = null)
{
    /// <summary>Optional display-only image attached to an unresolved, visible object. Never inserted into a copy.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public RasterAsset? Preview { get; internal init; }

    public bool IsOmitted => Severity == PublicationImportSeverity.Blocked || Code is
        "PUB-STORAGE" or "PUB-QUILL" or "PUB-PICTURES" or "PUB-CHILD" or "PUB-NO-MASTER" or "PUB-OBJECT" or
        "PUB-HIDDEN" or "PUB-UNSUPPORTED" or "PUB-ANCHOR" or "PUB-NO-STORY" or "PUB-IMAGE" or "PUB-DRAWING" or
        "PUB-DETACHED" or "PUB-UNASSIGNED";
}

/// <summary>An inert review. The file thumbnail, reconstructed pages and loss report are separate resources.</summary>
public sealed class PublicationMigration
{
    internal PublicationMigration(PublicationImportFormat format, RasterAsset? thumbnail, PresentationDocument? document,
        IEnumerable<PublicationImportIssue> issues)
    {
        Format = format;
        OriginalThumbnail = thumbnail;
        Document = document;
        Issues = [.. issues.OrderByDescending(issue => issue.Severity).ThenByDescending(issue => issue.IsOmitted)
            .ThenBy(issue => issue.Page ?? int.MaxValue)];
        Omitted = [.. Issues.Where(issue => issue.IsOmitted)];
    }

    internal PresentationDocument? Document { get; }
    public PublicationImportFormat Format { get; }
    public RasterAsset? OriginalThumbnail { get; }
    public ImmutableArray<PublicationImportIssue> Issues { get; }
    public ImmutableArray<PublicationImportIssue> Omitted { get; }
    public int PageCount => Document?.Slides.Length ?? 0;
    public int TextBoxCount => Document?.Slides.Sum(page => page.Objects.Count(item => item.Kind == SlideObjectKind.Text)) ?? 0;
    public int TableCount => Document?.Slides.Sum(page => page.Objects.Count(item => item.Kind == SlideObjectKind.Table)) ?? 0;
    public int PictureCount => Document?.Slides.Sum(page => page.Objects.Count(item => item.Kind == SlideObjectKind.Image && !item.IsDecorative)) ?? 0;
    public bool CanExport => Document is not null && Issues.All(issue => issue.Severity != PublicationImportSeverity.Blocked);
    public bool RequiresConfirmation => Issues.Any(issue => issue.Severity == PublicationImportSeverity.Loss);

    public string GetReport()
    {
        var report = new StringBuilder().AppendLine($"Jalium Works · PUB 迁移报告 · {Format}")
            .AppendLine($"重建 {PageCount} 页，{TextBoxCount} 个文字框，{TableCount} 个表格，{PictureCount} 张图片。")
            .AppendLine(OriginalThumbnail is { } thumb
                ? $"原文件缩略图 {thumb.PixelWidth} × {thumb.PixelHeight} 像素，仅作参考。" : "没有可用的原文件缩略图。");
        foreach (var item in Issues)
        {
            string severity = item.Severity switch
            {
                PublicationImportSeverity.Loss => item.IsOmitted ? "未恢复" : "损失",
                PublicationImportSeverity.Blocked => "阻止",
                _ => "提示"
            };
            report.Append($"[{severity}] {item.Code} · ");
            if (item.Page is int page) report.Append($"重建页 {page} · ");
            report.AppendLine($"{item.Location} · {item.Message}" + (item.Preview is null ? "" : "（可在预览中查看此对象的内嵌图）"));
        }
        return report.ToString();
    }

    public Task SaveReportAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("迁移报告请保存为新的 .txt 文件。", nameof(path));
        return AtomicFile.WriteAsync(path, Encoding.UTF8.GetBytes(GetReport()), false, token);
    }

    public Task<PngPageReceipt> RenderPreviewAsync(Stream output, int page = 1, double dpi = 96, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (Document is null) throw new InvalidOperationException("没有可预览的重建页。");
        if (page < 1 || page > PageCount) throw new ArgumentOutOfRangeException(nameof(page));
        return DocumentOutput.RenderPagePngAsync(new(0, Document), output, new(page, dpi), token);
    }

    public PresentationDocument CreatePresentation(bool acceptLoss = false)
    {
        if (Document is null || !CanExport) throw new InvalidOperationException("此文件只能检查预览和报告。");
        if (RequiresConfirmation && !acceptLoss) throw new InvalidOperationException("请先确认 PUB 迁移中的版面和内容损失。");
        return Document with { Id = Guid.NewGuid() };
    }

    public WorksSession CreateEditableCopy(bool acceptLoss = false) => WorksSdk.FromDocument(CreatePresentation(acceptLoss));

    public Task<PdfPressResult> RenderPdfAsync(bool acceptLoss = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return DocumentOutput.RenderPressPdfAsync(new(0, CreatePresentation(acceptLoss)), "PUB 迁移副本",
            new PdfPressOptions(), cancellationToken: token);
    }
}

public static partial class PublisherSdk
{
    public const int MaximumLegacyFileBytes = 64 * 1024 * 1024;

    public static PublicationMigration PreviewMigration(ReadOnlyMemory<byte> source, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (source.Length > MaximumLegacyFileBytes) throw new InvalidDataException("旧版 PUB 文件超过 64 MB。");
        return new LegacyPublicationReader(token).ReadOwned(source.ToArray());
    }

    public static async Task<PublicationMigration> PreviewMigrationAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.GetExtension(path).Equals(".pub", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择旧版 .pub 文件。", nameof(path));
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaximumLegacyFileBytes) throw new InvalidDataException("旧版 PUB 文件超过 64 MB。");
        byte[] bytes = GC.AllocateUninitializedArray<byte>((int)stream.Length);
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return await Task.Run(() => new LegacyPublicationReader(token).ReadOwned(bytes), token).ConfigureAwait(false);
    }
}
