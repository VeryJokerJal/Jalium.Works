using System.Collections.Immutable;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

internal sealed partial class PdfPngPage : IDisposable
{
    private readonly NativePage _native;
    private readonly PdfResourceLifetime _lifetime;
    private readonly SemaphoreSlim _pageGate = new(1, 1);

    private PdfPngPage(NativePage native, double width, double height)
    {
        if (!double.IsFinite(width) || width <= 0 || !double.IsFinite(height) || height <= 0)
            throw new InvalidDataException("PDF 页面的可见尺寸无效。");

        _native = native;
        _lifetime = new PdfResourceLifetime(native);
        Width = width;
        Height = height;
    }

    internal double Width { get; }
    internal double Height { get; }
    internal string RendererVersion => PlatformRendererVersion;

    internal static Task<PdfPngPage> OpenAsync(ImmutableArray<byte> bytes, int pageNumber, string? password,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.IsDefaultOrEmpty) throw new ArgumentException("PDF 内容不能为空。", nameof(bytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageNumber);
        return OpenPlatformAsync(bytes, pageNumber, password, token);
    }

    internal async ValueTask RenderAsync(PngRasterTile tile, Memory<byte> rgba, PngBackground background,
        CancellationToken token)
    {
        if (rgba.Length != checked(tile.Width * tile.Height * 4))
            throw new ArgumentException("PDF 渲染缓冲区的大小与分块尺寸不匹配。", nameof(rgba));

        using var lease = _lifetime.Retain();
        await _pageGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await RenderPlatformAsync(tile, rgba, background, token).ConfigureAwait(false);
        }
        finally
        {
            _pageGate.Release();
        }
    }

    public void Dispose() => _lifetime.Dispose();
}
