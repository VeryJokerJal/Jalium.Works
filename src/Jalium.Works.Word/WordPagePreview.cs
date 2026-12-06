using System.Collections.Immutable;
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
public sealed partial class WordPagePreview
{
    private const double MinimumZoom = .05;
    private const double MaximumZoom = 8;
    private const int CachedPageLimit = 3;
    private const long CacheByteLimit = 64L * 1024 * 1024;

    private readonly DocumentSnapshot _snapshot;
    private readonly CultureInfo _culture;
    private readonly bool _showHiddenText;
    private readonly ImmutableArray<LogicalBounds> _pageBounds;
    private readonly WordPageTextLayout.TextSource _textSource;
    private readonly SemaphoreSlim _renderGate = new(1);
    private readonly LinkedList<CachedPage> _recent = new();
    private long _cachedBytes;

    internal WordPagePreview(DocumentSnapshot snapshot, CultureInfo culture, CancellationToken token, TextRangePoint? focus = null,
        bool showHiddenText = false)
    {
        _snapshot = snapshot;
        _culture = culture;
        _showHiddenText = showHiddenText;
        _textSource = new((TextDocument)snapshot.Document, token);
        WordLayoutAnchor? anchor = null;
        if (focus is { } point && _textSource.Indices.TryGetValue(point.ParagraphId, out int index))
        {
            int length = _textSource.Paragraphs[index].Text.Length;
            // Probe just after an insertion boundary so a wrapped caret follows the next line.
            anchor = new(point.ParagraphId, point.Offset < length ? point.Offset + 1 : point.Offset);
        }
        (_pageBounds, FocusPage) = DocumentOutput.MeasureWordPreviewPages(snapshot, culture, token, anchor, showHiddenText: showHiddenText);
    }

    internal int? FocusPage { get; }

    public Guid DocumentId => _snapshot.Document.Id;
    public long Revision => _snapshot.Revision;
    public int PageCount => _pageBounds.Length;
    internal bool HasPendingRevisions => _snapshot.Document is TextDocument { Revisions.IsEmpty: false };

    /// <summary>Returns the paper bounds in points for a one-based physical page.</summary>
    public LayoutRect GetPageBounds(int pageNumber)
    {
        ValidatePageNumber(pageNumber);
        var page = _pageBounds[pageNumber - 1];
        return new(0, 0, page.Width, page.Height);
    }

    /// <summary>Returns the supported zoom closest to fitting the page within a width in device-independent pixels.</summary>
    /// <param name="pageNumber">The physical page number, starting at one.</param>
    /// <param name="availableWidth">The width available to the paper, excluding any viewer gutters.</param>
    public double GetFitWidthZoom(int pageNumber, double availableWidth)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(availableWidth, 0);
        if (!double.IsFinite(availableWidth))
            throw new ArgumentOutOfRangeException(nameof(availableWidth));
        double paperWidth = GetPageBounds(pageNumber).Width;
        return Math.Clamp(availableWidth / (paperWidth * DisplayScale(paperWidth, 1)), MinimumZoom, MaximumZoom);
    }

    /// <summary>Plans the printable sides. Including revision marks paginates the marked view of this revision.</summary>
    public WordPrintJob CreatePrintJob(WordPrintOptions? options = null) => PreparePrintJob(options ?? new(), default);

    /// <summary>Plans printable sides on a background thread, including any pagination needed for revision marks.</summary>
    public Task<WordPrintJob> CreatePrintJobAsync(WordPrintOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => PreparePrintJob(options ?? new(), cancellationToken), cancellationToken);

    private WordPrintJob PreparePrintJob(WordPrintOptions options, CancellationToken token)
    {
        if (_showHiddenText)
            return new WordPagePreview(_snapshot, _culture, token).PreparePrintJob(options, token);
        bool marked = options.IncludeRevisionMarks && HasPendingRevisions;
        var paper = marked ? DocumentOutput.GetWordPreviewPageBounds(_snapshot, _culture, token, showRevisionMarks: true) : _pageBounds;
        token.ThrowIfCancellationRequested();
        return new(this, _snapshot, _culture, options, paper, marked);
    }

    /// <summary>Renders a one-based physical page with matching editable source coordinates.</summary>
    /// <param name="pageNumber">The physical page number, starting at one.</param>
    /// <param name="zoom">A multiplier from 0.05 to 8. At 1 the page is displayed at up to 840 DIPs wide.</param>
    /// <param name="cancellationToken">Cancels a pending page layout or rasterization.</param>
    public async Task<WordPagePreviewFrame> RenderPageAsync(int pageNumber, double zoom = 1,
        CancellationToken cancellationToken = default)
    {
        ValidatePageNumber(pageNumber);
        if (!double.IsFinite(zoom) || zoom is < MinimumZoom or > MaximumZoom)
            throw new ArgumentOutOfRangeException(nameof(zoom));
        return await UsePageAsync(pageNumber, (page, token) => Task.FromResult(RenderPage(page, zoom, token)),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> UsePageAsync<T>(int pageNumber, Func<CachedPage, CancellationToken, Task<T>> render,
        CancellationToken token)
    {
        await _renderGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return render(GetPage(pageNumber, token), token);
            }, token).ConfigureAwait(false);
        }
        finally { _renderGate.Release(); }
    }

    private void ValidatePageNumber(int pageNumber)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageNumber, PageCount);
    }

    private WordPagePreviewFrame RenderPage(CachedPage page, double zoom, CancellationToken token)
    {
        var scene = page.Scene;
        double dipScale = DisplayScale(scene.Width, zoom);
        double width = scene.Width * dipScale, height = scene.Height * dipScale;
        var pixels = DocumentOutput.RasterizeWordPreviewPage(scene, Revision, page.TextLayout.PageNumber,
            PreviewDpi(scene.Width, scene.Height, width), token);
        token.ThrowIfCancellationRequested();
        return new(page.TextLayout, pixels, width, height);
    }

    internal static double DisplayScale(double paperWidth, double zoom) => Math.Min(96d / 72, 840 / paperWidth) * zoom;

    internal static double PreviewDpi(double paperWidth, double paperHeight, double displayWidth) =>
        Math.Min(Math.Clamp(displayWidth * 1.5, 380, 2800) / paperWidth, 4000 / paperHeight) * 72;

    private CachedPage GetPage(int pageNumber, CancellationToken token)
    {
        for (var node = _recent.First; node is not null; node = node.Next)
        {
            if (node.Value.TextLayout.PageNumber != pageNumber) continue;
            _recent.Remove(node);
            _recent.AddFirst(node);
            return node.Value;
        }

        var (scene, geometry) = DocumentOutput.RecordWordPreviewPage(_snapshot, pageNumber, PageCount, _culture, token, _showHiddenText);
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

    internal static Task<WordPagePreview> BuildPagePreviewAsync(DocumentSnapshot snapshot, CancellationToken token, TextRangePoint? focus = null,
        bool showHiddenText = false)
    {
        if (snapshot.Document is not TextDocument)
            throw new ArgumentException("仅文字文档支持 Word 页面视图。", nameof(snapshot));
        var culture = CultureInfo.CurrentCulture;
        return Task.Run(() => new WordPagePreview(snapshot, culture, token, focus, showHiddenText), token);
    }
}
