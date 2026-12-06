#if WORKS_JALIUM_UI && !WINDOWS
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;

namespace Jalium.Works.Sdk.UI;

// The Linux desktop uses the distribution's PDF renderer. The headless Output assembly has no dependency on it.
internal sealed class FixedPdfPages(nint document, int pageCount, bool limitPrintResolution) : IDisposable
{
    private const int MaximumImagePixels = 16_000_000;
    private readonly PdfResourceLifetime _lifetime = new(new NativeDocument(document));
    private readonly SemaphoreSlim _pageGate = new(1);

    internal int PageCount { get; } = pageCount;

    internal static Task<FixedPdfPages> OpenAsync(ImmutableArray<byte> bytes, CancellationToken token)
        => OpenAsync(bytes, null, false, token);

    internal static Task<FixedPdfPages> OpenAsync(byte[] bytes, CancellationToken token)
        => Task.Run(() => OpenCore(bytes, null, false, token), token);

    internal static Task<FixedPdfPages> OpenAsync(ImmutableArray<byte> bytes, string? password, bool lowResolution, CancellationToken token)
        => Task.Run(() => OpenCore(bytes.ToArray(), password, lowResolution, token), token);

    private static FixedPdfPages OpenCore(byte[] bytes, string? password, bool lowResolution, CancellationToken token)
    {
        nint buffer = 0, error = 0, handle = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            buffer = LinuxPdfNative.NewBytes(bytes, (nuint)bytes.Length);
            if (buffer == 0) throw new InvalidOperationException("无法为 PDF 分配读取缓冲区。");
            handle = LinuxPdfNative.OpenDocument(buffer, password, out error);
            if (handle == 0) throw new InvalidDataException("系统的 PDF 渲染器无法读取此文档。");
            token.ThrowIfCancellationRequested();
            int count = LinuxPdfNative.PageCount(handle);
            if (count < 1) throw new InvalidDataException("PDF 没有可显示的页面。");
            var result = new FixedPdfPages(handle, count, lowResolution);
            handle = 0;
            return result;
        }
        catch (Exception failure) when (failure is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new PlatformNotSupportedException("在 Linux 显示 PDF 需要系统的 Poppler GLib 与 Cairo 渲染组件。", failure);
        }
        finally
        {
            if (handle != 0) LinuxPdfNative.UnrefObject(handle);
            if (error != 0) LinuxPdfNative.FreeError(error);
            if (buffer != 0) LinuxPdfNative.UnrefBytes(buffer);
        }
    }

    internal IDisposable Retain() => _lifetime.Retain();

    internal async Task<FixedPdfFrame> RenderPreviewAsync(int index, FixedPdfPreview preview, CancellationToken token)
    {
        using var lease = Retain();
        return await Task.Run(() => WithPage(index, token, (page, size) => RenderPreview(page, size, preview, token)),
            token).ConfigureAwait(false);
    }

    // The paginator retains the document for the full print job.
    internal Task<FixedPdfFrame> RenderPrintAsync(int index) =>
        Task.Run(() => WithPage(index, CancellationToken.None, RenderPrint));

    internal async Task<ReadOnlyMemory<byte>> RenderExportPngAsync(int index, double widthPoints, double heightPoints,
        int width, int height, CancellationToken token)
    {
        using var lease = Retain();
        return await Task.Run(() => WithPage<ReadOnlyMemory<byte>>(index, token, (page, size) =>
        {
            if (Math.Abs(size.Width - widthPoints) > .75 || Math.Abs(size.Height - heightPoints) > .75)
                throw new InvalidDataException($"第 {index + 1} 页的可见尺寸与裁剪框不一致，无法准确应用脱敏区域。");
            var image = Rasterize(page, size, width, height, false, token);
            var source = BitmapSource.Create(width, height, 96, 96, PixelFormat.Bgra32, null, image.Pixels.ToArray(), image.Stride);
            var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(source) } };
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }), token).ConfigureAwait(false);
    }

    private T WithPage<T>(int index, CancellationToken token, Func<nint, Size, T> action)
    {
        if ((uint)index >= (uint)PageCount) throw new ArgumentOutOfRangeException(nameof(index));
        _pageGate.Wait(token);
        nint page = 0;
        try
        {
            page = LinuxPdfNative.GetPage(document, index);
            if (page == 0) throw new InvalidDataException("PDF 页面无法读取。");
            LinuxPdfNative.GetSize(page, out double width, out double height);
            if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
                throw new InvalidDataException("PDF 页面尺寸无效。");
            return action(page, new(width, height));
        }
        finally
        {
            if (page != 0) LinuxPdfNative.UnrefObject(page);
            _pageGate.Release();
        }
    }

    private const double DipsPerPoint = 96d / 72;

    private static FixedPdfFrame RenderPreview(nint page, Size size, FixedPdfPreview preview, CancellationToken token)
    {
        var display = preview.Measure(size.Width * DipsPerPoint, size.Height * DipsPerPoint);
        var (width, height) = display.RasterSize();
        return new FixedPdfFrame(new(display.Width, display.Height), Rasterize(page, size, width, height, false, token))
        {
            Zoom = display.Zoom
        };
    }

    private FixedPdfFrame RenderPrint(nint page, Size size)
    {
        var display = new Size(size.Width * DipsPerPoint, size.Height * DipsPerPoint);
        double printScale = limitPrintResolution ? 150d / 96 : 2;
        double width = Math.Clamp(display.Width * printScale, 1, 2600);
        double height = width * size.Height / size.Width;
        double fit = Math.Min(1, 4000 / Math.Max(width, height));
        return new(display, Rasterize(page, size, Math.Max(1, (int)(width * fit)),
            Math.Max(1, (int)(height * fit)), true, CancellationToken.None));
    }

    private static DecodedImage Rasterize(nint page, Size size, int width, int height, bool print, CancellationToken token)
    {
        if (width < 1 || height < 1 || (long)width * height > MaximumImagePixels)
            throw new InvalidDataException("PDF 页面位图超过渲染预算，请缩小比例。");
        var surface = LinuxPdfNative.ImageSurface(0, width, height); // Cairo ARGB32, native BGRA on the Linux x64 target.
        nint context = 0;
        try
        {
            if (surface == 0 || LinuxPdfNative.SurfaceStatus(surface) != 0) throw RenderError();
            context = LinuxPdfNative.CreateContext(surface);
            if (context == 0 || LinuxPdfNative.ContextStatus(context) != 0) throw RenderError();
            LinuxPdfNative.SetSource(context, 1, 1, 1);
            LinuxPdfNative.Paint(context);
            LinuxPdfNative.Scale(context, width / size.Width, height / size.Height);
            if (print) LinuxPdfNative.RenderForPrint(page, context);
            else LinuxPdfNative.Render(page, context);
            token.ThrowIfCancellationRequested();
            if (LinuxPdfNative.ContextStatus(context) != 0) throw RenderError();
            LinuxPdfNative.FlushSurface(surface);
            var data = LinuxPdfNative.GetImageData(surface);
            int stride = LinuxPdfNative.GetImageStride(surface);
            if (data == 0 || stride < width * 4 || (long)stride * height > MaximumImagePixels * 4L) throw RenderError();
            var pixels = new byte[stride * height];
            Marshal.Copy(data, pixels, 0, pixels.Length);
            return new DecodedImage(pixels, width, height, stride, NativePixelFormat.Bgra8);
        }
        finally
        {
            if (context != 0) LinuxPdfNative.DestroyContext(context);
            if (surface != 0) LinuxPdfNative.DestroySurface(surface);
        }
    }

    private static InvalidDataException RenderError() => new("系统无法绘制此 PDF 页面。");

    public void Dispose() => _lifetime.Dispose();

    private sealed class NativeDocument(nint handle) : IDisposable
    {
        public void Dispose() => LinuxPdfNative.UnrefObject(handle);
    }
}
#endif
