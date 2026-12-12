using Jalium.Works.Output;

namespace Jalium.Works.Word;

/// <summary>Independent retention limits for recorded pages, rendered RGBA textures and reusable glyphs.</summary>
public readonly record struct WordPreviewCacheOptions(RenderCacheBudget Pages, RenderCacheBudget Textures, RenderCacheBudget Glyphs)
{
    public static WordPreviewCacheOptions Default => new(new(3, 64L << 20), new(2, 12L << 20), new(4096, 4L << 20));
    public static WordPreviewCacheOptions MemorySaver => new(new(1, 24L << 20), RenderCacheBudget.Disabled, new(512, 512L << 10));
    public static WordPreviewCacheOptions Disabled => default;
}

/// <summary>Cache state of one frozen revision. The current display and caller-owned frames are separate.</summary>
public readonly record struct WordPreviewCacheStatistics(
    RenderCacheStatistics Pages, RenderCacheStatistics Textures, RenderCacheStatistics Glyphs)
{
    public long EstimatedRetainedBytes => Pages.EstimatedRetainedBytes + Textures.EstimatedRetainedBytes + Glyphs.EstimatedRetainedBytes;
}

public sealed partial class WordPagePreview
{
    private readonly object _cacheSync = new();
    private readonly RenderCache<int, CachedPage> _pages = new(WordPreviewCacheOptions.Default.Pages);
    private readonly RenderCache<(int Page, double Dpi), DecodedRaster> _textures = new(WordPreviewCacheOptions.Default.Textures);
    private readonly PreviewGlyphCache _glyphs = new(WordPreviewCacheOptions.Default.Glyphs);
    private long _generation;
    private readonly record struct RenderTicket(long Generation, PreviewGlyphCache.Frame Glyphs);

    /// <summary>Reads occupancy and cumulative counters without waiting for a page to finish rendering.</summary>
    public WordPreviewCacheStatistics GetCacheStatistics()
    {
        lock (_cacheSync) return new(_pages.Statistics, _textures.Statistics, _glyphs.Statistics);
    }

    /// <summary>Updates budgets and immediately evicts least recently used entries that no longer fit.</summary>
    public void ConfigureCache(WordPreviewCacheOptions options)
    {
        lock (_cacheSync)
        {
            _generation++;
            _pages.Configure(options.Pages);
            _textures.Configure(options.Textures);
            _glyphs.Configure(options.Glyphs);
        }
    }

    /// <summary>Releases retained rendering data. Current frames, print jobs and the frozen revision remain usable.</summary>
    public void ClearCache()
    {
        lock (_cacheSync)
        {
            _generation++;
            _pages.Clear();
            _textures.Clear();
            _glyphs.Clear();
        }
    }

    private DecodedRaster Rasterize(CachedPage page, double dpi, RenderTicket ticket, CancellationToken token)
    {
        var key = (page.TextLayout.PageNumber, dpi);
        DecodedRaster? pixels = null;
        lock (_cacheSync)
            if (_generation == ticket.Generation) _textures.TryGet(key, out pixels);
        if (pixels is null)
        {
            pixels = DocumentOutput.RasterizeWordPreviewPage(page.Scene, Revision, page.TextLayout.PageNumber, dpi, token, ticket.Glyphs);
            token.ThrowIfCancellationRequested();
            lock (_cacheSync)
                if (_generation != ticket.Generation || !_textures.Store(key, pixels, pixels.Pixels.LongLength))
                    return pixels;
        }
        // ReadOnlyMemory can be unwrapped by the caller. Never publish a retained buffer outside this preview.
        return pixels with { Pixels = pixels.Pixels.ToArray() };
    }
}
