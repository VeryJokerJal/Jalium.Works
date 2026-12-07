using System.Numerics;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePresentationPngTests
{
    [Fact]
    public async Task LinuxShapedSlideTextKeepsLogicalSearchAndRasterMarks()
    {
        if (!LinuxFontIdentity.TryCreate(out var fonts) || fonts.Match("DejaVu Sans", false, false) is null) return;
        const string text = "بِسْمِ سلام";
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(32, 24, 220, 52), text, 21, "#263954")
        {
            TextBox = new(LatinFont: "DejaVu Sans", Wrap: false, Fit: SlideTextFit.None)
        };
        var deck = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#FFFFFF", [item])], 300, 130);
        await using var session = PowerPointSdk.FromDocument(deck);
        using var pdf = new MemoryStream();
        var report = await session.ExportWithEnvironmentAsync(pdf, "Text", FixedPageSettings.Capture());
        Assert.Equal(DocumentOutput.ManagedPresentationPdfVersion, report.RendererVersion);
        Assert.True(report.Environment!.FontManifestComplete);
        var bytes = pdf.ToArray();
        Assert.True(NativePdfStructure.TryReadFixedPageReplayPages(bytes, 1, out _, default));
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 1, out _, default));
        Assert.Contains(text, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        var search = await DocumentOutput.SearchPdfTextAsync([.. bytes], text);
        Assert.NotEmpty(Assert.Single(Assert.Single(search.Hits).Occurrences).Bounds);

        var options = new PngPageOptions(Dpi: 144, Clip: new(32, 24, 220, 52), Background: PngBackground.Transparent);
        Assert.NotNull(DocumentOutput.PrepareManagedPresentationPng(session.GetSnapshot(), deck, options, default));
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, options);
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.True(HasDarkInk(raster, 0, 0, raster.Width, raster.Height));
    }

    [Theory]
    [InlineData(72)]
    [InlineData(144)]
    public async Task LinuxRichTextKeepsWholeSpansAndUnderlineWhenHintingCannotDrawAFont(double dpi)
    {
        if (!LinuxFontIdentity.TryCreate(out var fonts) || fonts.Match("DejaVu Sans", false, false) is null ||
            fonts.Match("DejaVu Sans", true, false) is null) return;
        var text = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(1490, 25, 142, 44), "", 14, "#192D42")
            .WithRichText(new([new([new("Works ", new(Bold: true)), new("layout", new(Color: "#174D2F", Underline: true))])]))
            with { TextBox = new(LatinFont: "DejaVu Sans") };
        var deck = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#FFFFFF", [text])], 1650, 100);
        var snapshot = new DocumentSnapshot(4, deck);
        var options = new PngPageOptions(Dpi: dpi, Background: PngBackground.Transparent);
        var region = new LogicalBounds(1483, 20, 152, 61);
        var clipped = options with { Clip = region };
        Assert.NotNull(DocumentOutput.PrepareManagedPresentationPng(snapshot, deck, options, default));
        Assert.NotNull(DocumentOutput.PrepareManagedPresentationPng(snapshot, deck, clipped, default));
        var full = await Render(options);
        var crop = await Render(clipped);
        int scale = (int)(dpi / 72);
        for (int y = 0; y < crop.Height; y++)
        {
            int offset = ((y + 20 * scale) * full.Width + 1483 * scale) * 4;
            Assert.True(full.Pixels.AsSpan(offset, crop.Width * 4)
                .SequenceEqual(crop.Pixels.AsSpan(y * crop.Width * 4, crop.Width * 4)), $"Pixel row {y}");
        }
        Assert.True(HasDarkInk(crop, 7 * scale, 5 * scale, 48 * scale, 24 * scale));
        Assert.Contains(Enumerable.Range(12 * scale, 11 * scale), y =>
        {
            int consecutive = 0;
            for (int x = 40 * scale; x < 111 * scale; x++)
            {
                int offset = (y * crop.Width + x) * 4;
                bool green = crop.Pixels[offset] == 23 && crop.Pixels[offset + 1] == 77 &&
                    crop.Pixels[offset + 2] == 47 && crop.Pixels[offset + 3] >= 100;
                consecutive = green ? consecutive + 1 : 0;
                if (consecutive >= 25 * scale) return true;
            }
            return false;
        });

        async Task<DecodedRaster> Render(PngPageOptions request)
        {
            using var output = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(snapshot, output, request);
            return RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray()));
        }
    }

    [Theory]
    [InlineData(72)]
    [InlineData(144)]
    public async Task LinuxUprightStaticFontSlideExportsTextWithGraphicsAndCrops(double dpi)
    {
        if (!LinuxFontIdentity.TryCreate(out var fonts) || fonts.Match("DejaVu Sans", false, false) is null ||
            fonts.Match("DejaVu Sans", true, false) is null) return;
        var deck = LinuxSlideFixture();
        await using var session = PowerPointSdk.FromDocument(deck);
        var snapshot = session.GetSnapshot();
        var options = new PngPageOptions(Dpi: dpi, Background: PngBackground.Transparent);
        var region = new LogicalBounds(1464, 16, 177, 70);
        Assert.NotNull(DocumentOutput.PrepareManagedPresentationPng(snapshot, deck, options, default));
        Assert.NotNull(DocumentOutput.PrepareManagedPresentationPng(snapshot, deck, options with { Clip = region }, default));
        var full = await Render(options);
        var crop = await Render(options with { Clip = region });
        int scale = (int)(dpi / 72);
        Assert.Equal((177 * scale, 70 * scale), (crop.Width, crop.Height));
        for (int y = 0; y < crop.Height; y++)
            Assert.True(full.Pixels.AsSpan(((y + 16 * scale) * full.Width + 1464 * scale) * 4, crop.Width * 4)
                .SequenceEqual(crop.Pixels.AsSpan(y * crop.Width * 4, crop.Width * 4)), $"Pixel row {y}");
        AssertPixel(full, 1470 * scale, 20 * scale, 230, 241, 237, 255);
        AssertPixel(full, 1620 * scale, 68 * scale, 25, 86, 126, 255);
        Assert.True(HasDarkInk(full, 1487 * scale, 27 * scale, 1590 * scale, 73 * scale));

        var native = await DocumentOutput.RenderPdfAsync(snapshot, "Release note");
        Assert.Equal(DocumentOutput.ManagedPresentationPdfVersion, native.RendererVersion);
        Assert.Single(await DocumentOutput.FindPdfAsync([.. native.Bytes], "Bold line."));
        var old = await DocumentOutput.RenderPdfAsync(snapshot with
        {
            Document = NativePdfPresentationTextTests.WithUnsupportedSlide(deck)
        }, "Release note");
        Assert.Null(old.RendererVersion);
        using var expectedPdf = PdfReader.Open(old.Bytes);
        using var actualPdf = PdfReader.Open(native.Bytes);
        var expected = expectedPdf.GetPage(1).Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
        var actual = actualPdf.GetPage(1).Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
        Assert.Equal(expected.Select(letter => letter.Value), actual.Select(letter => letter.Value));
        for (int index = 0; index < actual.Length; index++)
        {
            Assert.InRange(actual[index].StartBaseLine.X - expected[index].StartBaseLine.X, -.05, .05);
            Assert.InRange(actual[index].StartBaseLine.Y - expected[index].StartBaseLine.Y, -.05, .05);
        }

        async Task<DecodedRaster> Render(PngPageOptions request)
        {
            using var output = new MemoryStream();
            await session.RenderPagePngAsync(output, request);
            return RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray()));
        }
    }

    [Theory]
    [InlineData(72)]
    [InlineData(144)]
    public async Task LinuxRotatedTextUsesManagedClipAndMatchesCompatibilityInk(double dpi)
    {
        if (!LinuxFontIdentity.TryCreate(out var fonts) || fonts.Match("DejaVu Sans", false, false) is null) return;
        var bounds = new LogicalBounds(1489, 30, 118, 26);
        const float angle = -25;
        var text = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, bounds,
            "Rotate glyphs through clip", 13, "#192D42", Rotation: angle)
        {
            TextBox = new(LeftInset: 4, TopInset: 3, RightInset: 5, BottomInset: 13,
                Wrap: false, Fit: SlideTextFit.None, LatinFont: "DejaVu Sans")
        };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [text]);
        var deck = new PresentationDocument(Guid.NewGuid(), [slide], 1650, 100);
        var snapshot = new DocumentSnapshot(4, deck);
        var region = new LogicalBounds(1480, 8, 145, 82);
        var options = new PngPageOptions(Dpi: dpi, Background: PngBackground.Transparent);
        var cropped = options with { Clip = region };
        Assert.NotNull(DocumentOutput.PrepareManagedPresentationPng(snapshot, deck, options, default));
        Assert.NotNull(DocumentOutput.PrepareManagedPresentationPng(snapshot, deck, cropped, default));
        var full = await Render(snapshot, options);
        var crop = await Render(snapshot, cropped);
        int scale = (int)(dpi / 72);
        for (int y = 0; y < crop.Height; y++)
        {
            int offset = ((y + 8 * scale) * full.Width + 1480 * scale) * 4;
            Assert.True(full.Pixels.AsSpan(offset, crop.Width * 4)
                .SequenceEqual(crop.Pixels.AsSpan(y * crop.Width * 4, crop.Width * 4)), $"Pixel row {y}");
        }

        // A table outside the requested region forces the compatibility renderer without contributing pixels.
        var table = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(80, 15, 90, 45))
        {
            Table = SlideTable.Create(2, 2, 90, 45)
        };
        var legacyDeck = deck with { Slides = [slide with { Objects = [text, table] }] };
        var legacySnapshot = snapshot with { Document = legacyDeck };
        Assert.Null(DocumentOutput.PrepareManagedPresentationPng(legacySnapshot, legacyDeck, cropped, default));
        var legacy = await Render(legacySnapshot, cropped);
        Assert.Equal((legacy.Width, legacy.Height), (crop.Width, crop.Height));

        var ink = Ink(crop);
        var legacyInk = Ink(legacy);
        Assert.NotEmpty(ink);
        Assert.NotEmpty(legacyInk);
        var center = new Vector2((float)(bounds.X + bounds.Width / 2), (float)(bounds.Y + bounds.Height / 2));
        var invertRotation = Matrix3x2.CreateRotation(-angle * MathF.PI / 180, center);
        var clip = text.TextBox!.ContentBounds(bounds);
        bool reachesBottomEdge = false;
        foreach (var (x, y) in ink)
        {
            var point = Vector2.Transform(new((float)region.X + (x + .5f) / scale, (float)region.Y + (y + .5f) / scale),
                invertRotation);
            // An anti-aliased pixel can have ink when its center is just outside the rotated clip.
            Assert.InRange(point.X, clip.X - 1d / scale, clip.X + clip.Width + 1d / scale);
            Assert.InRange(point.Y, clip.Y - 1d / scale, clip.Y + clip.Height + 1d / scale);
            reachesBottomEdge |= point.Y > clip.Y + clip.Height - 1;
        }
        Assert.True(reachesBottomEdge);
        Assert.InRange(ink.Min(point => point.X) - legacyInk.Min(point => point.X), -scale, scale);
        Assert.InRange(ink.Max(point => point.X) - legacyInk.Max(point => point.X), -scale, scale);
        Assert.InRange(ink.Min(point => point.Y) - legacyInk.Min(point => point.Y), -scale, scale);
        Assert.InRange(ink.Max(point => point.Y) - legacyInk.Max(point => point.Y), -scale, scale);
        double coverage = Coverage(ink, legacyInk, scale), legacyCoverage = Coverage(legacyInk, ink, scale);
        // Outline and Skia edge sampling quantize half-opacity pixels differently. Compare total opacity separately.
        double opacityRatio = (double)Opacity(crop) / Opacity(legacy);
        Assert.True(coverage >= .95 && legacyCoverage >= .95 && opacityRatio is >= .75 and <= 1.30,
            $"Managed ink overlap {coverage:P2}, compatibility ink overlap {legacyCoverage:P2}, opacity ratio {opacityRatio:F3}");

        static async Task<DecodedRaster> Render(DocumentSnapshot source, PngPageOptions request)
        {
            using var output = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(source, output, request);
            return RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray()));
        }

        static HashSet<(int X, int Y)> Ink(DecodedRaster image)
        {
            var mask = new HashSet<(int, int)>();
            for (int y = 0; y < image.Height; y++)
                for (int x = 0; x < image.Width; x++)
                {
                    int offset = (y * image.Width + x) * 4;
                    if (image.Pixels[offset + 3] >= 128 && IsTextInk(image.Pixels, offset)) mask.Add((x, y));
                }
            return mask;
        }

        static long Opacity(DecodedRaster image)
        {
            long total = 0;
            for (int offset = 0; offset < image.Pixels.Length; offset += 4)
                if (IsTextInk(image.Pixels, offset)) total += image.Pixels[offset + 3];
            return total;
        }

        // Blue glyphs and the orange overflow marker occupy different parts of the text frame.
        static bool IsTextInk(byte[] pixels, int offset) => pixels[offset + 2] > pixels[offset];

        static double Coverage(HashSet<(int X, int Y)> source, HashSet<(int X, int Y)> target, int radius)
        {
            int matches = source.Count(point =>
            {
                for (int y = point.Y - radius; y <= point.Y + radius; y++)
                    for (int x = point.X - radius; x <= point.X + radius; x++)
                        if (target.Contains((x, y))) return true;
                return false;
            });
            return (double)matches / source.Count;
        }
    }

    [Theory]
    [InlineData(72)]
    [InlineData(144)]
    [InlineData(216)]
    public async Task MixedTextGraphicsAndImageHaveStablePixelAlignedCrops(double dpi)
    {
        if (!OperatingSystem.IsWindows()) return;
        var deck = CreateDeckWithImage();
        await using var session = PowerPointSdk.FromDocument(deck);
        var snapshot = session.GetSnapshot();
        var options = new PngPageOptions(Dpi: dpi, Background: PngBackground.Transparent);
        var crop = new LogicalBounds(40, 60, 474, 195);
        var clippedOptions = options with { Clip = crop };
        Assert.NotNull(DocumentOutput.PrepareManagedPresentationPng(snapshot, deck, options, default));
        Assert.NotNull(DocumentOutput.PrepareManagedPresentationPng(snapshot, deck, clippedOptions, default));

        var (fullReceipt, full) = await Render(options);
        var (clippedReceipt, clipped) = await Render(clippedOptions);
        Assert.Equal(crop, clippedReceipt.Region);
        Assert.Equal("sRGB", fullReceipt.ColorSpace);
        int scale = (int)(dpi / 72);
        int offsetX = scale * (int)crop.X, offsetY = scale * (int)crop.Y;
        Assert.Equal(((int)crop.Width * scale, (int)crop.Height * scale), (clipped.Width, clipped.Height));
        for (int y = 0; y < clipped.Height; y++)
            Assert.True(full.Pixels.AsSpan(((y + offsetY) * full.Width + offsetX) * 4, clipped.Width * 4)
                .SequenceEqual(clipped.Pixels.AsSpan(y * clipped.Width * 4, clipped.Width * 4)), $"Row {y}");

        AssertPixel(full, 0, 0, 0, 0, 0, 0);
        AssertPixel(full, 405 * scale, 227 * scale, 30, 156, 107, 255);
        AssertPixel(full, 488 * scale, 227 * scale, 55, 110, 180, 255);
        AssertPixel(full, 18 * scale, 291 * scale, 25, 86, 126, 160);
        Assert.True(HasDarkInk(full, 394 * scale, 124 * scale, 471 * scale, 176 * scale));
        Assert.True(HasDarkInk(full, 49 * scale, 261 * scale, 150 * scale, 273 * scale));

        var (_, document) = await Render(options with { Background = PngBackground.Document });
        var (_, white) = await Render(options with { Background = PngBackground.White });
        AssertPixel(document, 0, 0, 238, 245, 243, 255);
        AssertPixel(white, 0, 0, 255, 255, 255, 255);

        async Task<(PngPageReceipt, DecodedRaster)> Render(PngPageOptions request)
        {
            using var output = new MemoryStream();
            var receipt = await session.RenderPagePngAsync(output, request);
            return (receipt, RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray())));
        }
    }

    [Fact]
    public async Task TextOverflowMarkerSurvivesAndUnsupportedShapesKeepCompatibilityRendering()
    {
        var deck = CreateDeckWithImage();
        var body = deck.Slides[0].Objects[2];
        var fixedFrame = body with { Bounds = body.Bounds with { Height = 68 }, TextBox = body.TextBox! with { Fit = SlideTextFit.None } };
        var slides = deck.Slides.SetItem(0, deck.Slides[0] with { Objects = deck.Slides[0].Objects.SetItem(2, fixedFrame) });
        deck = NativePdfPresentationTextTests.WithUnsupportedSlide(deck with { Slides = slides });
        var snapshot = new DocumentSnapshot(4, deck);
        var options = new PngPageOptions(Dpi: 72);
        if (OperatingSystem.IsWindows())
            Assert.NotNull(DocumentOutput.PrepareManagedPresentationPng(snapshot, deck, options, default));
        using var output = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, output, options);
        var rendered = RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray()));
        Assert.Contains(Enumerable.Range(0, 3), dot =>
        {
            int index = (154 * rendered.Width + 323 + 4 * dot) * 4;
            return rendered.Pixels[index] > 110 && rendered.Pixels[index + 1] < 125 && rendered.Pixels[index + 2] < 85;
        });
        var unsupported = options with { PageNumber = 3 };
        Assert.Null(DocumentOutput.PrepareManagedPresentationPng(snapshot, deck, unsupported, default));
        using var fallback = new MemoryStream();
        var receipt = await DocumentOutput.RenderPagePngAsync(snapshot, fallback, unsupported);
        Assert.Equal(3, receipt.PageNumber);
        Assert.Equal(552, RasterAsset.Read(fallback.ToArray()).PixelWidth);
    }

    internal static PresentationDocument CreateDeckWithImage()
    {
        var baseDeck = NativePdfPresentationTextTests.CreateDeck();
        const int width = 24, height = 12;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var pixel = pixels.AsSpan((y * width + x) * 4, 4);
                (pixel[0], pixel[1], pixel[2], pixel[3]) = x switch
                {
                    < 8 => ((byte)180, (byte)35, (byte)62, (byte)255),
                    < 16 => ((byte)30, (byte)156, (byte)107, (byte)255),
                    _ => ((byte)55, (byte)110, (byte)180, (byte)255)
                };
            }
        var image = RasterAsset.Read(PngPageWriter.EncodeRgba(width, height, pixels));
        var translucent = RasterAsset.Read(PngPageWriter.EncodeRgba(1, 1, [25, 86, 126, 160]));
        var photo = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(385, 207, 113, 39), AssetId: image.Id,
            Crop: new ImageCrop(1d / 3, 0, 0, 0));
        var transparentPhoto = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(9, 286, 24, 14), AssetId: translucent.Id);
        var smallText = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(46, 260, 155, 17), "Operations review", 11, "#334655")
        {
            TextBox = new(LatinFont: "Arial")
        };
        var first = baseDeck.Slides[0] with { Objects = baseDeck.Slides[0].Objects.Add(photo).Add(transparentPhoto).Add(smallText) };
        return baseDeck with
        {
            Slides = baseDeck.Slides.SetItem(0, first),
            Assets = baseDeck.Assets.Add(image.Id, image).Add(translucent.Id, translucent)
        };
    }

    internal static PresentationDocument LinuxSlideFixture()
    {
        var image = RasterAsset.Read(PngPageWriter.EncodeRgba(1, 1, [25, 86, 126, 255]));
        var panel = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(1455, 12, 187, 75), Fill: "#E6F1ED");
        var body = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(1484, 24, 152, 20), "Hello. hold the line.", 10.5, "#192D42")
        {
            TextBox = new(LatinFont: "DejaVu Sans")
        };
        var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(1484, 50, 116, 20), "Bold line. clean print", 9.5, "#192D42", Bold: true)
        {
            TextBox = new(LatinFont: "DejaVu Sans")
        };
        var photo = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(1605, 54, 26, 24), AssetId: image.Id);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [panel, body, title, photo]);
        var deck = new PresentationDocument(Guid.NewGuid(), [slide], 1650, 100);
        return deck with { Assets = deck.Assets.Add(image.Id, image) };
    }

    private static bool HasDarkInk(DecodedRaster image, int left, int top, int right, int bottom)
    {
        for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
            {
                int index = (y * image.Width + x) * 4;
                if (image.Pixels[index] < 96 && image.Pixels[index + 1] < 118 &&
                    image.Pixels[index + 2] < 130 && image.Pixels[index + 3] > 200) return true;
            }
        return false;
    }

    private static void AssertPixel(DecodedRaster image, int x, int y, byte r, byte g, byte b, byte a) =>
        Assert.Equal(new[] { r, g, b, a }, image.Pixels.AsSpan((y * image.Width + x) * 4, 4).ToArray());
}
