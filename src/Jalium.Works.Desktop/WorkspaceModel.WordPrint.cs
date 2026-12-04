using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Pdf;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private async Task PreviewWordAsync(DocumentTab tab, DocumentSnapshot snapshot)
    {
        var openPage = (tab.Editor as WordEditor)?.GetOpenPagePreview(snapshot);
        var preview = openPage?.Preview ?? await WordSdk.BuildPagePreviewAsync(snapshot, _lifetime.Token);
        if (_closing || _lifetime.IsCancellationRequested || !Tabs.Contains(tab)) return;

        var title = tab.Title;
        var sourcePath = tab.Session.Path;
        var job = preview.CreatePrintJob();
        var pageView = new WordPageView();
        var setup = new WordPrintSetup();
        pageView.SetResourceReference(FrameworkElement.StyleProperty, "Works.WordPrintPage");
        pageView.ShowPreparedPreview(job, openPage?.PageNumber ?? 1);
        var window = new PrintPreviewWindow(_window, title, pageView, () => pageView.CurrentPageNumber,
            (owner, page, token) => PrintWordAsync(owner, job, page, title, token), Inform,
            (owner, page, token) => ExportPreviewPngAsync(sourcePath, owner, page,
                (output, cancellation) => job.ExportPagePngAsync(output, new(page), overwrite: true, cancellation), token),
            (owner, token) => SavePrintPdfAsync(sourcePath, owner, cancellation => job.RenderPdfAsync(title, cancellation), token),
            layoutSettings: setup);
        setup.Configure(preview, updated =>
        {
            var side = job.Sides[pageView.CurrentPageNumber - 1];
            int? sourcePage = side.Slots.FirstOrDefault(slot => slot.SourcePage.HasValue)?.SourcePage;
            int next = sourcePage is { } page ? updated.SideForSourcePage(page) ?? 1 : 1;
            job = updated;
            pageView.ShowPreparedPreview(job, next);
            string sourceLabel = job.ShowsRevisionMarks ? "标记版" : "原文";
            window.SetOutputDetails(job.IsOriginalLayout ? null : $"{sourceLabel} · {job.SourcePages.Length:N0} 页 · {job.SideCount:N0} 个纸面");
            pageView.Focus();
        }, window.SetLayoutPlanning);
        pageView.Dismissed += (_, _) => window.Close();
        window.Shown += (_, _) => pageView.Focus();
        window.Show();
    }

    private async Task PrintWordAsync(Window owner, WordPrintJob job, int pageNumber, string title,
        CancellationToken previewToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, previewToken);
        var token = operation.Token;
        token.ThrowIfCancellationRequested();
#if WINDOWS
        int count = await WindowsPrintJob.PrintAsync(owner.Handle, title, job.SideCount, pageNumber - 1,
            (page, _) => Task.FromResult(PrintPageSize(job.Sides[page].Paper)),
            async (page, width, height, cancellation) =>
            {
                var raster = await job.RenderPrintPageAsync(page + 1, width, height, cancellation).ConfigureAwait(false);
                var pixels = raster.Pixels;
                for (int offset = 0; offset < pixels.Length; offset += 4)
                    (pixels[offset], pixels[offset + 2]) = (pixels[offset + 2], pixels[offset]);
                cancellation.ThrowIfCancellationRequested();
                return new DecodedImage(pixels, raster.Width, raster.Height, raster.Width * 4, NativePixelFormat.Bgra8);
            }, highQuality: true, () => !token.IsCancellationRequested, token);
        if (count > 0) Inform($"已向打印队列提交 {count} 个纸面。");
#else
        var dialog = new PrintDialog
        {
            MinPage = 1,
            MaxPage = (uint)job.SideCount,
            PageRange = new PageRange(pageNumber, pageNumber),
            CurrentPageEnabled = true
        };
        if (dialog.ShowDialog() != true) return;
        token.ThrowIfCancellationRequested();
        using var pages = new FixedPagePrintPaginator(job.SideCount, index =>
        {
            var size = PrintPageSize(job.Sides[index].Paper);
            var raster = job.RenderPrintPageAsync(index + 1, (int)Math.Ceiling(size.Width),
                (int)Math.Ceiling(size.Height), token).GetAwaiter().GetResult();
            return (size, new DecodedImage(raster.Pixels, raster.Width, raster.Height, raster.Width * 4, NativePixelFormat.Rgba8));
        });
        dialog.PrintDocument(pages, title);
        await Task.CompletedTask;
#endif
    }

    private static Size PrintPageSize(WordPrintPaper paper)
    {
        const double dipsPerPoint = 96d / 72;
        return new(paper.Width * dipsPerPoint, paper.Height * dipsPerPoint);
    }
}
