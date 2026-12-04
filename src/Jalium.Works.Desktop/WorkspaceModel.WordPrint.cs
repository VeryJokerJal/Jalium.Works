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
        var pageView = new WordPageView();
        pageView.SetResourceReference(FrameworkElement.StyleProperty, "Works.WordPrintPage");
        pageView.ShowPreparedPreview(preview, openPage?.PageNumber ?? 1);
        var window = new PrintPreviewWindow(_window, title, pageView, () => pageView.CurrentPageNumber,
            (owner, page, token) => PrintWordAsync(owner, preview, page, title, token), Inform,
            (owner, page, token) => ExportPreviewPngAsync(sourcePath, owner, page,
                (output, cancellation) => preview.ExportPagePngAsync(output, new(page), overwrite: true, cancellation), token),
            (owner, token) => SavePrintPdfAsync(sourcePath, owner, cancellation => preview.RenderPdfAsync(title, cancellation), token));
        pageView.Dismissed += (_, _) => window.Close();
        window.Shown += (_, _) => pageView.Focus();
        window.Show();
    }

    private async Task PrintWordAsync(Window owner, WordPagePreview preview, int pageNumber, string title,
        CancellationToken previewToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, previewToken);
        var token = operation.Token;
        token.ThrowIfCancellationRequested();
#if WINDOWS
        int count = await WindowsPrintJob.PrintAsync(owner.Handle, title, preview.PageCount, pageNumber - 1,
            (page, _) => Task.FromResult(PrintPageSize(preview, page + 1)),
            async (page, width, height, cancellation) =>
            {
                var raster = await preview.RenderPrintPageAsync(page + 1, width, height, cancellation).ConfigureAwait(false);
                var pixels = raster.Pixels;
                for (int offset = 0; offset < pixels.Length; offset += 4)
                    (pixels[offset], pixels[offset + 2]) = (pixels[offset + 2], pixels[offset]);
                cancellation.ThrowIfCancellationRequested();
                return new DecodedImage(pixels, raster.Width, raster.Height, raster.Width * 4, NativePixelFormat.Bgra8);
            }, highQuality: true, () => !token.IsCancellationRequested, token);
        if (count > 0) Inform($"已向打印队列提交 {count} 页。");
#else
        var dialog = new PrintDialog
        {
            MinPage = 1,
            MaxPage = (uint)preview.PageCount,
            PageRange = new PageRange(pageNumber, pageNumber),
            CurrentPageEnabled = true
        };
        if (dialog.ShowDialog() != true) return;
        token.ThrowIfCancellationRequested();
        using var pages = new FixedPagePrintPaginator(preview.PageCount, index =>
        {
            int page = index + 1;
            var size = PrintPageSize(preview, page);
            var raster = preview.RenderPrintPageAsync(page, (int)Math.Ceiling(size.Width),
                (int)Math.Ceiling(size.Height), token).GetAwaiter().GetResult();
            return (size, new DecodedImage(raster.Pixels, raster.Width, raster.Height, raster.Width * 4, NativePixelFormat.Rgba8));
        });
        dialog.PrintDocument(pages, title);
        await Task.CompletedTask;
#endif
    }

    private static Size PrintPageSize(WordPagePreview preview, int pageNumber)
    {
        const double dipsPerPoint = 96d / 72;
        var paper = preview.GetPageBounds(pageNumber);
        return new(paper.Width * dipsPerPoint, paper.Height * dipsPerPoint);
    }
}
