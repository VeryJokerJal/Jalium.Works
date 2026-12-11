using System.Buffers.Binary;
using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;

namespace Jalium.Works.Tests;

public sealed class PngPageTests
{
    [Fact]
    public async Task GraphicalSlideSharesItsSceneAndKeepsTransformedPixelsAcrossCrops()
    {
        var png = RasterAsset.Read(PngPageWriter.EncodeRgba(2, 2,
            [255, 0, 0, 255, 0, 0, 255, 128, 255, 0, 0, 255, 0, 0, 255, 128]));
        var svg = SlideVisualAsset.ReadSvg("""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 80 60">
              <path fill="#127C63" fill-rule="evenodd" d="M0 0h80v60H0z M18 12h44v36H18z"/>
              <path d="M3 5Q40 40 78 5" fill="none" stroke="#CFB649" stroke-width="3" stroke-linecap="round"/>
            </svg>
            """u8);
        var slide = new Slide(Guid.NewGuid(), "#F4F7FA",
        [
            new(Guid.NewGuid(), SlideObjectKind.Image, new(758, 46, 100, 80), Rotation: 9, AssetId: png.Id, Crop: new(.05, 0, .15, 0)),
            new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(723, 91, 72, 60), Rotation: -8) { Visual = new(SlideVisualKind.Svg, svg.Id) }
        ]);
        var deck = new PresentationDocument(Guid.NewGuid(), [slide], 910, 181)
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(png.Id, png),
            VisualAssets = ImmutableDictionary<Guid, SlideVisualAsset>.Empty.Add(svg.Id, svg)
        };
        await using var session = PowerPointSdk.FromDocument(deck);
        var options = new PngPageOptions(Dpi: 144, Background: PngBackground.Transparent);
        using var full = new MemoryStream();
        await session.RenderPagePngAsync(full, options);
        Assert.Equal(1, PowerPointSdk.GetPageRenderStatistics(session).RecordedPages);

        var layout = await session.LayoutAsync();
        Assert.True(layout.FixedPagePdf.AsSpan().StartsWith("%PDF-1.7"u8));
        var page = Assert.Single(layout.Pages);
        Assert.Equal(new LayoutRect(0, 0, 910, 181), page.Bounds);
        Assert.Equal(slide.Objects.Select(shape => shape.Id), page.Content.Select(node => node.Id));
        Assert.All(page.Content, node => Assert.Equal(LayoutRole.Image, node.Role));
        Assert.Equal(1, PowerPointSdk.GetPageRenderStatistics(session).ReusedPages);

        var crop = new LogicalBounds(712, 34, 155, 125);
        using var clipped = new AsyncOnlyOutput();
        await session.RenderPagePngAsync(clipped, options with { Clip = crop });
        Assert.Equal(2, PowerPointSdk.GetPageRenderStatistics(session).ReusedPages);
        var complete = RasterAssetDecoder.Decode(RasterAsset.Read(full.ToArray()));
        var region = RasterAssetDecoder.Decode(RasterAsset.Read(clipped.ToArray()));
        Assert.Equal((310, 250), (region.Width, region.Height));
        for (int row = 0; row < region.Height; row++)
            Assert.True(region.Pixels.AsSpan(row * region.Width * 4, region.Width * 4).SequenceEqual(
                complete.Pixels.AsSpan(((row + 68) * complete.Width + 1424) * 4, region.Width * 4)), $"Pixel band differs at row {row}.");
        Assert.Equal(0, complete.Pixels[3]);
        int red = (80 * 2 * complete.Width + 770 * 2) * 4;
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, complete.Pixels.AsSpan(red, 4).ToArray());
        int translucent = (85 * 2 * complete.Width + 838 * 2) * 4;
        Assert.InRange(complete.Pixels[translucent + 3], 120, 170);
    }

    [Fact]
    public async Task CropInAPinnedRevisionMatchesTheSamePixelsAcrossBands()
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new LogicalBounds(724, 35, 131, 222),
            Fill: "#357E93", Stroke: "#153541", Rotation: 14);
        var first = new Slide(Guid.NewGuid(), "#FFF0BB", []);
        var hidden = new Slide(Guid.NewGuid(), "#274A24", [], Hidden: true);
        var second = new Slide(Guid.NewGuid(), "#96B3C1", [shape]);
        var deck = new PresentationDocument(Guid.NewGuid(), [first, hidden, second], 930, 300);
        await using var session = PowerPointSdk.FromDocument(deck);
        session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, Guid.NewGuid(), "tester",
            [new SetSlides([first, hidden, second with { Background = "#8F4C29" }])]));

        using var full = new MemoryStream();
        var options = new PngPageOptions(2, 144, Background: PngBackground.Transparent);
        await session.RenderPagePngAsync(full, options, revision: 0);
        var crop = new LogicalBounds(713, 38, 158, 228);
        using var clipped = new AsyncOnlyOutput();
        var receipt = await session.RenderPagePngAsync(clipped, options with { Clip = crop }, revision: 0);
        Assert.Equal(new PngPageReceipt(0, 2, 144, 316, 456, crop, PngBackground.Transparent), receipt);
        using var source = SKBitmap.Decode(full.ToArray());
        byte[] clipBytes = clipped.ToArray();
        using var decoded = SKBitmap.Decode(clipBytes);
        Assert.Equal(0, source.GetPixel(0, 0).Alpha);
        Assert.Equal(new SKColor(0x35, 0x7E, 0x93), decoded.GetPixel(100, 200));
        for (int y = 0; y < decoded.Height; y++)
            Assert.True(decoded.GetPixelSpan(0, y)[..(decoded.Width * 4)].SequenceEqual(
                source.GetPixelSpan(1426, 76 + y)[..(decoded.Width * 4)]), $"Pixel band differs at cropped row {y}.");

        var metadata = ReadPngMetadata(clipBytes);
        Assert.True(metadata.Srgb);
        Assert.Equal(5669, metadata.PixelsPerMeter);

        using var old = new MemoryStream();
        using var updated = new MemoryStream();
        await session.RenderPagePngAsync(old, options with { Background = PngBackground.Document }, revision: 0);
        var current = await session.RenderPagePngAsync(updated, options with { Background = PngBackground.Document });
        using var oldBitmap = SKBitmap.Decode(old.ToArray());
        using var updatedBitmap = SKBitmap.Decode(updated.ToArray());
        Assert.Equal(1, current.Revision);
        Assert.Equal(new SKColor(0x96, 0xB3, 0xC1), oldBitmap.GetPixel(0, 0));
        Assert.Equal(new SKColor(0x8F, 0x4C, 0x29), updatedBitmap.GetPixel(0, 0));
    }

    [Theory]
    [InlineData(73, 23, 45)]
    [InlineData(600, 19, 27)]
    public async Task PixelAlignedCropSurvivesRoundoffInPointCoordinates(int dpi, int left, int width)
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(2, 2, 65, 32),
            Fill: "#193C79", Stroke: "#59B1C4", Rotation: 9);
        var deck = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), null, [shape])], 90, 70);
        var snapshot = new DocumentSnapshot(0, deck);
        var options = new PngPageOptions(Dpi: dpi, Background: PngBackground.Transparent);
        using var full = new MemoryStream();
        using var crop = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, full, options);
        var receipt = await DocumentOutput.RenderPagePngAsync(snapshot, crop, options with
        {
            Clip = new(left * 72d / dpi, 0, width * 72d / dpi, 45 * 72d / dpi)
        });
        Assert.Equal((width, 45), (receipt.PixelWidth, receipt.PixelHeight));
        var complete = RasterAssetDecoder.Decode(RasterAsset.Read(full.ToArray()));
        var region = RasterAssetDecoder.Decode(RasterAsset.Read(crop.ToArray()));
        for (int row = 0; row < region.Height; row++)
            Assert.True(region.Pixels.AsSpan(row * width * 4, width * 4).SequenceEqual(
                complete.Pixels.AsSpan((row * complete.Width + left) * 4, width * 4)), $"Pixel band differs at row {row}.");
    }

    [Fact]
    public async Task DenseGraphicalSlideWorksWithAnAsyncOnlyStream()
    {
        var layers = Enumerable.Range(0, 110).Select(index => new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle,
            new(0, 0, 1540, 128), Fill: index == 109 ? "#235854" : "#B19B34")).ToImmutableArray();
        var deck = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), null, layers)], 1540, 128);
        using var output = new AsyncOnlyOutput();
        await DocumentOutput.RenderPagePngAsync(new(0, deck), output, new PngPageOptions(Dpi: 72));
        using var png = SKBitmap.Decode(output.ToArray());
        Assert.Equal(new SKColor(0x23, 0x58, 0x54), png.GetPixel(500, 80));
    }

    [Fact]
    public async Task PreflightAndAsyncOnlyStreamUseTheSameFixedPageFallbackForASlideTable()
    {
        var simple = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#FFFFFF", [])], 320, 180);
        var deck = NativePdfPresentationTextTests.WithUnsupportedSlide(simple);
        var snapshot = new DocumentSnapshot(5, deck);
        var plan = await DocumentOutput.PreflightPagePngAsync(snapshot, new PngPageOptions(PageNumber: 2, Dpi: 72));
        Assert.Equal("works-png-fixed-page-1", plan.RendererVersion);
        Assert.Equal((5L, 2, 320, 180), (plan.Image.Revision, plan.Image.PageNumber, plan.Image.PixelWidth, plan.Image.PixelHeight));

        using var prepared = new AsyncOnlyOutput();
        Assert.Equal(plan.Image, await DocumentOutput.RenderPagePngWithPreflightAsync(snapshot, prepared, plan));
        using var ordinary = new MemoryStream();
        var report = await DocumentOutput.RenderPagePngWithEnvironmentAsync(snapshot, ordinary, plan.Options);
        Assert.Equal(plan.RendererVersion, report.Environment.RendererVersion);
        Assert.Equal(ordinary.ToArray(), prepared.ToArray());
    }

    [Fact]
    public async Task RefusesInvalidRegionsAndKeepsAnExistingFileWhenEncodingFails()
    {
        var deck = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#E0E5F3", [])], 14_000, 14_000);
        await using var session = PowerPointSdk.FromDocument(deck);
        using var output = new MemoryStream();
        var budget = await Assert.ThrowsAsync<WorksSdkException>(() => session.RenderPagePngAsync(output, new PngPageOptions(Dpi: 600)));
        Assert.Equal("RESOURCE_LIMIT", budget.Diagnostic.Code);
        Assert.Equal(0, output.Length);

        var invalid = new PngPageOptions(Clip: new LogicalBounds(0, 13_999, 20, 5));
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => session.RenderPagePngAsync(output, invalid));
        Assert.Equal("INVALID_ARGUMENT", error.Diagnostic.Code);
        Assert.Equal(0, output.Length);

        var exact = await session.RenderPagePngAsync(output, new PngPageOptions(Dpi: 600, Clip: new LogicalBounds(0, 0, 960, 24)));
        Assert.Equal(8000, exact.PixelWidth);
        Assert.Equal(200, exact.PixelHeight);

        string file = Path.Combine(Path.GetTempPath(), $"works-png-{Guid.NewGuid():N}.png");
        await File.WriteAllTextAsync(file, "existing");
        try
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => DocumentOutput.ExportPagePngAsync(
                session.GetSnapshot(), file, new PngPageOptions(PageNumber: 2, Clip: new LogicalBounds(0, 0, 48, 48)), overwrite: true));
            Assert.Equal("existing", await File.ReadAllTextAsync(file));

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                DocumentOutput.ExportPagePngAsync(session.GetSnapshot(), file, new PngPageOptions(), true, cancellation.Token));
            Assert.Equal("existing", await File.ReadAllTextAsync(file));
        }
        finally { File.Delete(file); }
    }

    private static (bool Srgb, int PixelsPerMeter) ReadPngMetadata(ReadOnlySpan<byte> bytes)
    {
        bool srgb = false;
        int density = 0;
        for (int offset = 8; offset < bytes.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(bytes[offset..]);
            var tag = bytes.Slice(offset + 4, 4);
            if (tag.SequenceEqual("sRGB"u8))
                srgb = bytes[offset + 8] == 0;
            if (tag.SequenceEqual("pHYs"u8))
                density = BinaryPrimitives.ReadInt32BigEndian(bytes[(offset + 8)..]);
            offset += length + 12;
        }
        return (srgb, density);
    }

    private sealed class AsyncOnlyOutput : Stream
    {
        private readonly MemoryStream _content = new();
        public byte[] ToArray() => _content.ToArray();
        public override bool CanWrite => true;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _content.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _content.Dispose();
            base.Dispose(disposing);
        }
    }
}
