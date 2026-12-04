using Jalium.UI;
#if !WINDOWS
using Jalium.UI.Controls;
using Jalium.UI.Threading;
#endif

namespace Jalium.Works.Pdf;

public partial class PdfReader
{
    internal async Task PrintAsync(string title, CancellationToken token)
    {
        if (_pdf is not { } input) return;
        if (_access?.Info.MayPrint != true)
        {
            Report?.Invoke("当前 PDF 权限禁止打印。");
            return;
        }

        try
        {
            using var lease = input.Retain();
#if WINDOWS
            nint owner = (Window.GetWindow(this) ?? Application.Current?.MainWindow)?.Handle ?? 0;
            int count = await WindowsPrintJob.PrintAsync(owner, title, input.PageCount, _page,
                input.GetPrintPageSizeAsync, input.RenderPrinterPageAsync, input.MayPrintHighQuality,
                () => !_disposed && ReferenceEquals(input, _pdf), token);
            if (count > 0 && !_disposed) Report?.Invoke($"已向打印队列提交 {count} 页。");
#else
            await Dispatcher.InvokeAsync(() =>
            {
                var dialog = new PrintDialog
                {
                    MinPage = 1, MaxPage = (uint)input.PageCount, PageRange = new PageRange(1, input.PageCount)
                };
                if (dialog.ShowDialog() != true || !ReferenceEquals(input, _pdf)) return;
                token.ThrowIfCancellationRequested();
                using var output = new FixedPagePrintPaginator(input.PageCount, page =>
                {
                    token.ThrowIfCancellationRequested();
                    var frame = input.RenderPrintAsync(page).GetAwaiter().GetResult();
                    return (frame.DisplaySize, frame.Image);
                });
                dialog.PrintDocument(output, title);
            }, DispatcherPriority.Normal, token).Task;
#endif
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { if (!_disposed) Report?.Invoke(error.Message); }
    }
}
