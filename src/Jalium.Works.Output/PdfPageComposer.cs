using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Jalium.Works.Engine;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using PdfFile = PdfSharp.Pdf.PdfDocument;
using PdfModel = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Output;

/// <summary>Insets in points against the source crop box before rotation.</summary>
public sealed record PdfCrop(double Left, double Top, double Right, double Bottom);

/// <summary>A selected source page, with a zero-based source index and a one-based page number.</summary>
public sealed record PdfPagePlacement(int SourceIndex, int PageNumber, int ClockwiseTurns = 0, PdfCrop? Crop = null);

public sealed record PdfPageComposition(PdfModel Document, int PageCount, SavePreview Compatibility);

public static class PdfPageComposer
{
    public const int MaximumPages = 500;
    public const int MaximumSources = 8;
    public const int MaximumBytes = 96 * 1024 * 1024;

    public static Task<int> GetPageCountAsync(PdfModel source, CancellationToken token = default)
        => Task.Run(() =>
        {
            if (source.Bytes.IsDefaultOrEmpty || source.Bytes.Length > MaximumBytes)
                throw new InvalidDataException("PDF 输入无效或超过整理资源预算。");
            using var document = SourcePdf.Open(source, PdfDocumentOpenMode.Import);
            return document.File.PageCount;
        }, token);

    public static Task<PdfPageComposition> ComposeAsync(ImmutableArray<PdfModel> sources,
        ImmutableArray<PdfPagePlacement> pages, string title, bool allowLoss = false, CancellationToken token = default)
        => Task.Run(() => Compose(sources, pages, title, allowLoss, token), token);

