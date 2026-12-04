using Jalium.UI;
using Jalium.UI.Media.Imaging;
#if !WINDOWS
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Media;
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
            await PrintOnWindowsAsync(input, title, token);
#else
            await Dispatcher.InvokeAsync(() =>
            {
                var dialog = new PrintDialog
                {
                    MinPage = 1, MaxPage = (uint)input.PageCount, PageRange = new PageRange(1, input.PageCount)
                };
                if (dialog.ShowDialog() != true || !ReferenceEquals(input, _pdf)) return;
                token.ThrowIfCancellationRequested();
                using var output = new PdfPrintPaginator(input);
                dialog.PrintDocument(output, title);
            }, DispatcherPriority.Normal, token).Task;
#endif
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { if (!_disposed) Report?.Invoke(error.Message); }
    }

#if WINDOWS
    private async Task PrintOnWindowsAsync(FixedPdfPages input, string title, CancellationToken token)
    {
        int current = _page;
        var source = await input.GetPrintPageSizeAsync(current, token);
        if (_disposed || !ReferenceEquals(input, _pdf)) return;
        token.ThrowIfCancellationRequested();
        nint owner = (Window.GetWindow(this) ?? Application.Current?.MainWindow)?.Handle ?? 0;
        using var device = WindowsPrintDevice.ShowDialog(owner, new(source.Width, source.Height), input.PageCount, current);
        if (device is null || _disposed || !ReferenceEquals(input, _pdf)) return;
        token.ThrowIfCancellationRequested();
        if (!device.BeginDocument(title)) return;

        var metrics = device.Metrics;
        int count = 0;
        foreach (int page in device.Pages)
        {
            token.ThrowIfCancellationRequested();
            var size = page == current ? source : await input.GetPrintPageSizeAsync(page, token);
            var placement = metrics.Place(new(size.Width, size.Height));
            var (width, height) = metrics.RasterSize(placement, input.MayPrintHighQuality);
            var raster = await input.RenderPrinterPageAsync(page, width, height, token);
            token.ThrowIfCancellationRequested();
            PrintRaster(device, placement, raster);
            count++;
        }

        device.EndDocument();
        if (!_disposed) Report?.Invoke($"已向打印队列提交 {count} 页。");
    }

    private static void PrintRaster(WindowsPrintDevice device, PrinterPagePlacement placement, DecodedImage raster)
    {
        if (raster.Format != NativePixelFormat.Bgra8)
            throw new InvalidDataException("系统返回了不支持的打印位图像素格式。");
        int rowBytes = checked(raster.Width * 4);
        var pixels = raster.Pixels.Span;
        if (raster.Stride == rowBytes)
        {
            device.PrintPage(placement, raster.Width, raster.Height, pixels[..checked(rowBytes * raster.Height)]);
            return;
        }

        var tightlyPacked = new byte[checked(rowBytes * raster.Height)];
        for (int row = 0; row < raster.Height; row++)
            pixels.Slice(row * raster.Stride, rowBytes).CopyTo(tightlyPacked.AsSpan(row * rowBytes));
        device.PrintPage(placement, raster.Width, raster.Height, tightlyPacked);
    }
#else
    private sealed class PdfPrintPaginator(FixedPdfPages input) : DocumentPaginator, IDocumentPaginatorSource, IDisposable
    {
        private BitmapImage? _current;
        public override bool IsPageCountValid => true;
        public override int PageCount => input.PageCount;
        public override Size PageSize { get; set; }
        public override IDocumentPaginatorSource Source => this;
        public DocumentPaginator DocumentPaginator => this;

        public override DocumentPage GetPage(int pageNumber)
        {
            if (pageNumber < 0 || pageNumber >= PageCount) return DocumentPage.Missing;
            var frame = input.RenderPrintAsync(pageNumber).GetAwaiter().GetResult();
            _current?.Dispose();
            _current = BitmapImage.FromDecodedImage(frame.Image);
            var drawing = new DrawingVisual();
            var bounds = new Rect(new Point(0, 0), frame.DisplaySize);
            using (var context = drawing.RenderOpen())
                context.DrawImage(_current, bounds);
            return new DocumentPage(drawing, frame.DisplaySize, bounds, bounds);
        }

        public void Dispose() => _current?.Dispose();
    }
#endif
}
