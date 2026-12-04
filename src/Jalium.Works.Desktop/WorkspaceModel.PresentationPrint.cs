using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.PowerPoint;
using Microsoft.Win32;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private async Task PreviewPresentationAsync(DocumentTab tab, DocumentSnapshot snapshot)
    {
        var setup = new PresentationPrintSetup();
        setup.Configure(snapshot, tab.PresentationPrint?.Options, tab.PresentationPrint?.Dpi ?? 300);
        var dialog = new ContentDialog
        {
            Title = "演示文稿打印", Content = setup, MaxWidth = 670, MinWidth = 440,
            PrimaryButtonText = "预览", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        PresentationPrintJob? job = null;
        double dpi = 0;
        dialog.PrimaryButtonClick += (_, e) => e.Cancel = !setup.TryPrepare(out job, out dpi);
        if (await _window.ShowContentDialogAsync(dialog) != ContentDialogResult.Primary || job is null ||
            _closing || _lifetime.IsCancellationRequested || !Tabs.Contains(tab))
            return;

        tab.PresentationPrint = (job.Options, dpi);
        var sourcePath = tab.Session.Path;
        var pdf = await job.RenderPdfAsync(tab.Title, _lifetime.Token);
        if (_closing || _lifetime.IsCancellationRequested || !Tabs.Contains(tab)) return;
        const double millimetersPerPoint = 25.4 / 72;
        string color = job.Options.Color switch
        {
            PresentationPrintColor.Grayscale => "灰度",
            PresentationPrintColor.BlackAndWhite => "纯黑白",
            _ => "彩色"
        };
        string details = $"{job.Paper.Width * millimetersPerPoint:0.##} × {job.Paper.Height * millimetersPerPoint:0.##} mm · {color} · {job.PageCount} 页 · PNG {dpi:0.##} DPI";
        var preview = PrintPreviewWindow.ForPdf(_window, tab.Title, pdf.Bytes, Inform,
            (owner, page, token) => ExportPreviewPngAsync(sourcePath, owner, page,
                (output, cancellation) => job.ExportPagePngAsync(output, new(page, dpi), overwrite: true, cancellation), token),
            (owner, token) => SavePrintPdfAsync(sourcePath, owner, _ => Task.FromResult(pdf), token), details);
        preview.Show();
    }

    private async Task SavePrintPdfAsync(string? sourcePath, Window owner, Func<CancellationToken, Task<PdfArtifact>> render,
        CancellationToken previewToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, previewToken);
        var token = operation.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            var picker = new SaveFileDialog
            {
                Title = "另存打印 PDF", DefaultExt = ".pdf", Filter = "PDF 文档 (*.pdf)|*.pdf",
                InitialDirectory = DialogDirectory(sourcePath)
            };
            if (picker.ShowDialog(owner) != true) return;
            token.ThrowIfCancellationRequested();
            var output = Path.GetFullPath(picker.FileName);
            if (!string.Equals(Path.GetExtension(output), ".pdf", StringComparison.OrdinalIgnoreCase) ||
                _group.Tabs.Any(other => other.Session.Path is { } path && SamePath(path, output)))
                throw new IOException("请选择单独的 .pdf 输出路径。");
            var pdf = await render(token);
            await AtomicFile.WriteAsync(output, pdf.Bytes, overwrite: true, token);
            token.ThrowIfCancellationRequested();
            Inform($"已保存「{Path.GetFileName(output)}」，共 {pdf.PageCount} 页。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
