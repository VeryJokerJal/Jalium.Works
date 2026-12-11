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
        PresentationPrintJob? job = null;
        double dpi = 0;
        while (true)
        {
            var setup = new PresentationPrintSetup();
            setup.Configure(snapshot, tab.PresentationPrint?.Options, tab.PresentationPrint?.Dpi ?? 300);
            var dialog = new ContentDialog
            {
                Title = "演示文稿打印", Content = setup, MaxWidth = 700, MinWidth = 475,
                PrimaryButtonText = "预览", SecondaryButtonText = tab.Session.IsReadOnly ? "" : "讲义母版",
                CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
            };
            dialog.PrimaryButtonClick += (_, e) => e.Cancel = !setup.TryPrepare(out job, out dpi);
            var result = await _window.ShowContentDialogAsync(dialog);
            if (_closing || _lifetime.IsCancellationRequested || !Tabs.Contains(tab)) return;
            if (result != ContentDialogResult.Secondary)
            {
                if (result != ContentDialogResult.Primary || job is null) return;
                break;
            }
            await EditHandoutMasterAsync(tab);
            if (_closing || _lifetime.IsCancellationRequested || !Tabs.Contains(tab)) return;
            snapshot = tab.Session.Snapshot;
        }

        tab.PresentationPrint = (job.Options, dpi);
        var sourcePath = tab.Session.Path;
        var title = tab.Title;
        const double millimetersPerPoint = 25.4 / 72;
        string color = job.Options.Color switch
        {
            PresentationPrintColor.Grayscale => "灰度",
            PresentationPrintColor.BlackAndWhite => "纯黑白",
            _ => "彩色"
        };
        string layout = job.Options.Layout switch
        {
            PresentationPrintLayout.Notes => "备注页",
            PresentationPrintLayout.Handouts => $"讲义 · 每页 {job.Options.SlidesPerHandout} 张",
            _ => "整页幻灯片"
        };
        string details = $"{layout} · {job.Paper.Width * millimetersPerPoint:0.##} × {job.Paper.Height * millimetersPerPoint:0.##} mm · {color} · {job.PageCount} 页 · PNG {dpi:0.##} DPI";
        var preview = PrintPreviewWindow.ForPresentation(_window, title, job, Inform,
            (owner, page, token) => PrintPreparedPagesAsync(owner, title, job.PageCount, page,
                _ => PrintPageSize(job.Paper.Width, job.Paper.Height), job.RenderPrintPageAsync, token),
            (owner, page, token) => ExportPreviewPngAsync(sourcePath, owner, job.Revision, new(page, dpi),
                job.Paper.Width, job.Paper.Height, job.PreflightPagePngAsync,
                (output, plan, cancellation) => job.ExportPagePngWithPreflightAsync(output, plan, overwrite: true, cancellation), token),
            (owner, token) => SavePrintPdfAsync(sourcePath, owner, cancellation => job.RenderPdfAsync(title, cancellation), token), details);
        preview.Show();
    }

    private async Task EditHandoutMasterAsync(DocumentTab tab)
    {
        if (tab.Session.IsReadOnly || tab.Session.Snapshot.Document is not PresentationDocument original) return;

        var editor = new PresentationHandoutMasterEditor();
        editor.Configure(original);
        var dialog = new ContentDialog
        {
            Title = "讲义母版", Content = editor, MaxWidth = 620, MinWidth = 440,
            PrimaryButtonText = "应用母版", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        PresentationPrintMaster? master = null;
        dialog.PrimaryButtonClick += (_, e) => e.Cancel = !editor.TryPrepare(out master);
        if (await _window.ShowContentDialogAsync(dialog) != ContentDialogResult.Primary || master is null ||
            !Tabs.Contains(tab) || _closing || _lifetime.IsCancellationRequested) return;

        if (tab.Session.Snapshot.Document is not PresentationDocument current || original.HandoutMaster != current.HandoutMaster)
            throw new EditConflictException("讲义母版已更新，请重新打开后再编辑。");
        tab.Session.Execute(new SetPresentationHandoutMaster(master), "Desktop");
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
