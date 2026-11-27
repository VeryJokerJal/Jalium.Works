using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Media.Imaging;
using Jalium.UI.Media.Native;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using NativePdf = Windows.Data.Pdf.PdfDocument;
using NativeBitmapDecoder = Windows.Graphics.Imaging.BitmapDecoder;
using NativeBitmapEncoder = Windows.Graphics.Imaging.BitmapEncoder;

namespace Jalium.Works.Sdk.UI;

internal sealed record FixedPdfFrame(Size DisplaySize, DecodedImage Image);

internal sealed class FixedPdfPages(NativePdf document, IRandomAccessStream input, int pageCount, bool limitPrintResolution) : IDisposable
{
    private static readonly Lazy<NativeImageDecoder> Decoder = new(() => new NativeImageDecoder());
    private readonly PdfResourceLifetime _lifetime = new(input);
    private readonly SemaphoreSlim _pageGate = new(1);
    internal int PageCount { get; } = pageCount;

    internal static Task<FixedPdfPages> OpenAsync(ImmutableArray<byte> bytes, CancellationToken token) =>
        OpenAsync(bytes, null, false, token);

    internal static Task<FixedPdfPages> OpenAsync(byte[] bytes, CancellationToken token) =>
        Task.Run(() => OpenCoreAsync(bytes, null, false, token), token);

    internal static Task<FixedPdfPages> OpenAsync(ImmutableArray<byte> bytes, string? password, bool limitPrintResolution,
        CancellationToken token) => Task.Run(() => OpenCoreAsync(bytes.ToArray(), password, limitPrintResolution, token), token);

    private static async Task<FixedPdfPages> OpenCoreAsync(byte[] bytes, string? password, bool limitPrintResolution, CancellationToken token)
    {
        var stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        try
        {
            token.ThrowIfCancellationRequested();
            var operation = password is null ? NativePdf.LoadFromStreamAsync(stream) : NativePdf.LoadFromStreamAsync(stream, password);
            var document = await operation.AsTask(token).ConfigureAwait(false);
            int pageCount = checked((int)document.PageCount);
            if (pageCount == 0)
                throw new InvalidDataException("PDF 没有可显示的页面。");
            return new FixedPdfPages(document, stream, pageCount, limitPrintResolution);
        }
        catch { stream.Dispose(); throw; }
    }

    internal IDisposable Retain() => _lifetime.Retain();

    internal async Task<FixedPdfFrame> RenderPreviewAsync(int index, double zoom, CancellationToken token)
    {
        using var lease = Retain();
        return await Task.Run(() => RenderCoreAsync(index, zoom, null, token), token).ConfigureAwait(false);
    }

    // The paginator holds a document lease for the full print job.
    internal Task<FixedPdfFrame> RenderPrintAsync(int index, Size paper) =>
        Task.Run(() => RenderCoreAsync(index, 1, paper, CancellationToken.None));

    internal async Task<ReadOnlyMemory<byte>> RenderExportPngAsync(int index, double widthPoints, double heightPoints,
        int width, int height, CancellationToken token)
    {
        using var lease = Retain();
        await _pageGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var page = document.GetPage((uint)index);
            var size = PageSize(page);
            if (Math.Abs(size.Width * .75 - widthPoints) > .75 || Math.Abs(size.Height * .75 - heightPoints) > .75)
                throw new InvalidDataException($"第 {index + 1} 页的可见尺寸与裁剪框不一致，无法准确应用脱敏区域。");
            using var encoded = new InMemoryRandomAccessStream();
            await RenderPngAsync(page, encoded, width, height, token).ConfigureAwait(false);
            using var inputStream = encoded.AsStreamForRead();
            var bytes = new byte[checked((int)encoded.Size)];
            await inputStream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            return bytes;
        }
        finally { _pageGate.Release(); }
    }

    internal async Task<SoftwareBitmap> RenderRecognitionAsync(int index, int maximumDimension, BitmapRotation rotation,
        CancellationToken token)
    {
        using var lease = Retain();
        return await Task.Run(async () =>
        {
            await _pageGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var page = document.GetPage((uint)index);
                var size = PageSize(page);
                double scale = Math.Min(3, (maximumDimension - 2) / Math.Max(size.Width, size.Height));
                int width = Math.Clamp((int)Math.Floor(size.Width * scale), 1, maximumDimension);
                int height = Math.Clamp((int)Math.Floor(size.Height * scale), 1, maximumDimension);
                using var stream = new InMemoryRandomAccessStream();
                await RenderPngAsync(page, stream, width, height, token).ConfigureAwait(false);
                var decoder = await NativeBitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
                var transform = new BitmapTransform { Rotation = rotation };
                return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform,
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(token).ConfigureAwait(false);
            }
            finally { _pageGate.Release(); }
        }, token).ConfigureAwait(false);
    }

    private async Task<FixedPdfFrame> RenderCoreAsync(int index, double zoom, Size? paper, CancellationToken token)
    {
        await _pageGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            using var page = document.GetPage((uint)index);
            var actual = PageSize(page);
            double scale = paper is { } size
                ? Math.Min(size.Width / actual.Width, size.Height / actual.Height)
                : Math.Min(1, 840 / Math.Max(1, actual.Width)) * zoom;
            var displayed = new Size(actual.Width * scale, actual.Height * scale);
            int width = paper.HasValue
                ? limitPrintResolution ? Math.Clamp((int)(displayed.Width * 150 / 96), 1, 2600)
                    : Math.Clamp((int)(displayed.Width * 2), 400, 2600)
                : Math.Clamp((int)(displayed.Width * 1.5), 380, 2800);
            using var output = new InMemoryRandomAccessStream();
            await RenderPngAsync(page, output, width, 0, token).ConfigureAwait(false);
            using var stream = output.AsStreamForRead();
            using var bytes = new MemoryStream((int)output.Size);
            await stream.CopyToAsync(bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var image = Decoder.Value.Decode(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
            return new FixedPdfFrame(displayed, image);
        }
        finally { _pageGate.Release(); }
    }

    private static Windows.Foundation.Size PageSize(PdfPage page)
    {
        var size = page.Size;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
            throw new InvalidDataException("PDF 页面尺寸无效。");
        return size;
    }

    private static async Task RenderPngAsync(PdfPage page, InMemoryRandomAccessStream stream, int width, int height,
        CancellationToken token)
    {
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = (uint)width,
            DestinationHeight = (uint)height,
            BitmapEncoderId = NativeBitmapEncoder.PngEncoderId,
            IsIgnoringHighContrast = true
        };
        await page.RenderToStreamAsync(stream, options).AsTask(token).ConfigureAwait(false);
        if (stream.Size > 70_000_000)
            throw new InvalidDataException("PDF 页面位图超过渲染预算，请缩小比例。");
        stream.Seek(0);
    }

    public void Dispose() => _lifetime.Dispose();
}
