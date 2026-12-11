#if !WINDOWS
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

internal sealed partial class PdfPngPage
{
    private const string PlatformRendererVersion = "works-png-pdf-poppler-cairo-1";
    private const int CairoArgb32 = 0;

    private static Task<PdfPngPage> OpenPlatformAsync(ImmutableArray<byte> bytes, int pageNumber, string? password,
        CancellationToken token)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Windows 上的 PDF 页面导出需要 SDK 的 Windows 目标框架，Linux 上需要 Poppler 与 Cairo。");

        return Task.Run(() => OpenLinuxPage(bytes, pageNumber, password, token), token);
    }

    private static PdfPngPage OpenLinuxPage(ImmutableArray<byte> bytes, int pageNumber, string? password,
        CancellationToken token)
    {
        nint input = 0, document = 0, page = 0, error = 0;
        try
        {
            input = LinuxPdfNative.NewBytes(ImmutableCollectionsMarshal.AsArray(bytes)!, (nuint)bytes.Length);
            if (input == 0) throw new InvalidDataException("无法为 Poppler 打开 PDF 内容。");
            document = LinuxPdfNative.OpenDocument(input, password, out error);
            if (document == 0) throw new InvalidDataException("Poppler 无法打开请求的 PDF。");
            if (pageNumber > LinuxPdfNative.PageCount(document))
                throw new ArgumentOutOfRangeException(nameof(pageNumber), "请求的 PDF 页码超出范围。");
            page = LinuxPdfNative.GetPage(document, pageNumber - 1);
            if (page == 0) throw new InvalidDataException("Poppler 无法打开请求的 PDF 页面。");

            token.ThrowIfCancellationRequested();
            LinuxPdfNative.GetSize(page, out var width, out var height);
            var result = new PdfPngPage(new NativePage(document, page), width, height);
            document = page = 0;
            return result;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new PlatformNotSupportedException("PDF 页面导出需要系统提供 Poppler GLib、GLib 和 Cairo。", exception);
        }
        finally
        {
            if (error != 0) LinuxPdfNative.FreeError(error);
            if (page != 0) LinuxPdfNative.UnrefObject(page);
            if (document != 0) LinuxPdfNative.UnrefObject(document);
            if (input != 0) LinuxPdfNative.UnrefBytes(input);
        }
    }

    private ValueTask RenderPlatformAsync(PngRasterTile tile, Memory<byte> rgba, PngBackground background,
        CancellationToken token) =>
        new(Task.Run(() => RenderLinuxTile(tile, rgba, background, token), token));

    private void RenderLinuxTile(PngRasterTile tile, Memory<byte> rgba, PngBackground background,
        CancellationToken token)
    {
        nint surface = 0, context = 0;
        try
        {
            surface = LinuxPdfNative.ImageSurface(CairoArgb32, tile.Width, tile.Height);
            if (surface == 0 || LinuxPdfNative.SurfaceStatus(surface) != 0)
                throw new InvalidDataException("Cairo 无法创建 PDF 渲染分块。");
            context = LinuxPdfNative.CreateContext(surface);
            if (context == 0 || LinuxPdfNative.ContextStatus(context) != 0)
                throw new InvalidDataException("Cairo 无法创建 PDF 渲染上下文。");

            if (background != PngBackground.Transparent)
            {
                LinuxPdfNative.SetSource(context, 1, 1, 1);
                LinuxPdfNative.Paint(context);
            }

            var scale = tile.Dpi / 72;
            LinuxPdfNative.Scale(context, scale, scale);
            LinuxPdfNative.Translate(context, -tile.Left, -tile.Top);
            LinuxPdfNative.Render(_native.Page, context);
            LinuxPdfNative.FlushSurface(surface);
            if (LinuxPdfNative.ContextStatus(context) != 0 || LinuxPdfNative.SurfaceStatus(surface) != 0)
                throw new InvalidDataException("Poppler 与 Cairo 无法完成 PDF 分块渲染。");

            token.ThrowIfCancellationRequested();
            var data = LinuxPdfNative.GetImageData(surface);
            var stride = LinuxPdfNative.GetImageStride(surface);
            if (data == 0 || stride < tile.Width * 4)
                throw new InvalidDataException("Cairo 返回了无效的 PDF 分块像素。");
            CopyStraightRgba(data, stride, tile, rgba.Span);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new PlatformNotSupportedException("PDF 页面导出需要系统提供 Poppler GLib、GLib 和 Cairo。", exception);
        }
        finally
        {
            if (context != 0) LinuxPdfNative.DestroyContext(context);
            if (surface != 0) LinuxPdfNative.DestroySurface(surface);
        }
    }

    private static unsafe void CopyStraightRgba(nint data, int stride, PngRasterTile tile, Span<byte> rgba)
    {
        var destination = 0;
        for (var y = 0; y < tile.Height; y++)
        {
            var row = new ReadOnlySpan<uint>((void*)(data + y * stride), tile.Width);
            foreach (var argb in row)
            {
                var alpha = (int)(argb >> 24);
                rgba[destination++] = StraightChannel((int)(argb >> 16) & 255, alpha);
                rgba[destination++] = StraightChannel((int)(argb >> 8) & 255, alpha);
                rgba[destination++] = StraightChannel((int)argb & 255, alpha);
                rgba[destination++] = (byte)alpha;
            }
        }
    }

    private static byte StraightChannel(int premultiplied, int alpha) =>
        alpha == 0 ? (byte)0 : (byte)Math.Min(255, (premultiplied * 255 + alpha / 2) / alpha);

    private sealed class NativePage(nint document, nint page) : IDisposable
    {
        internal nint Page => page;

        public void Dispose()
        {
            LinuxPdfNative.UnrefObject(page);
            LinuxPdfNative.UnrefObject(document);
        }
    }
}
#endif
