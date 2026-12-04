using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>A bitmap and its source text geometry for one physical page of a Word revision.</summary>
public sealed class WordPagePreviewFrame
{
    internal WordPagePreviewFrame(WordPageTextLayout layout, DecodedRaster raster, double displayWidth, double displayHeight)
    {
        TextLayout = layout;
        RgbaPixels = raster.Pixels;
        PixelWidth = raster.Width;
        PixelHeight = raster.Height;
        DisplayWidth = displayWidth;
        DisplayHeight = displayHeight;
    }

    public WordPageTextLayout TextLayout { get; }

    /// <summary>Rows of straight-alpha RGBA8 pixels, in top-to-bottom order with no row padding.</summary>
    public ReadOnlyMemory<byte> RgbaPixels { get; }

    public int PixelWidth { get; }
    public int PixelHeight { get; }

    /// <summary>The display width in device-independent pixels at the requested zoom.</summary>
    public double DisplayWidth { get; }

    /// <summary>The display height in device-independent pixels at the requested zoom.</summary>
    public double DisplayHeight { get; }
}

/// <summary>Renders physical pages on demand from an immutable Word revision.</summary>
public sealed class WordPagePreview
{
    private const int CachedPageLimit = 3;
    private const long CacheByteLimit = 64L * 1024 * 1024;

    private readonly DocumentSnapshot _snapshot;
    private readonly CultureInfo _culture;
    private readonly WordPageTextLayout.TextSource _textSource;
    private readonly SemaphoreSlim _renderGate = new(1);
    private readonly LinkedList<CachedPage> _recent = new();
    private long _cachedBytes;

    internal WordPagePreview(DocumentSnapshot snapshot, CultureInfo culture, CancellationToken token)
    {
        _snapshot = snapshot;
        _culture = culture;
        PageCount = DocumentOutput.CountWordPreviewPages(snapshot, culture, token);
        _textSource = new((TextDocument)snapshot.Document, token);
    }

    public Guid DocumentId => _snapshot.Document.Id;
    public long Revision => _snapshot.Revision;
    public int PageCount { get; }

    /// <summary>Renders a one-based physical page with matching editable source coordinates.</summary>
    /// <param name="pageNumber">The physical page number, starting at one.</param>
    /// <param name="zoom">A multiplier from 0.05 to 8. At 1 the page is displayed at up to 840 DIPs wide.</param>
    /// <param name="cancellationToken">Cancels a pending page layout or rasterization.</param>
    public async Task<WordPagePreviewFrame> RenderPageAsync(int pageNumber, double zoom = 1,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageNumber, PageCount);
        if (!double.IsFinite(zoom) || zoom is < .05 or > 8)
            throw new ArgumentOutOfRangeException(nameof(zoom));
        await _renderGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => RenderPage(pageNumber, zoom, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally { _renderGate.Release(); }
    }

    private WordPagePreviewFrame RenderPage(int pageNumber, double zoom, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = GetPage(pageNumber, token);
        var scene = page.Scene;
        double dipScale = Math.Min(96d / 72, 840 / scene.Width) * zoom;
        double width = scene.Width * dipScale, height = scene.Height * dipScale;
        double pixelsPerPoint = Math.Min(Math.Clamp(width * 1.5, 380, 2800) / scene.Width, 4000 / scene.Height);
        var pixels = DocumentOutput.RasterizeWordPreviewPage(scene, Revision, pageNumber, pixelsPerPoint * 72, token);
        token.ThrowIfCancellationRequested();
        return new(page.TextLayout, pixels, width, height);
    }

    private CachedPage GetPage(int pageNumber, CancellationToken token)
    {
        for (var node = _recent.First; node is not null; node = node.Next)
        {
            if (node.Value.TextLayout.PageNumber != pageNumber) continue;
            _recent.Remove(node);
            _recent.AddFirst(node);
            return node.Value;
        }

        var (scene, geometry) = DocumentOutput.RecordWordPreviewPage(_snapshot, pageNumber, PageCount, _culture, token);
        var layout = new WordPageTextLayout(_snapshot, pageNumber, geometry, token, _textSource);
        long bytes = scene.Drawing.EstimatedBytes + scene.Drawing.ImageBytes + layout.EstimatedGeometryBytes;
        var page = new CachedPage(scene, layout, bytes);
        token.ThrowIfCancellationRequested();
        if (bytes > CacheByteLimit) return page;
        while (_recent.Count >= CachedPageLimit || _cachedBytes + bytes > CacheByteLimit)
        {
            _cachedBytes -= _recent.Last!.Value.Bytes;
            _recent.RemoveLast();
        }
        _recent.AddFirst(page);
        _cachedBytes += bytes;
        return page;
    }

    private sealed record CachedPage(DocumentOutput.WordPreviewScene Scene, WordPageTextLayout TextLayout, long Bytes);
}

public static partial class WordSdk
{
    /// <summary>Opens a fixed-page preview of the current or explicitly selected Word revision.</summary>
    public static Task<WordPagePreview> OpenPagePreviewAsync(WorksSession session, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return BuildPagePreviewAsync(session.GetSnapshot(revision), cancellationToken);
    }

    internal static Task<WordPagePreview> BuildPagePreviewAsync(DocumentSnapshot snapshot, CancellationToken token)
    {
        if (snapshot.Document is not TextDocument)
            throw new ArgumentException("仅文字文档支持 Word 页面视图。", nameof(snapshot));
        var culture = CultureInfo.CurrentCulture;
        return Task.Run(() => new WordPagePreview(snapshot, culture, token), token);
    }
}
