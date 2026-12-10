using System.Collections.Immutable;
using System.Security.Cryptography;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;

namespace Jalium.Works.Tests;

public sealed class FixedPageEnvironmentTests
{
    private static readonly FixedPageSettings Settings =
        new(new DateTimeOffset(2026, 2, 3, 12, 0, 0, TimeSpan.Zero), "en-US", "UTC");

    [Fact]
    public async Task ReportReplaysTheSameFontAndGeometryAndDetectsTimeOrCultureChanges()
    {
        var date = new Cell("=TODAY()", Style: new CellStyle(NumberFormat: CellNumberFormat.Date));
        var amount = new Cell("1234.56", Style: new CellStyle(NumberFormat: CellNumberFormat.Currency));
        var cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), date).Add(new(0, 1), amount);
        var book = new WorkbookDocument(Guid.NewGuid(), [new Worksheet(Guid.NewGuid(), "Values", cells)]);
        var snapshot = new DocumentSnapshot(4, book);

        var first = (await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Initial", Settings)).Environment!;
        var repeated = (await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Other metadata", Settings)).Environment!;
        var nextDate = (await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "Next",
            Settings with { CalculationTime = Settings.CalculationTime.AddDays(1) })).Environment!;
        var french = (await DocumentOutput.RenderPdfWithEnvironmentAsync(snapshot, "French",
            Settings with { CultureName = "fr-FR" })).Environment!;

        Assert.Equal(1, first.PageCount);
        Assert.True(first.FontManifestComplete);
        Assert.NotEmpty(first.Fonts);
        Assert.True(first.Matches(repeated));
        Assert.NotEqual(first.LayoutSha256, nextDate.LayoutSha256);
        Assert.NotEqual(first.LayoutSha256, french.LayoutSha256);
        Assert.False(first.Matches(first with { FontManifestComplete = false }));
    }

    [Fact]
    public async Task WorksheetPngEnvironmentReplaysCalculationAndTracksPixelChanges()
    {
        var cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(0, 0), new Cell("=TODAY()", Style: new CellStyle(NumberFormat: CellNumberFormat.Date)))
            .Add(new(0, 1), new Cell("1234.56", Style: new CellStyle(NumberFormat: CellNumberFormat.Currency)));
        var book = new WorkbookDocument(Guid.NewGuid(), [new Worksheet(Guid.NewGuid(), "Values", cells)]);
        var snapshot = new DocumentSnapshot(4, book);
        var options = new PngPageOptions(Dpi: 72, CalculationTime: Settings.CalculationTime) { CultureName = "en-US" };

        var initial = await Render(options);
        var replay = await Render(options);
        var tomorrow = await Render(options with { CalculationTime = Settings.CalculationTime.AddDays(1) });
        var french = await Render(options with { CultureName = "fr-FR" });

        Assert.Equal(4, initial.Image.Revision);
        Assert.True(initial.Environment.FontManifestComplete);
        Assert.NotEmpty(initial.Environment.Fonts);
        Assert.Equal(Settings, initial.Environment.Settings);
        Assert.True(initial.Environment.Matches(replay.Environment));
        Assert.NotEqual(initial.Environment.PixelSha256, tomorrow.Environment.PixelSha256);
        Assert.NotEqual(initial.Environment.PixelSha256, french.Environment.PixelSha256);

        async Task<PngPageRenderReport> Render(PngPageOptions request)
        {
            using var output = new MemoryStream();
            return await DocumentOutput.RenderPagePngWithEnvironmentAsync(snapshot, output, request);
        }
    }

    [Fact]
    public async Task GraphicsPngEnvironmentHashesOnlyTheEmittedRegion()
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(12, 14, 88, 48), Fill: "#285F88");
        var deck = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#FFFFFF", [shape])], 160, 96);
        var snapshot = new DocumentSnapshot(6, deck);
        var options = new PngPageOptions(Dpi: 72, Background: PngBackground.Transparent);
        using var full = new MemoryStream();
        var all = await DocumentOutput.RenderPagePngWithEnvironmentAsync(snapshot, full, options);
        using var crop = new MemoryStream();
        var clippedRequest = options with { Clip = new LogicalBounds(10, 12, 96, 64) };
        var clipped = await DocumentOutput.RenderPagePngWithEnvironmentAsync(snapshot, crop, clippedRequest);
        using var ordinary = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, ordinary, clippedRequest);

        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(crop.ToArray()));
        Assert.True(clipped.Environment.FontManifestComplete);
        Assert.Empty(clipped.Environment.Fonts);
        Assert.Equal(160, clipped.Environment.PageWidth);
        Assert.Equal(96, clipped.Environment.PageHeight);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(raster.Pixels)), clipped.Environment.PixelSha256);
        Assert.NotEqual(all.Environment.PixelSha256, clipped.Environment.PixelSha256);
        Assert.Equal(ordinary.ToArray(), crop.ToArray());
    }

    [Fact]
    public async Task CachedPresentationKeepsActualFontManifestAndMatchesFullRendering()
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(20, 20, 260, 50), Text: "Slide proof");
        var deck = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#FFFFFF", [shape])], 320, 180);
        await using var presentation = PowerPointSdk.FromDocument(deck);
        using var png = new MemoryStream();
        await presentation.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72));

        using var output = new MemoryStream();
        var cached = await presentation.ExportWithEnvironmentAsync(output, "Cached", Settings);
        var full = await DocumentOutput.RenderPdfWithEnvironmentAsync(presentation.GetSnapshot(), "Full", Settings);

        Assert.Equal(1, PowerPointSdk.GetPageRenderStatistics(presentation).ReusedPages);
        Assert.NotEmpty(cached.Environment!.Fonts);
        Assert.True(cached.Environment.Matches(full.Environment!));
    }
}
