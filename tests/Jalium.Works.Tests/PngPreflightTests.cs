using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class PngPreflightTests
{
    [Fact]
    public async Task WordPreflightAndEmittedPngAgreeOnPaperCropAndRenderer()
    {
        var document = new TextDocument(Guid.NewGuid(), [TextParagraph.Create("Page one report")],
            new PageSetup(480, 300, 36, 36, 36, 36));
        var snapshot = new DocumentSnapshot(4, document);
        var crop = new LogicalBounds(24, 20, 260, 140);
        var options = new PngPageOptions(1, 144, crop, PngBackground.Transparent, DateTimeOffset.UnixEpoch);

        var plan = await DocumentOutput.PreflightPagePngAsync(snapshot, options);
        Assert.Equal(document.Id, plan.DocumentId);
        Assert.Equal((480d, 300d), (plan.PageWidth, plan.PageHeight));
        Assert.Equal(new PngPageReceipt(4, 1, 144, 520, 280, crop, PngBackground.Transparent), plan.Image);

        using var committed = new MemoryStream();
        var image = await DocumentOutput.RenderPagePngWithPreflightAsync(snapshot, committed, plan);
        Assert.Equal(plan.Image, image);
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(committed.ToArray()));
        Assert.Equal((520, 280), (raster.Width, raster.Height));

        using var ordinary = new MemoryStream();
        var report = await DocumentOutput.RenderPagePngWithEnvironmentAsync(snapshot, ordinary, plan.Options);
        Assert.Equal(plan.RendererVersion, report.Environment.RendererVersion);
        Assert.Equal((plan.PageWidth, plan.PageHeight), (report.Environment.PageWidth, report.Environment.PageHeight));
        Assert.Equal(ordinary.ToArray(), committed.ToArray());
    }

    [Fact]
    public async Task WorksheetPreflightPinsTheDateCultureAndSourceAcrossOutput()
    {
        var sheet = Worksheet.Create("Schedule") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new Cell("=TODAY()", Style: new CellStyle(NumberFormat: CellNumberFormat.Date))),
            PrintSettings = new() { Paper = WorksheetPaperSize.Letter }
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var source = new WorksheetPrintSource("schedule.xlsx");
        var options = new PngPageOptions(Dpi: 72, Clip: new(0, 0, 240, 130)) { CultureName = "en-US", WorksheetSource = source };
        var started = DateTimeOffset.UtcNow;
        var plan = await session.PreflightPagePngAsync(options);

        Assert.Null(options.CalculationTime);
        var instant = Assert.IsType<DateTimeOffset>(plan.Options.CalculationTime);
        Assert.InRange(instant.ToUniversalTime(), started, DateTimeOffset.UtcNow);
        Assert.Equal("en-US", plan.Options.CultureName);
        Assert.Equal(source, plan.Options.WorksheetSource);
        Assert.Equal((612d, 792d), (plan.PageWidth, plan.PageHeight));

        using var frozen = new MemoryStream();
        Assert.Equal(plan.Image, await session.RenderPagePngWithPreflightAsync(frozen, plan));
        using var replay = new MemoryStream();
        Assert.Equal(plan.Image, await session.RenderPagePngAsync(replay, plan.Options));
        Assert.Equal(frozen.ToArray(), replay.ToArray());

        using var measured = new MemoryStream();
        var report = await DocumentOutput.RenderPagePngWithEnvironmentAsync(session.GetSnapshot(), measured, plan.Options);
        Assert.Equal(plan.RendererVersion, report.Environment.RendererVersion);
        Assert.Equal(instant.ToUniversalTime(), report.Environment.Settings.CalculationTime);

        using var later = new MemoryStream();
        await session.RenderPagePngAsync(later, plan.Options with { CalculationTime = instant.AddDays(14) });
        Assert.False(frozen.ToArray().AsSpan().SequenceEqual(later.ToArray()));
    }

    [Fact]
    public async Task FrozenGraphicsPlanUsesThePinnedRevisionAndRejectsAnIndependentDocument()
    {
        var deck = GraphicsDeck();
        await using var session = PowerPointSdk.FromDocument(deck);
        var options = new PngPageOptions(PageNumber: 2, Dpi: 144, Clip: new(12, 8, 60, 40));
        var plan = await session.PreflightPagePngAsync(options);
        Assert.Equal("works-png-graphics-1", plan.RendererVersion);
        Assert.Equal((160d, 96d), (plan.PageWidth, plan.PageHeight));
        Assert.Equal((0L, 2, 120, 80), (plan.Image.Revision, plan.Image.PageNumber, plan.Image.PixelWidth, plan.Image.PixelHeight));

        using var original = new MemoryStream();
        await session.RenderPagePngAsync(original, plan.Options, revision: 0);
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "png-preflight",
            [new SetSlides(deck.Slides.SetItem(2, deck.Slides[2] with { Background = "#648521" }))]));
        using var pinned = new MemoryStream();
        Assert.Equal(plan.Image, await session.RenderPagePngWithPreflightAsync(pinned, plan));
        Assert.Equal(original.ToArray(), pinned.ToArray());

        using var current = new MemoryStream();
        await session.RenderPagePngAsync(current, plan.Options);
        Assert.False(pinned.ToArray().AsSpan().SequenceEqual(current.ToArray()));

        await using var foreign = PowerPointSdk.FromDocument(deck with { Id = Guid.NewGuid() });
        byte[] existing = "caller-owned output"u8.ToArray();
        using var rejected = new MemoryStream();
        rejected.Write(existing);
        rejected.Position = 3;
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => foreign.RenderPagePngWithPreflightAsync(rejected, plan));
        Assert.Equal("REVISION_CONFLICT", error.Diagnostic.Code);
        Assert.Equal(existing, rejected.ToArray());
        Assert.Equal(3, rejected.Position);
    }

    [Fact]
    public async Task InvalidPageRequestsAndMismatchedSnapshotFailBeforeWriting()
    {
        var deck = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#E0E5F3", [])], 14_000, 14_000);
        await using var session = PowerPointSdk.FromDocument(deck);
        await AssertRejected(new(Dpi: 35), "INVALID_ARGUMENT");
        await AssertRejected(new(PageNumber: 2), "INVALID_ARGUMENT");
        await AssertRejected(new(Clip: new(0, 13_999, 20, 5)), "INVALID_ARGUMENT");
        await AssertRejected(new(Dpi: 600), "RESOURCE_LIMIT");

        var snapshot = session.GetSnapshot();
        var options = new PngPageOptions(Dpi: 600, Clip: new(0, 0, 48, 24));
        var plan = await DocumentOutput.PreflightPagePngAsync(snapshot, options);
        Assert.Equal((400, 200), (plan.Image.PixelWidth, plan.Image.PixelHeight));
        byte[] existing = "previous output bytes"u8.ToArray();
        using var output = new MemoryStream();
        output.Write(existing);
        output.Position = 2;
        await Assert.ThrowsAsync<EditConflictException>(() =>
            DocumentOutput.RenderPagePngWithPreflightAsync(snapshot with { Revision = snapshot.Revision + 1 }, output, plan));
        var sameIdentityDifferentModel = deck with { Width = 13_000 };
        await Assert.ThrowsAsync<EditConflictException>(() =>
            DocumentOutput.RenderPagePngWithPreflightAsync(new(snapshot.Revision, sameIdentityDifferentModel), output, plan));
        var alteredReceipt = plan with { Image = plan.Image with { PixelWidth = plan.Image.PixelWidth + 1 } };
        await Assert.ThrowsAsync<EditConflictException>(() =>
            DocumentOutput.RenderPagePngWithPreflightAsync(snapshot, output, alteredReceipt));
        var alteredRenderer = plan with { RendererVersion = "other-renderer" };
        await Assert.ThrowsAsync<EditConflictException>(() =>
            DocumentOutput.RenderPagePngWithPreflightAsync(snapshot, output, alteredRenderer));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DocumentOutput.RenderPagePngWithPreflightAsync(snapshot, output, plan, cancellation.Token));
        Assert.Equal(existing, output.ToArray());
        Assert.Equal(2, output.Position);

        var folder = Directory.CreateTempSubdirectory("works-png-preflight-");
        string destination = Path.Combine(folder.FullName, "existing.png");
        try
        {
            await File.WriteAllBytesAsync(destination, existing);
            await Assert.ThrowsAsync<EditConflictException>(() =>
                DocumentOutput.ExportPagePngWithPreflightAsync(snapshot, destination, alteredRenderer, true, null, default));
            Assert.Equal(existing, await File.ReadAllBytesAsync(destination));
            Assert.Empty(folder.EnumerateFiles(".jalium-*.tmp"));
        }
        finally
        {
            foreach (var file in folder.EnumerateFiles()) file.Delete();
            folder.Delete();
        }

        async Task AssertRejected(PngPageOptions invalid, string code)
        {
            var error = await Assert.ThrowsAsync<WorksSdkException>(() => session.PreflightPagePngAsync(invalid));
            Assert.Equal(code, error.Diagnostic.Code);
        }
    }

    private static PresentationDocument GraphicsDeck()
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(18, 14, 30, 28), Fill: "#314F88");
        return new(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#FFF0BB", []),
            new Slide(Guid.NewGuid(), "#274A24", [], Hidden: true), new Slide(Guid.NewGuid(), "#F2EDE1", [shape])], 160, 96);
    }
}