    private static PdfPageComposition Compose(ImmutableArray<PdfModel> sources, ImmutableArray<PdfPagePlacement> pages,
        string title, bool allowLoss, CancellationToken token)
    {
        if (sources.IsDefaultOrEmpty || sources.Length > MaximumSources || pages.IsDefaultOrEmpty || pages.Length > MaximumPages)
            throw new ArgumentOutOfRangeException(nameof(pages), $"请提供 1–{MaximumSources} 份 PDF 和 1–{MaximumPages} 个输出页。");
        if (sources.Any(source => source is null || source.Bytes.IsDefaultOrEmpty) ||
            sources.Sum(source => (long)source.Bytes.Length) > MaximumBytes)
            throw new InvalidDataException("PDF 输入无效或超过整理资源预算。");
        if (pages.Any(page => page is null || page.SourceIndex < 0 || page.SourceIndex >= sources.Length ||
                page.PageNumber < 1 || page.ClockwiseTurns is < -3 or > 3) ||
            pages.Select(page => (page.SourceIndex, page.PageNumber)).Distinct().Count() != pages.Length)
            throw new ArgumentException("页码、来源、旋转值无效或页面重复。", nameof(pages));

        var documents = new List<SourcePdf>(sources.Length);
        try
        {
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                documents.Add(SourcePdf.Open(source, PdfDocumentOpenMode.Import));
            }
            foreach (var placement in pages)
            {
                var source = documents[placement.SourceIndex].File;
                if (placement.PageNumber > source.PageCount)
                    throw new ArgumentOutOfRangeException(nameof(pages), $"第 {placement.SourceIndex + 1} 个文件中没有第 {placement.PageNumber} 页。");
                if (placement.Crop is { } crop)
                    _ = CroppedBox(source.Pages[placement.PageNumber - 1], crop);
            }

            int origin = pages[0].SourceIndex;
            var original = documents[origin].File;
            bool complete = pages.Length == original.PageCount && pages.All(page => page.SourceIndex == origin);
            bool reordered = pages.Where((page, index) => page.PageNumber != index + 1).Any();
            bool transformed = pages.Any(page => page.ClockwiseTurns != 0 || page.Crop is not null);
            if (complete && !reordered && !transformed)
                return new(new PdfModel(Guid.NewGuid(), sources[origin].Bytes), pages.Length, new(DocumentFormat.Pdf, []));

            var preview = CheckCompatibility(documents, pages, complete, reordered);
            if (preview.RequiresConfirmation && !allowLoss)
                throw new CompatibilityException(preview);

            token.ThrowIfCancellationRequested();
            if (complete)
            {
                using var writable = SourcePdf.Open(sources[origin], PdfDocumentOpenMode.Modify);
                Reorder(writable.File, pages, token);
                return Write(writable.File, pages.Length, preview, token);
            }

            using var output = new PdfFile { Version = Math.Max(17, documents.Max(document => document.File.Version)) };
            output.Info.Title = string.IsNullOrWhiteSpace(title) ? "Jalium Works" : title.Trim();
            output.Info.Creator = "Jalium Works";
            if (pages.All(page => page.SourceIndex == origin))
            {
                output.Info.Author = original.Info.Author;
                output.Info.Subject = original.Info.Subject;
                output.Info.Keywords = original.Info.Keywords;
            }
            foreach (var placement in pages)
            {
                token.ThrowIfCancellationRequested();
                var page = documents[placement.SourceIndex].File.Pages[placement.PageNumber - 1];
                page.Elements.Remove("/Annots");
                Transform(output.AddPage(page), placement);
            }
            return Write(output, pages.Length, preview, token);
        }
        catch (PdfReaderException error)
        {
            throw new InvalidDataException("PDF 结构无效、受口令保护或无法整理。", error);
        }
        finally
        {
            foreach (var document in documents)
                document.Dispose();
        }
    }

    private static SavePreview CheckCompatibility(List<SourcePdf> sources, ImmutableArray<PdfPagePlacement> pages,
        bool complete, bool reordered)
    {
        var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        foreach (var selected in pages.GroupBy(page => page.SourceIndex))
        {
            var file = sources[selected.Key].File;
            var catalog = file.Internals.Catalog.Elements;
            string location = $"源文件 {selected.Key + 1}";
            void Loss(string code, string message) => notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));

            if (catalog.ContainsKey("/Perms") || catalog.GetDictionary("/AcroForm")?.Elements.GetInteger("/SigFlags") > 0)
                throw new NotSupportedException("带签名或认证权限的 PDF 无法整理。请保留签名原件。");
            if (complete)
            {
                if (reordered && catalog.ContainsKey("/PageLabels"))
                    Loss("PDF-PAGE-LABELS", "自定义页标签可能仍按原页序显示。");
                if (reordered && catalog.ContainsKey("/StructTreeRoot"))
                    Loss("PDF-STRUCTURE-ORDER", "文档的带标签阅读顺序可能仍按原页序读取。");
                continue;
            }
            if (catalog.ContainsKey("/Outlines") || catalog.ContainsKey("/Dests") || catalog.ContainsKey("/Names") || catalog.ContainsKey("/OpenAction"))
                Loss("PDF-NAVIGATION", "合并或提取会移除文档级书签、命名目的地和附件索引。");
            if (catalog.ContainsKey("/AcroForm") || selected.Any(page => file.Pages[page.PageNumber - 1].Elements.ContainsKey("/Annots")))
                Loss("PDF-ANNOTATIONS", "合并或提取会移除表单字段、批注和页面链接。");
            if (catalog.ContainsKey("/StructTreeRoot") || catalog.ContainsKey("/OCProperties") || catalog.ContainsKey("/OutputIntents") ||
                catalog.ContainsKey("/PageLabels"))
                Loss("PDF-STRUCTURE", "合并或提取可能改变标签结构、图层、颜色配置或页标签。");
            if (catalog.ContainsKey("/Metadata"))
                notices.Add(new("PDF-XMP", location, CompatibilityImpact.Limited, "输出会生成文档元数据，扩展 XMP 字段可能丢失。"));
        }
        return new SavePreview(DocumentFormat.Pdf, notices.ToImmutable());
    }

    private static void Reorder(PdfFile document, ImmutableArray<PdfPagePlacement> pages, CancellationToken token)
    {
        var order = Enumerable.Range(1, document.PageCount).ToList();
        for (int index = 0; index < pages.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var placement = pages[index];
            int oldIndex = order.IndexOf(placement.PageNumber);
            if (oldIndex != index)
            {
                document.Pages.MovePage(oldIndex, index);
                order.RemoveAt(oldIndex);
                order.Insert(index, placement.PageNumber);
            }
            Transform(document.Pages[index], placement);
        }
    }

    private static void Transform(PdfPage page, PdfPagePlacement placement)
    {
        if (placement.Crop is { } crop)
            page.CropBox = CroppedBox(page, crop);
        if (placement.ClockwiseTurns != 0)
            page.Rotate = ((page.Rotate + 90 * placement.ClockwiseTurns) % 360 + 360) % 360;
    }

    private static PdfRectangle CroppedBox(PdfPage page, PdfCrop crop)
    {
        var old = page.EffectiveCropBoxReadOnly;
        double left = old.X1 + crop.Left, bottom = old.Y1 + crop.Bottom;
        double right = old.X2 - crop.Right, top = old.Y2 - crop.Top;
        if (new[] { crop.Left, crop.Top, crop.Right, crop.Bottom }.Any(value => !double.IsFinite(value) || value < 0) ||
            right - left < 1 || top - bottom < 1)
            throw new ArgumentException("裁剪边距必须为非负数字，并至少保留 1 × 1 点。", nameof(crop));
        return new PdfRectangle(new XPoint(left, bottom), new XPoint(right, top));
    }

    private static PdfPageComposition Write(PdfFile document, int pageCount, SavePreview preview, CancellationToken token)
    {
        using var stream = new MemoryStream();
        token.ThrowIfCancellationRequested();
        document.Save(stream, false);
        token.ThrowIfCancellationRequested();
        if (stream.Length > MaximumBytes)
            throw new InvalidDataException("整理后的 PDF 超过输出预算。");
        return new(new PdfModel(Guid.NewGuid(), ImmutableCollectionsMarshal.AsImmutableArray(stream.ToArray())), pageCount, preview);
    }

    private sealed class SourcePdf(PdfFile file, Stream input) : IDisposable
    {
        internal PdfFile File { get; } = file;

        internal static SourcePdf Open(PdfModel source, PdfDocumentOpenMode mode)
        {
            var stream = new MemoryStream(ImmutableCollectionsMarshal.AsArray(source.Bytes)!, writable: false);
            try
            {
                var file = PdfReader.Open(stream, mode);
                if (PdfInputSecurity.IsEncrypted(file))
                {
                    file.Dispose();
                    throw new NotSupportedException("受保护的 PDF 无法整理。请使用具有相应权限的文档。");
                }
                return new SourcePdf(file, stream);
            }
            catch { stream.Dispose(); throw; }
        }

        public void Dispose()
        {
            File.Dispose();
            input.Dispose();
        }
    }
}
