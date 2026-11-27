using System.Collections.Immutable;
using System.Numerics;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class ManagedWordPngTests
{
    [Theory]
    [InlineData(72)]
    [InlineData(144)]
    public async Task ManagedTablePngKeepsFillsBordersAndClippingAcrossTiles(double dpi)
    {
        if (!NativeWordPdfTests.CanUseManagedTableFonts()) return;
        var document = NativeWordPdfTests.WordTableFixture(wide: true);
        var snapshot = DocumentSession.FromDocument(document).Snapshot;
        var options = new PngPageOptions(Dpi: dpi, Background: PngBackground.Transparent);
        var clipped = options with { Clip = new(1444, 12, 218, 123) };
        Assert.NotNull(DocumentOutput.PrepareManagedWordPng(snapshot, document, options, null, default));
        Assert.NotNull(DocumentOutput.PrepareManagedWordPng(snapshot, document, clipped, null, default));
        int scale = (int)(dpi / 72);
        var full = await Render(snapshot, options);
        var region = await Render(snapshot, clipped);
        Assert.Equal((218 * scale, 123 * scale), (region.Width, region.Height));
        for (int y = 0; y < region.Height; y++)
            Assert.True(full.Pixels.AsSpan(((y + 12 * scale) * full.Width + 1444 * scale) * 4, region.Width * 4)
                .SequenceEqual(region.Pixels.AsSpan(y * region.Width * 4, region.Width * 4)), $"Tile crop differs at row {y}.");
        var nextPage = options with { PageNumber = 2 };
        Assert.NotNull(DocumentOutput.PrepareManagedWordPng(snapshot, document, nextPage, null, default));
        var continued = await Render(snapshot, nextPage);

        AssertPixel(full, 1620, 55, 0xDF, 0xF0, 0xEC, 255);
        AssertPixel(full, 1620, 83, 0xED, 0xF2, 0xF7, 255);
        AssertPixel(continued, 1620, 30, 0xDF, 0xF0, 0xEC, 255);
        AssertPixel(continued, 1620, 62, 0xED, 0xF2, 0xF7, 255);
        Assert.InRange(full.Pixels[((55 * scale) * full.Width + 1450 * scale - 1) * 4 + 3], 1, 254);

        var legacy = await Render(snapshot with { Document = document with { PageDecorations = new() } }, options);
        AssertPixel(legacy, 1620, 55, 0xDF, 0xF0, 0xEC, 255);
        AssertPixel(legacy, 1620, 83, 0xED, 0xF2, 0xF7, 255);

        void AssertPixel(DecodedRaster image, int x, int y, byte red, byte green, byte blue, byte alpha) =>
            Assert.Equal(new[] { red, green, blue, alpha },
                image.Pixels.AsSpan((y * scale * image.Width + x * scale) * 4, 4).ToArray());

        static async Task<DecodedRaster> Render(DocumentSnapshot source, PngPageOptions request)
        {
            using var output = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(source, output, request);
            return RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray()));
        }
    }

    [Theory]
    [InlineData(72)]
    [InlineData(144)]
    public async Task InlinePictureKeepsCropRotationTransparencyAndBodyTextAcrossTileSeams(double dpi)
    {
        if (!OperatingSystem.IsWindows() && (!LinuxFontIdentity.TryCreate(out var fonts) ||
            fonts.Match("DejaVu Sans", isBold: false, italic: false) is null)) return;
        string face = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        byte[] colors = Enumerable.Range(0, 16).SelectMany(index => index % 4 == 0 ? new byte[] { 223, 31, 45, 255 } :
            index < 8 ? new byte[] { 38, 150, 75, 255 } : new byte[] { 40, 100, 220, 160 }).ToArray();
        var asset = RasterAsset.Read(PngPageWriter.EncodeRgba(4, 4, colors));
        var photo = new TextPicture(Guid.NewGuid(), asset.Id, 64, 52, new(.25, 0, 0, 0), Rotation: 90);
        var paragraph = new TextParagraph(Guid.NewGuid(), [TextRun.FromPicture(photo),
            new("Hello. hold the line.", new(face, 10.5, "#273D56"))]);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new(1715, 150, Left: 1510, Top: 22, Right: 15, Bottom: 22))
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset)
        };
        var snapshot = new DocumentSnapshot(2, document);
        var options = new PngPageOptions(Dpi: dpi, Background: PngBackground.Transparent);
        var region = new LogicalBounds(1506, 20, 175, 76);
        var croppedOptions = options with { Clip = region };
        Assert.NotNull(DocumentOutput.PrepareManagedWordPng(snapshot, document, options, null, default));
        Assert.NotNull(DocumentOutput.PrepareManagedWordPng(snapshot, document, croppedOptions, null, default));
        var full = await Render(snapshot, options);
        var crop = await Render(snapshot, croppedOptions);
        int scale = (int)(dpi / 72);
        Assert.Equal((1715 * scale, 150 * scale), (full.Width, full.Height));
        Assert.Equal((175 * scale, 76 * scale), (crop.Width, crop.Height));
        for (int y = 0; y < crop.Height; y++)
        {
            int start = ((y + 20 * scale) * full.Width + 1506 * scale) * 4;
            Assert.True(full.Pixels.AsSpan(start, crop.Width * 4).SequenceEqual(crop.Pixels.AsSpan(y * crop.Width * 4, crop.Width * 4)),
                $"Pixel band differs at row {y}.");
        }

        AssertPixel(full, 1509, 52, 0, 0, 0, 0);
        AssertPixel(full, 1517, 52, 40, 100, 220, 160);
        AssertPixel(full, 1553, 52, 38, 150, 75, 255);
        AssertPixel(full, 1562, 52, 0, 0, 0, 0);
        Assert.Contains(Enumerable.Range(75 * scale, 15 * scale), row =>
            Enumerable.Range(1563 * scale, 94 * scale).Any(column => full.Pixels[(row * full.Width + column) * 4 + 3] > 80));

        var forced = document with { PageDecorations = new() };
        var legacy = await Render(snapshot with { Document = forced }, options);
        AssertPixel(legacy, 1553, 52, 38, 150, 75, 255);
        int transparentPixel = (52 * scale * legacy.Width + 1517 * scale) * 4;
        ReadOnlySpan<byte> expected = [40, 100, 220, 160];
        for (int channel = 0; channel < 4; channel++)
            Assert.InRange(legacy.Pixels[transparentPixel + channel] - expected[channel], -2, 2);

        void AssertPixel(DecodedRaster image, int x, int y, byte red, byte green, byte blue, byte alpha) =>
            Assert.Equal(new[] { red, green, blue, alpha },
                image.Pixels.AsSpan(((y * scale) * image.Width + x * scale) * 4, 4).ToArray());

        static async Task<DecodedRaster> Render(DocumentSnapshot source, PngPageOptions request)
        {
            using var output = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(source, output, request);
            return RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray()));
        }
    }

    [Fact]
    public void TrueTypeContourUsesImpliedOnCurvePointsAndClosesAtItsStart()
    {
        var outline = new OpenTypeOutline(
        [
            [new(0, 0, false), new(6, 0, false), new(6, 6, true), new(0, 6, false)]
        ]);
        var path = WordGlyphPath.Create(outline);
        Assert.Equal(new(FixedPathVerb.Move, new(0, 3)), path[0]);
        Assert.Equal(new(FixedPathVerb.Cubic, new(3, 0), new(0, 1), new(1, 0)), path[1]);
        Assert.Equal(new(FixedPathVerb.Cubic, new(6, 6), new(5, 0), new(6, 2)), path[2]);
        Assert.Equal(new Vector2(0, 3), path[3].End);
        Assert.Equal(new(FixedPathVerb.Close, new(0, 3)), path[4]);
    }

    [Fact]
    public async Task WordPngKeepsSectionSizeRunningBandsAndPixelAlignedCrop()
    {
        string family = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        var first = TextParagraph.Create("First page");
        var styled = new TextParagraph(Guid.NewGuid(), [new TextRun("Final résumé", new(family, 42, "#234F7A", Bold: true, Underline: true))],
            Alignment: ParagraphAlignment.Right);
        var page = new PageSetup(930, 186, 20, 40, 22, 30);
        var document = new TextDocument(Guid.NewGuid(), [first, styled], page)
        {
            SectionBreaks = [new(first.Id, Page: page with { Width = 935 })],
            HeaderFooter = new(Header: new("Packet {PAGE} of {NUMPAGES}"), HeaderDistance: 12)
        };
        var snapshot = new DocumentSnapshot(3, document);
        var options = new PngPageOptions(2, 144, Background: PngBackground.Transparent);
        using var full = new MemoryStream();
        var complete = await DocumentOutput.RenderPagePngAsync(snapshot, full, options);
        Assert.Equal((3L, 2, 1870, 372), (complete.Revision, complete.PageNumber, complete.PixelWidth, complete.PixelHeight));
        var image = RasterAssetDecoder.Decode(RasterAsset.Read(full.ToArray()));
        Assert.Equal(new byte[4], image.Pixels[..4]);
        Assert.Contains(Enumerable.Range(24 * image.Width, 45 * image.Width), pixel => image.Pixels[pixel * 4 + 3] > 0);
        var clip = new LogicalBounds(728, 38, 192, 62);
        using var region = new MemoryStream();
        var cropped = await DocumentOutput.RenderPagePngAsync(snapshot, region, options with { Clip = clip });
        Assert.Equal((384, 124), (cropped.PixelWidth, cropped.PixelHeight));
        var pixels = RasterAssetDecoder.Decode(RasterAsset.Read(region.ToArray()));
        Assert.Contains(Enumerable.Range(0, pixels.Width * pixels.Height), pixel =>
            pixels.Pixels[pixel * 4 + 2] == 0x7A && pixels.Pixels[pixel * 4 + 3] == 255);
        for (int row = 0; row < pixels.Height; row++)
        {
            int expected = ((row + 76) * image.Width + 1456) * 4;
            Assert.True(pixels.Pixels.AsSpan(row * pixels.Width * 4, pixels.Width * 4)
                .SequenceEqual(image.Pixels.AsSpan(expected, pixels.Width * 4)), $"Pixel band differs at row {row}.");
        }
    }

    [Theory]
    [InlineData(36, 1, "Segoe UI", ".")]
    [InlineData(36, 1.5, "Arial", "i. . .")]
    [InlineData(72, 2, "Segoe UI", "i. , -")]
    public async Task SubpixelWordTextKeepsHintedInkAndPixelPlacement(double dpi, double points, string family, string text)
    {
        if (!OperatingSystem.IsWindows()) return;
        var paragraph = new TextParagraph(Guid.NewGuid(), [new TextRun(text, new(family, points))]);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new(160, 110, 15, 15, 15, 15));
        var options = new PngPageOptions(Dpi: dpi, Background: PngBackground.Transparent);
        using var actual = new MemoryStream();
        using var hinted = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(new(0, document), actual, options);
        await DocumentOutput.RenderPagePngAsync(new(0, document with { PageDecorations = new() }), hinted, options);
        var output = RasterAssetDecoder.Decode(RasterAsset.Read(actual.ToArray()));
        var oracle = RasterAssetDecoder.Decode(RasterAsset.Read(hinted.ToArray()));
        Assert.Equal((oracle.Width, oracle.Height), (output.Width, output.Height));
        int visible = 0;
        for (int alpha = 3; alpha < output.Pixels.Length; alpha += 4)
        {
            int observed = output.Pixels[alpha], expected = oracle.Pixels[alpha];
            Assert.Equal(expected != 0, observed != 0);
            Assert.InRange(observed - expected, -2, 2);
            if (observed != 0) visible++;
        }
        Assert.True(visible > 0);
    }

    [Fact]
    public async Task HintedWordCropMatchesFullPageAcrossTileSeams()
    {
        if (!OperatingSystem.IsWindows()) return;
        var paragraph = new TextParagraph(Guid.NewGuid(), [new TextRun("Thin print: i. , - résumé 2026", new("Arial", 9, "#244F7A"))],
            Alignment: ParagraphAlignment.Right);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new(1700, 160, 32, 52, 75, 32));
        var snapshot = new DocumentSnapshot(0, document);
        var options = new PngPageOptions(Dpi: 72, Background: PngBackground.Transparent);
        var bounds = new LogicalBounds(1500, 50, 147, 35);
        using var full = new MemoryStream();
        using var crop = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, full, options);
        await DocumentOutput.RenderPagePngAsync(snapshot, crop, options with { Clip = bounds });
        var page = RasterAssetDecoder.Decode(RasterAsset.Read(full.ToArray()));
        var region = RasterAssetDecoder.Decode(RasterAsset.Read(crop.ToArray()));
        bool leftOfTile = false, rightOfTile = false;
        for (int row = 0; row < region.Height; row++)
        {
            var actual = region.Pixels.AsSpan(row * region.Width * 4, region.Width * 4);
            var expected = page.Pixels.AsSpan(((row + 50) * page.Width + 1500) * 4, actual.Length);
            Assert.True(actual.SequenceEqual(expected), $"Pixel band differs at row {row}.");
            for (int column = 0; column < region.Width; column++)
            {
                if (actual[column * 4 + 3] == 0) continue;
                leftOfTile |= column < 36;
                rightOfTile |= column >= 36;
            }
        }
        Assert.True(leftOfTile && rightOfTile);
    }
}
