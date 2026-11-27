using System.Collections.Immutable;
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
