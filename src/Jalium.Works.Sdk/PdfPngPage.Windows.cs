#if WINDOWS
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Jalium.Works.Output;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using NativePdf = Windows.Data.Pdf;

namespace Jalium.Works.Sdk;

internal sealed partial class PdfPngPage
{
    private const string PlatformRendererVersion = "works-png-pdf-winrt-1";
    private const double DipsPerPoint = 96d / 72;

    private static async Task<PdfPngPage> OpenPlatformAsync(ImmutableArray<byte> bytes, int pageNumber,
        string? password, CancellationToken token)
    {
        var stream = new MemoryStream(ImmutableCollectionsMarshal.AsArray(bytes)!, writable: false).AsRandomAccessStream();
        NativePdf.PdfPage? page = null;
        try
        {
            var loading = password is null
                ? NativePdf.PdfDocument.LoadFromStreamAsync(stream)
                : NativePdf.PdfDocument.LoadFromStreamAsync(stream, password);
            var document = await loading.AsTask(token).ConfigureAwait(false);
            if (pageNumber > document.PageCount)
                throw new ArgumentOutOfRangeException(nameof(pageNumber), "请求的 PDF 页码超出范围。");

            page = document.GetPage((uint)(pageNumber - 1));
            var size = page.Size;
            var (width, height) = VisibleSize(bytes, pageNumber, size, token);
            token.ThrowIfCancellationRequested();
            return new PdfPngPage(new NativePage(document, page, stream), width, height);
        }
        catch
        {
            page?.Dispose();
            stream.Dispose();
            throw;
        }
    }

    private static (double Width, double Height) VisibleSize(ImmutableArray<byte> bytes, int pageNumber, Size size,
        CancellationToken token)
    {
        var width = size.Width / DipsPerPoint;
        var height = size.Height / DipsPerPoint;
        var widthTolerance = (MathF.BitIncrement((float)size.Width) - (float)size.Width) / DipsPerPoint;
        var heightTolerance = (MathF.BitIncrement((float)size.Height) - (float)size.Height) / DipsPerPoint;

        // Recover the PDF's exact point sizes when WinRT rounded its DIPs to a float.
        if (NativePdfStructure.TryReadUnencrypted(bytes.AsMemory(), out var metadata, token) &&
            pageNumber <= metadata.Pages.Length)
        {
            var frame = metadata.Pages[pageNumber - 1];
            var exactWidth = frame.CropBox.Right - frame.CropBox.Left;
            var exactHeight = frame.CropBox.Top - frame.CropBox.Bottom;
            if (frame.Rotation is 90 or 270)
                (exactWidth, exactHeight) = (exactHeight, exactWidth);
            if (Math.Abs(width - exactWidth) <= widthTolerance && Math.Abs(height - exactHeight) <= heightTolerance)
                return (exactWidth, exactHeight);
        }

        return (SnapPointSize(width, widthTolerance), SnapPointSize(height, heightTolerance));
    }

    private static double SnapPointSize(double value, double tolerance)
    {
        var nearest = Math.Round(value);
        return nearest > 0 && Math.Abs(value - nearest) <= tolerance ? nearest : value;
    }

    private async ValueTask RenderPlatformAsync(PngRasterTile tile, Memory<byte> rgba, PngBackground background,
        CancellationToken token)
    {
        var dotsPerPoint = tile.Dpi / 72;
        // WinRT can change the effective source origin for negative rectangles. Pad the
        // leading guard pixels ourselves so the remaining pixels retain their page-grid phase.
        var paddingX = Math.Clamp((int)Math.Ceiling(-tile.Left * dotsPerPoint - 1e-7), 0, tile.Width);
        var paddingY = Math.Clamp((int)Math.Ceiling(-tile.Top * dotsPerPoint - 1e-7), 0, tile.Height);
        var width = tile.Width - paddingX;
        var height = tile.Height - paddingY;
        var transparent = background == PngBackground.Transparent;
        if (paddingX != 0 || paddingY != 0)
            rgba.Span.Fill(transparent ? (byte)0 : (byte)255);
        if (width == 0 || height == 0) return;

        var options = new NativePdf.PdfPageRenderOptions
        {
            SourceRect = new Rect(
                Math.Max(0, tile.Left + paddingX / dotsPerPoint) * DipsPerPoint,
                Math.Max(0, tile.Top + paddingY / dotsPerPoint) * DipsPerPoint,
                width * 96d / tile.Dpi,
                height * 96d / tile.Dpi),
            DestinationWidth = (uint)width,
            DestinationHeight = (uint)height,
            BitmapEncoderId = BitmapEncoder.PngEncoderId,
            BackgroundColor = transparent ? Windows.UI.Color.FromArgb(0, 0, 0, 0) : Windows.UI.Color.FromArgb(255, 255, 255, 255),
            IsIgnoringHighContrast = true
        };
        using var encoded = new InMemoryRandomAccessStream();
        await _native.Page.RenderToStreamAsync(encoded, options).AsTask(token).ConfigureAwait(false);
        encoded.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(encoded).AsTask(token).ConfigureAwait(false);
        if (decoder.PixelWidth != width || decoder.PixelHeight != height)
            throw new InvalidDataException("Windows PDF 渲染器返回了意外的分块尺寸。");
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb)
            .AsTask(token).ConfigureAwait(false);
        var decoded = pixels.DetachPixelData();
        var stride = width * 4;
        if (decoded.Length != stride * height)
            throw new InvalidDataException("Windows PDF 渲染器返回了意外的像素数量。");

        for (var row = 0; row < height; row++)
        {
            var destination = ((row + paddingY) * tile.Width + paddingX) * 4;
            decoded.AsSpan(row * stride, stride).CopyTo(rgba.Span.Slice(destination, stride));
        }
    }

    private sealed class NativePage(NativePdf.PdfDocument document, NativePdf.PdfPage page,
        IRandomAccessStream stream) : IDisposable
    {
        internal NativePdf.PdfPage Page => page;

        public void Dispose()
        {
            page.Dispose();
            stream.Dispose();
            GC.KeepAlive(document);
        }
    }
}
#endif
