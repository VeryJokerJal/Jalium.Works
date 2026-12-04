#if WINDOWS
using Jalium.UI;
using Jalium.UI.Media.Imaging;

namespace Jalium.Works.Pdf;

internal static class WindowsPrintJob
{
    internal static async Task<int> PrintAsync(nint owner, string title, int pageCount, int current,
        Func<int, CancellationToken, Task<Size>> getPageSize,
        Func<int, int, int, CancellationToken, Task<DecodedImage>> renderPage,
        bool highQuality, Func<bool> isCurrent, CancellationToken token)
    {
        var source = await getPageSize(current, token);
        if (!isCurrent()) return 0;
        token.ThrowIfCancellationRequested();
        using var device = WindowsPrintDevice.ShowDialog(owner, new(source.Width, source.Height), pageCount, current);
        if (device is null || !isCurrent()) return 0;
        token.ThrowIfCancellationRequested();
        if (!device.BeginDocument(title)) return 0;

        var metrics = device.Metrics;
        int count = 0;
        foreach (int page in device.Pages)
        {
            token.ThrowIfCancellationRequested();
            var size = page == current ? source : await getPageSize(page, token);
            var placement = metrics.Place(new(size.Width, size.Height));
            var (width, height) = metrics.RasterSize(placement, highQuality);
            var raster = await renderPage(page, width, height, token);
            token.ThrowIfCancellationRequested();
            PrintRaster(device, placement, raster);
            count++;
        }
        device.EndDocument();
        return count;
    }

    private static void PrintRaster(WindowsPrintDevice device, PrinterPagePlacement placement, DecodedImage raster)
    {
        if (raster.Format != NativePixelFormat.Bgra8)
            throw new InvalidDataException("打印位图像素格式无效。");
        int rowBytes = checked(raster.Width * 4);
        int size = checked(rowBytes * raster.Height);
        var pixels = raster.Pixels.Span;
        if (raster.Stride == rowBytes)
        {
            device.PrintPage(placement, raster.Width, raster.Height, pixels[..size]);
            return;
        }
        var tightlyPacked = new byte[size];
        for (int row = 0; row < raster.Height; row++)
            pixels.Slice(row * raster.Stride, rowBytes).CopyTo(tightlyPacked.AsSpan(row * rowBytes));
        device.PrintPage(placement, raster.Width, raster.Height, tightlyPacked);
    }
}
#endif
