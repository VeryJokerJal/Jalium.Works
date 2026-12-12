using System.Runtime.InteropServices;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Word;

namespace Jalium.Works.Tests;

public sealed class RenderCacheTests
{
    [Fact]
    public void OnlyRetainedResourcesAreReleasedAndEachIsReleasedOnce()
    {
        var released = new List<string>();
        var cache = new RenderCache<int, string>(new(2, 16), released.Add);
        Assert.True(cache.Store(1, "removed", 6));
        Assert.True(cache.Store(2, "evicted", 6));
        cache.InvalidateWhere(value => value == "removed");
        Assert.True(cache.Store(3, "replaced", 13));
        Assert.True(cache.Store(3, "cleared", 10));
        Assert.False(cache.Store(4, "active", 18));
        cache.Clear();
        cache.Clear();
        Assert.Equal(new[] { "removed", "evicted", "replaced", "cleared" }, released);
        Assert.Equal(2, cache.Statistics.ContentInvalidations);
        Assert.Equal(1, cache.Statistics.ByteLimitEvictions);
    }

    [Fact]
    public void LeastRecentlyUsedEntryIsDroppedAndLimitsAreAppliedBeforeInsertion()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RenderCacheBudget(-1, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RenderCacheBudget(2, -1));
        var cache = new RenderCache<int, string>(new(2, 12));
        Assert.Equal(0, cache.Statistics.HitRate);
        Assert.True(cache.Store(1, "first", 4));
        Assert.True(cache.Store(2, "second", 5));
        Assert.True(cache.TryGet(1, out _));
        Assert.True(cache.TryGet(2, out _, peek: true));
        Assert.True(cache.Store(3, "third", 6));
        Assert.False(cache.TryGet(2, out _));
        Assert.Equal(.5, cache.Statistics.HitRate);
        Assert.Equal(1, cache.Statistics.EntryLimitEvictions);
        Assert.False(cache.Store(4, "large", 30));
        Assert.Equal(1, cache.Statistics.OversizedEntries);
        Assert.Equal(10, cache.Statistics.EstimatedRetainedBytes);
        cache.Configure(new(2, 7));
        Assert.Equal(1, cache.Statistics.ByteLimitEvictions);
        Assert.True(cache.TryGet(3, out var value));
        Assert.Equal("third", value);
        Assert.True(cache.Store(3, "replacement", 7));
        Assert.Equal(1, cache.Statistics.ContentInvalidations);
        cache.Clear();
        Assert.Equal(0, cache.Statistics.EstimatedRetainedBytes);
        Assert.Equal(1, cache.Statistics.ClearedEntries);
        Assert.Equal(10, cache.Statistics.PeakRetainedBytes);
        cache.Configure(RenderCacheBudget.Disabled);
        Assert.False(cache.Store(1, "empty", 0));
        Assert.Equal(1, cache.Statistics.DisabledEntries);
    }

    [Fact]
    public async Task WordKeepsIndependentPageTextureAndGlyphBudgetsWithoutExposingRetainedPixels()
    {
        await using var session = WordSdk.FromDocument(Document());
        var preview = await WordSdk.OpenPagePreviewAsync(session);
        var first = await preview.RenderPageAsync(1);
        var expected = first.RgbaPixels.ToArray();
        var data = preview.GetCacheStatistics();
        Assert.Equal(1, data.Pages.Misses);
        Assert.Equal(first.RgbaPixels.Length, data.Textures.EstimatedRetainedBytes);
        Assert.True(data.Glyphs.RetainedEntries > 0);
        Assert.True(data.Glyphs.EstimatedRetainedBytes <= data.Glyphs.Budget.MaximumBytes);
        Assert.True(MemoryMarshal.TryGetArray(first.RgbaPixels, out var leaked));
        leaked.Array![leaked.Offset] ^= 0xFF;
        var again = await preview.RenderPageAsync(1);
        Assert.True(expected.AsSpan().SequenceEqual(again.RgbaPixels.Span));
        Assert.Same(first.TextLayout, again.TextLayout);
        Assert.Equal(1, preview.GetCacheStatistics().Textures.Hits);
        preview.ConfigureCache(WordPreviewCacheOptions.MemorySaver);
        Assert.Equal(0, preview.GetCacheStatistics().Textures.RetainedEntries);
        var replay = await preview.RenderPageAsync(1);
        Assert.True(expected.AsSpan().SequenceEqual(replay.RgbaPixels.Span));
        Assert.True(preview.GetCacheStatistics().Glyphs.Hits > 0);
        Assert.Equal(1, preview.GetCacheStatistics().Textures.DisabledEntries);
        await preview.RenderPageAsync(2);
        var back = await preview.RenderPageAsync(1);
        Assert.Equal(2, preview.GetCacheStatistics().Pages.EntryLimitEvictions);
        Assert.NotSame(first.TextLayout, back.TextLayout);
        Assert.True(expected.AsSpan().SequenceEqual(back.RgbaPixels.Span));
        preview.ClearCache();
        var empty = preview.GetCacheStatistics();
        Assert.Equal(0, empty.EstimatedRetainedBytes);
        Assert.True(empty.Pages.ClearedEntries > 0 && empty.Glyphs.ClearedEntries > 0);
        preview.ConfigureCache(WordPreviewCacheOptions.Disabled);
        var uncached = await preview.RenderPageAsync(1);
        Assert.Equal(0, preview.GetCacheStatistics().EstimatedRetainedBytes);
        Assert.True(expected.AsSpan().SequenceEqual(uncached.RgbaPixels.Span));
        Assert.Equal("Cache test 123", uncached.TextLayout.GetSelectionText(
            new(WordSdk.GetDocument(session).Paragraphs[0].Id, 0), new(WordSdk.GetDocument(session).Paragraphs[0].Id, 14)));
    }

    [Fact]
    public async Task TinyBudgetsAndZoomChangesCannotSubstituteOldPixels()
    {
        await using var session = WordSdk.FromDocument(Document());
        var preview = await WordSdk.OpenPagePreviewAsync(session);
        var first = await preview.RenderPageAsync(1);
        var zoomed = await preview.RenderPageAsync(1, 1.75);
        Assert.True(zoomed.PixelWidth > first.PixelWidth);
        Assert.Equal(2, preview.GetCacheStatistics().Textures.Misses);
        Assert.Equal(1, preview.GetCacheStatistics().Pages.Hits);
        preview.ConfigureCache(new(new(3, 1), new(2, 1), new(4, 1)));
        var tiny = await preview.RenderPageAsync(1, 1.75);
        Assert.True(tiny.RgbaPixels.Span.SequenceEqual(zoomed.RgbaPixels.Span));
        var data = preview.GetCacheStatistics();
        Assert.Equal(0, data.EstimatedRetainedBytes);
        Assert.True(data.Pages.OversizedEntries > 0 && data.Textures.OversizedEntries > 0 && data.Glyphs.OversizedEntries > 0);
        Assert.Equal(2, data.Textures.ByteLimitEvictions);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preview.RenderPageAsync(1, cancellationToken: cancelled.Token));
        Assert.Equal(data, preview.GetCacheStatistics());
    }

    [Fact]
    public async Task ClearingDuringAnExportCannotRepopulateFromQueuedWorkOrInvalidateTheFrame()
    {
        await using var session = WordSdk.FromDocument(Document());
        var preview = await WordSdk.OpenPagePreviewAsync(session);
        var first = await preview.RenderPageAsync(1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var export = preview.UsePagePngSceneAsync(new PngPageOptions(PageNumber: 1), async (scene, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return scene.Width;
        }, timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        var queued = preview.RenderPageAsync(2, cancellationToken: timeout.Token);
        preview.ClearCache();
        release.SetResult();
        Assert.Equal(first.TextLayout.Bounds.Width, await export);
        Assert.Equal(2, (await queued).TextLayout.PageNumber);
        Assert.Equal(0, preview.GetCacheStatistics().EstimatedRetainedBytes);
        var rebuilt = await preview.RenderPageAsync(1);
        Assert.True(rebuilt.RgbaPixels.Span.SequenceEqual(first.RgbaPixels.Span));
        Assert.True(preview.GetCacheStatistics().EstimatedRetainedBytes > 0);
    }

    [Fact]
    public async Task PresentationDropsChangedAndDeletedScenesWhileReusingUnchangedPages()
    {
        var a = SlideWith("Alpha");
        var b = SlideWith("Beta");
        var c = SlideWith("Gamma");
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [a, b, c], 400, 180));
        await session.LayoutAsync();
        var data = PowerPointSdk.GetPageCacheStatistics(session);
        Assert.Equal(3, data.Misses);
        Assert.Equal(3, data.RetainedEntries);
        var revised = a with { Objects = [a.Objects[0] with { Text = "Changed" }] };
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "Test", [new SetSlides([c, revised])]));
        data = PowerPointSdk.GetPageCacheStatistics(session);
        Assert.Equal(2, data.ContentInvalidations);
        Assert.Equal(1, data.RetainedEntries);
        await session.LayoutAsync();
        data = PowerPointSdk.GetPageCacheStatistics(session);
        Assert.Equal(1, data.Hits);
        Assert.Equal(4, data.Misses);
        Assert.Equal(.2, data.HitRate);
        PowerPointSdk.ConfigurePageCache(session, new(1, 48L << 20));
        Assert.Equal(1, PowerPointSdk.GetPageCacheStatistics(session).EntryLimitEvictions);
        using var actual = new MemoryStream();
        using var fresh = new MemoryStream();
        var options = new PngPageOptions(PageNumber: 1, Dpi: 72);
        await session.RenderPagePngAsync(actual, options);
        await DocumentOutput.RenderPagePngAsync(session.GetSnapshot(), fresh, options);
        Assert.Equal(fresh.ToArray(), actual.ToArray());
        PowerPointSdk.ClearPageCache(session);
        Assert.Equal(0, PowerPointSdk.GetPageCacheStatistics(session).EstimatedRetainedBytes);
        PowerPointSdk.ConfigurePageCache(session, RenderCacheBudget.Disabled);
        await session.LayoutAsync();
        Assert.Equal(2, PowerPointSdk.GetPageCacheStatistics(session).DisabledEntries);
        Assert.Equal(0, PowerPointSdk.GetPageRenderStatistics(session).RetainedPages);
    }

    private static TextDocument Document() => new(Guid.NewGuid(),
        [TextParagraph.Create("Cache test 123"), TextParagraph.Create("Next page") with { Pagination = new(PageBreakBefore: true) }],
        new(288, 216, 24, 24, 24, 24));

    private static Slide SlideWith(string text) => new(Guid.NewGuid(), "#FFFFFF",
        [new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new LogicalBounds(30, 24, 320, 64), Text: text)]);
}
