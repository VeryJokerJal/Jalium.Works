using System.Diagnostics;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class RenderCacheExample
{
    private const int SampleCount = 100;
    private const long ManagedTolerance = 16L << 20;
    private const long ResidentTolerance = 96L << 20;

    // Run in an isolated process. Collection is for measuring the sample only, never part of the editor's clear command.
    internal static async Task<int> VerifyAsync(CancellationToken token)
    {
        using var process = Process.GetCurrentProcess();
        for (int i = 0; i < 8; i++) await VisitAsync(i, token);
        var before = Measure(process);
        var owners = new List<WeakReference>(SampleCount);
        for (int i = 0; i < SampleCount; i++) owners.Add(await VisitAsync(i + 8, token));
        await Task.Yield();
        var after = Measure(process);
        int live = owners.Count(owner => owner.IsAlive);
        Console.WriteLine($"WORKS_RENDER_CACHE_MEMORY samples={SampleCount} live={live} " +
            $"managed_before={before.Managed} managed_after={after.Managed} managed_tolerance={ManagedTolerance} " +
            $"resident_before={before.Resident} resident_after={after.Resident} resident_tolerance={ResidentTolerance}");
        if (live != 0 || after.Managed - before.Managed > ManagedTolerance || after.Resident - before.Resident > ResidentTolerance)
            throw new InvalidDataException("Retained preview memory exceeded the declared tolerance.");
        Console.WriteLine("WORKS_RENDER_CACHE_OK");
        return 0;
    }

    private static (long Managed, long Resident) Measure(Process process)
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        var managed = GC.GetTotalMemory(forceFullCollection: true);
        process.Refresh();
        return (managed, process.WorkingSet64);
    }

    private static async Task<WeakReference> VisitAsync(int index, CancellationToken token)
    {
        using var stream = new MemoryStream();
        var title = $"Quarterly results {index:D3}";
        if (index % 2 == 0)
        {
            var document = new TextDocument(Guid.NewGuid(),
                [TextParagraph.Create(title), TextParagraph.Create("Second page") with { Pagination = new(PageBreakBefore: true) }],
                new(288, 216, 24, 24, 24, 24));
            await using (var source = WordSdk.FromDocument(document))
                await source.SaveCopyAsync(stream, DocumentFormat.Docx, cancellationToken: token);
            stream.Position = 0;
            await using var word = await WordSdk.OpenAsync(stream, new WorksOpenOptions("report.docx"), token);
            var preview = await WordSdk.OpenPagePreviewAsync(word, cancellationToken: token);
            var frame = await preview.RenderPageAsync(1, cancellationToken: token);
            var same = await preview.RenderPageAsync(1, cancellationToken: token);
            var warm = preview.GetCacheStatistics();
            if (warm.Pages.Hits != 1 || warm.Textures.Hits != 1 || !frame.RgbaPixels.Span.SequenceEqual(same.RgbaPixels.Span))
                throw new InvalidDataException("The preview did not reuse the matching bitmap and page.");
            preview.ConfigureCache(WordPreviewCacheOptions.MemorySaver);
            var replay = await preview.RenderPageAsync(1, cancellationToken: token);
            if (preview.GetCacheStatistics().Glyphs.Hits == 0 || !frame.RgbaPixels.Span.SequenceEqual(replay.RgbaPixels.Span))
                throw new InvalidDataException("Glyph reuse changed the page.");
            await preview.RenderPageAsync(2, cancellationToken: token);
            var restored = await preview.RenderPageAsync(1, cancellationToken: token);
            var stats = preview.GetCacheStatistics();
            if (stats.Pages.EntryLimitEvictions != 2 || stats.Textures.EstimatedRetainedBytes != 0 ||
                !frame.RgbaPixels.Span.SequenceEqual(restored.RgbaPixels.Span))
                throw new InvalidDataException("The page changed after eviction.");
            // Alternate explicit release with ordinary close, so a missing lifetime boundary cannot hide behind ClearCache.
            if (index % 4 == 0)
            {
                preview.ClearCache();
                if (preview.GetCacheStatistics().EstimatedRetainedBytes != 0) throw new InvalidDataException("Page cache not empty.");
            }
            return new(preview);
        }

        var slide = new Slide(Guid.NewGuid(), "#FFFFFF",
            [new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new LogicalBounds(20, 24, 260, 64), Text: title)]);
        await using (var source = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 320, 180)))
            await source.SaveCopyAsync(stream, DocumentFormat.Pptx, cancellationToken: token);
        stream.Position = 0;
        await using var deck = await PowerPointSdk.OpenAsync(stream, new WorksOpenOptions("report.pptx"), token);
        var options = new PngPageOptions(Dpi: 72);
        using var image = new MemoryStream();
        using var again = new MemoryStream();
        using var cold = new MemoryStream();
        await deck.RenderPagePngAsync(image, options, cancellationToken: token);
        await deck.RenderPagePngAsync(again, options, cancellationToken: token);
        if (PowerPointSdk.GetPageCacheStatistics(deck) is not { Hits: 1, Misses: 1, RetainedEntries: 1 })
            throw new InvalidDataException("Unexpected slide cache counters.");
        PowerPointSdk.ConfigurePageCache(deck, RenderCacheBudget.Disabled);
        await deck.RenderPagePngAsync(cold, options, cancellationToken: token);
        if (PowerPointSdk.GetPageCacheStatistics(deck).RetainedEntries != 0 ||
            !image.ToArray().AsSpan().SequenceEqual(again.ToArray()) || !image.ToArray().AsSpan().SequenceEqual(cold.ToArray()))
            throw new InvalidDataException("Disabling the slide cache changed the PNG.");
        return new(deck);
    }
}
