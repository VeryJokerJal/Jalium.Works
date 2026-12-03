using System.Collections.Immutable;
using Jalium.Works.Engine;
using PdfModel = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Output;

public static partial class PdfPageComposer
{
    public static Task<int> GetPageCountAsync(PdfModel source, CancellationToken token = default)
        => Task.Run(() => ReadPageTree(source, token).Count, token);

    private static (int Count, bool Signed) ReadPageTree(PdfModel source, CancellationToken token)
    {
        if (source.Bytes.IsDefaultOrEmpty || source.Bytes.Length > MaximumBytes)
            throw new InvalidDataException("PDF 输入无效或超过整理资源预算。");
        if (NativePdfStructure.TryReadPageCount(source.Bytes.AsMemory(), out int count, out bool encrypted, out bool signed, token))
            return (count, signed);
        if (encrypted) throw ProtectedComposition();
        throw new InvalidDataException("PDF 结构无效或超出页数读取支持范围。");
    }

    public static Task<PdfPageComposition> ComposeAsync(ImmutableArray<PdfModel> sources,
        ImmutableArray<PdfPagePlacement> pages, string title, bool allowLoss = false, CancellationToken token = default)
        => Task.Run(() => Compose(sources, pages, title, allowLoss, token), token);

    /// <summary>Rebuilds an unsigned page-only preview using the excerpt writer.</summary>
    public static Task<PdfModel> CreatePagePreviewAsync(PdfModel source, CancellationToken token = default) =>
        Task.Run(() =>
        {
            int count = ReadPageTree(source, token).Count;
            if (count is < 1 or > MaximumPages) throw new InvalidDataException("预览页数超出预算。");
            var pages = Enumerable.Range(1, count).Select(page => new PdfPagePlacement(0, page)).ToImmutableArray();
            if (!NativePdfStructure.TryComposePages([source], pages, "共享文件预览", out var preview, token,
                allowLoss: true, pagePreview: true))
                throw new NotSupportedException("此 PDF 的页面资源无法生成共享预览。");
            return preview.Document;
        }, token);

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

        if (NativePdfStructure.TryComposePages(sources, pages, title, out var managed, token, allowLoss))
            return managed;

        // A verified page tree is enough to copy the original file when the request edits no pages.
        var trees = sources.Select(source => ReadPageTree(source, token)).ToArray();
        foreach (var page in pages)
            if (page.PageNumber > trees[page.SourceIndex].Count)
                throw new ArgumentOutOfRangeException(nameof(pages), $"第 {page.SourceIndex + 1} 个文件中没有第 {page.PageNumber} 页。");

        int origin = pages[0].SourceIndex;
        if (pages.Length == trees[origin].Count && !pages.Where((page, index) => page.SourceIndex != origin ||
            page.PageNumber != index + 1 || page.ClockwiseTurns != 0 || page.Crop is not null).Any())
            return new(new PdfModel(Guid.NewGuid(), sources[origin].Bytes), pages.Length, new(DocumentFormat.Pdf, []));

        if (pages.Any(page => trees[page.SourceIndex].Signed)) throw SignedComposition();
        throw new NotSupportedException("此 PDF 的页面、目录或资源结构超出整理支持范围。");
    }
}
