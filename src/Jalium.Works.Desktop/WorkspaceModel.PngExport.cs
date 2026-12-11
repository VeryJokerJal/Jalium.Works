using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Threading;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;
using Microsoft.Win32;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private async Task ExportSourcePreviewPngAsync(string? sourcePath, DocumentSnapshot snapshot,
        Window owner, int page, PdfReadAccess? access, CancellationToken previewToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, previewToken);
        var token = operation.Token;
        try
        {
            var paper = await PdfSdk.GetSourcePngPageSizeAsync(snapshot, page, access, token);
            await ExportPreviewPngAsync(sourcePath, owner, snapshot.Revision, new(page), paper.Width, paper.Height,
                (options, cancellation) => PdfSdk.PreflightSourcePagePngAsync(snapshot, options, access, cancellation),
                (output, plan, cancellation) => PdfSdk.ExportSourcePagePngWithPreflightAsync(snapshot, output,
                    plan, overwrite: true, access, cancellation), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task ExportPreviewPngAsync(string? sourcePath, Window owner, long revision, PngPageOptions initial,
        double pageWidth, double pageHeight, Func<PngPageOptions, CancellationToken, Task<PngPagePreflight>> preflight,
        Func<string, PngPagePreflight, CancellationToken, Task<PngPageReceipt>> write, CancellationToken previewToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, previewToken);
        var token = operation.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            var setup = new PngExportSetup(revision, initial, pageWidth, pageHeight);
            var plan = await RequestPreviewPngAsync(owner, setup, preflight, token);
            if (plan is null) return;

            token.ThrowIfCancellationRequested();
            var image = plan.Image;
            var picker = new SaveFileDialog
            {
                Title = $"导出第 {image.PageNumber} 页 · {image.PixelWidth:N0} × {image.PixelHeight:N0} 像素",
                DefaultExt = ".png", Filter = "PNG 图像 (*.png)|*.png", InitialDirectory = DialogDirectory(sourcePath)
            };
            if (picker.ShowDialog(owner) != true) return;

            token.ThrowIfCancellationRequested();
            var output = Path.GetFullPath(picker.FileName);
            if (!string.Equals(Path.GetExtension(output), ".png", StringComparison.OrdinalIgnoreCase) ||
                (sourcePath is not null && SamePath(sourcePath, output)) ||
                _group.Tabs.Any(other => other.Session.Path is { } path && SamePath(path, output)))
                throw new IOException("请选择单独的 .png 输出路径。");
            var result = await write(output, plan, token);
            token.ThrowIfCancellationRequested();
            Inform($"已导出「{Path.GetFileName(output)}」，{result.PixelWidth} × {result.PixelHeight} 像素。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task<PngPagePreflight?> RequestPreviewPngAsync(Window owner, PngExportSetup setup,
        Func<PngPageOptions, CancellationToken, Task<PngPagePreflight>> preflight, CancellationToken token)
    {
        using var checks = new LatestUiRequest();
        (PngPageOptions Options, PngPagePreflight Plan)? approval = null;
        const string continueLabel = "选择保存位置";
        var dialog = new ContentDialog
        {
            Title = "导出 PNG", Content = setup, MinWidth = 520, MaxWidth = 630,
            PrimaryButtonText = continueLabel, CloseButtonText = "取消",
            IsPrimaryButtonEnabled = false, DefaultButton = ContentDialogButton.Primary
        };

        setup.OptionsChanged += (_, _) => _ = CheckAsync();
        dialog.Opened += (_, _) =>
        {
            _ = dialog.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (dialog.IsVisible) setup.FocusResolution();
            });
            _ = CheckAsync();
        };
        dialog.Closed += (_, _) => checks.Cancel();
        dialog.PrimaryButtonClick += (sender, e) =>
        {
            if (approval is { } approved && setup.TryPrepare(out var selected) && selected == approved.Options) return;
            e.Cancel = true;
            _ = CheckAsync();
        };
        using var hideOnCancel = token.Register(() => owner.Dispatcher.BeginInvoke(dialog.Hide));

        var result = await WorksWindow.ShowContentDialogAsync(owner, dialog);
        return result == ContentDialogResult.Primary ? approval?.Plan : null;

        async Task CheckAsync()
        {
            using var request = checks.Begin();
            if (request is null || token.IsCancellationRequested) return;
            approval = null;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.PrimaryButtonText = continueLabel;
            setup.ShowPreflightError(null);
            if (!setup.TryPrepare(out var options)) return;

            dialog.PrimaryButtonText = "正在检查…";
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(token, request.Token);
            try
            {
                await Task.Delay(180, pending.Token);
                var plan = await preflight(options, pending.Token);
                if (!request.IsCurrent || pending.IsCancellationRequested) return;
                approval = (options, plan);
                dialog.PrimaryButtonText = continueLabel;
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!request.IsCurrent || pending.IsCancellationRequested) return;
                setup.ShowPreflightError(error.Message);
                dialog.PrimaryButtonText = "重试检查";
                dialog.IsPrimaryButtonEnabled = true;
            }
        }
    }
}
