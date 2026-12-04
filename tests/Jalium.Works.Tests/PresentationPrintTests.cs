using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class PresentationPrintTests
{
    [Fact]
    public async Task PdfAndHighResolutionPngUseTheSameSelectedRevisionAndPaper()
    {
        var deck = Deck();
        await using var session = PowerPointSdk.FromDocument(deck);
        var job = PowerPointSdk.PreparePrint(session, Options() with { FirstSlide = 2 });
        Assert.Equal(new[] { 3, 4 }, job.SlideNumbers);
        Assert.Equal(new LogicalBounds(30, 20, 240, 180), job.PrintableArea);
        var hidden = PowerPointSdk.PreparePrint(session, job.Options with { IncludeHiddenSlides = true });
        Assert.Equal(new[] { 2, 3, 4 }, hidden.SlideNumbers);

        var latest = deck.Slides[2] with { Objects = [Caption("Changed", new(50, 50, 95, 24))] };
        session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, Guid.NewGuid(), "editor",
            [new SetSlides([deck.Slides[0], deck.Slides[1], latest, deck.Slides[3]])]));
        var pdf = await job.RenderPdfAsync("Frozen presentation");
        Assert.Equal(0, pdf.Revision);
        Assert.Equal(2, pdf.PageCount);
        using var parsed = PdfReader.Open(pdf.Bytes);
        foreach (var page in parsed.GetPages())
        {
            Assert.Equal(300, (double)page.Width);
            Assert.Equal(240, (double)page.Height);
        }
        string first = await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1);
        Assert.Contains("Portrait", first);
        Assert.DoesNotContain("Changed", first);
        Assert.DoesNotContain("Clipped", first);
        Assert.Contains("Last slide", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 2));
        Assert.All(parsed.GetPage(1).Letters, letter =>
        {
            Assert.InRange(letter.BoundingBox.Left, 30, 270);
            Assert.InRange(letter.BoundingBox.Right, 30, 270);
        });

        var full = await Render(job, new(Dpi: 144));
        var region = new LogicalBounds(28, 48, 42, 45);
        var crop = await Render(job, new(Dpi: 144, Clip: region));
        Assert.Equal((600, 480), (full.Width, full.Height));
        Assert.Equal((84, 90), (crop.Width, crop.Height));
        for (int y = 0; y < crop.Height; y++)
            Assert.True(full.Pixels.AsSpan(((y + 96) * full.Width + 56) * 4, crop.Width * 4)
                .SequenceEqual(crop.Pixels.AsSpan(y * crop.Width * 4, crop.Width * 4)), $"Pixel row {y}");
        Pixel(full, 59, 142, [255, 255, 255, 255]);
        Pixel(full, 80, 128, [223, 73, 29, 255]);
        Pixel(full, 80, 90, [255, 255, 255, 255]);
        Pixel(full, 530, 320, [240, 242, 244, 255]);

        using var sharp = new MemoryStream();
        var highResolution = await job.RenderPagePngAsync(sharp, new(2, 600, new(48, 54, 24, 12)));
        Assert.Equal((0L, 2, 200, 100), (highResolution.Revision, highResolution.PageNumber,
            highResolution.PixelWidth, highResolution.PixelHeight));
    }

    [Theory]
    [InlineData(PresentationPrintScale.Fit, true, true)]
    [InlineData(PresentationPrintScale.Fill, false, false)]
    [InlineData(PresentationPrintScale.ActualSize, true, false)]
    public async Task PaperMarginsClipFitFillAndActualSize(PresentationPrintScale scale, bool topIsWhite, bool hasFullWidth)
    {
        var slide = new Slide(Guid.NewGuid(), "#0059C2", []);
        var job = DocumentOutput.PreparePresentationPrint(
            new(3, new PresentationDocument(Guid.NewGuid(), [slide], 200, 100)), Options() with { Scale = scale });
        var page = await Render(job, new(Dpi: 72));
        byte[] white = [255, 255, 255, 255], blue = [0, 89, 194, 255];
        Pixel(page, 29, 100, white);
        Pixel(page, 270, 100, white);
        Pixel(page, 150, 19, white);
        Pixel(page, 150, 200, white);
        Pixel(page, 150, 23, topIsWhite ? white : blue);
        Pixel(page, 33, 100, hasFullWidth || scale == PresentationPrintScale.Fill ? blue : white);
        Pixel(page, 150, 100, blue);
    }

    [Fact]
    public async Task MonochromeOutputTransformsVectorsImagesAndTextWithoutChangingTheSnapshot()
    {
        byte[] source = [255, 30, 90, 255, 16, 83, 151, 80, 33, 115, 229, 200, 210, 20, 130, 255];
        var image = RasterAsset.Read(PngPageWriter.EncodeRgba(2, 2, source));
        var svg = SlideVisualAsset.ReadSvg("""
            <svg xmlns="http://www.w3.org/2000/svg" width="20" height="20">
              <circle cx="10" cy="10" r="9" fill="#5325AF"/>
            </svg>
            """u8);
        var slide = new Slide(Guid.NewGuid(), "#FAFFDF",
        [
            new(Guid.NewGuid(), SlideObjectKind.Ellipse, new(5, 15, 42, 43), Fill: "#223F7F", Stroke: "#980F33", Rotation: 18),
            new(Guid.NewGuid(), SlideObjectKind.Image, new(66, 15, 36, 36), AssetId: image.Id)
            {
                PictureOpacity = .8, PictureMask = SlidePictureMask.Ellipse
            },
            new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(118, 15, 40, 40))
                { Visual = new(SlideVisualKind.Svg, svg.Id) },
            Caption("Readable text", new(44, 61, 140, 29))
        ]);
        var deck = new PresentationDocument(Guid.NewGuid(), [slide], 200, 100)
            { Assets = new[] { image }.ToImmutableDictionary(asset => asset.Id), VisualAssets = new[] { svg }.ToImmutableDictionary(asset => asset.Id) };
        var snapshot = new DocumentSnapshot(4, deck);
        var color = DocumentOutput.PreparePresentationPrint(snapshot);
        var gray = DocumentOutput.PreparePresentationPrint(snapshot, new() { Color = PresentationPrintColor.Grayscale });
        var binary = DocumentOutput.PreparePresentationPrint(snapshot, new() { Color = PresentationPrintColor.BlackAndWhite });
        var grayPng = await Render(gray, new(Dpi: 144));
        var monoPng = await Render(binary, new(Dpi: 144));
        var clearPng = await Render(binary, new(Dpi: 72, Background: PngBackground.Transparent));
        for (int offset = 0; offset < grayPng.Pixels.Length; offset += 4)
        {
            Assert.Equal(grayPng.Pixels[offset], grayPng.Pixels[offset + 1]);
            Assert.Equal(grayPng.Pixels[offset], grayPng.Pixels[offset + 2]);
            byte ink = monoPng.Pixels[offset];
            Assert.True(ink is 0 or 255);
            Assert.Equal(ink, monoPng.Pixels[offset + 1]);
            Assert.Equal(ink, monoPng.Pixels[offset + 2]);
        }
        Pixel(clearPng, 0, 0, [0, 0, 0, 0]);
        Pixel(monoPng, 45, 65, [0, 0, 0, 255]);
        Pixel(monoPng, 276, 70, [0, 0, 0, 255]);
        Pixel(await Render(color, new(Dpi: 72)), 138, 35, [83, 37, 175, 255]);
        foreach (var job in new[] { gray, binary })
        {
            var pdf = await job.RenderPdfAsync("Monochrome");
            Assert.Contains("Readable text", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1));
        }
        Assert.Equal("#FAFFDF", deck.Slides[0].Background);
        Assert.Equal(source, RasterAssetDecoder.Decode(image).Pixels);
    }

    [Fact]
    public async Task InvalidAndCanceledPrintsKeepTheDestinationIntact()
    {
        var deck = Deck();
        var snapshot = new DocumentSnapshot(4, deck);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DocumentOutput.PreparePresentationPrint(snapshot, Options() with { Paper = new(double.NaN, 300) }));
        Assert.Throws<ArgumentException>(() =>
            DocumentOutput.PreparePresentationPrint(snapshot, Options() with { Margins = new(150, 0, 150, 0) }));
        Assert.Throws<ArgumentException>(() =>
            DocumentOutput.PreparePresentationPrint(snapshot, Options() with { SlideCrop = new(0, 5, 100, 120) }));
        Assert.Throws<InvalidOperationException>(() =>
            DocumentOutput.PreparePresentationPrint(snapshot, Options() with { FirstSlide = 2, LastSlide = 2 }));
        var job = DocumentOutput.PreparePresentationPrint(snapshot, Options());
        var path = Path.Combine(Path.GetTempPath(), $"works-print-{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllTextAsync(path, "previous version");
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => job.ExportPagePngAsync(path, new(4), overwrite: true));
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => job.ExportPagePngAsync(path, new(), overwrite: true, cancellation.Token));
            Assert.Equal("previous version", await File.ReadAllTextAsync(path));
        }
        finally { File.Delete(path); }
    }

    private static PresentationPrintOptions Options() => new()
    {
        Paper = new(300, 240), Margins = new(30, 20, 30, 40), SlideCrop = new(40, 20, 120, 60)
    };

    private static PresentationDocument Deck() => new(Guid.NewGuid(),
        [
            new(Guid.NewGuid(), "#FFFFFF", [Caption("First slide", new(60, 50, 96, 28))]),
            new(Guid.NewGuid(), "#FFFFFF", [Caption("Hidden", new(60, 50, 96, 28))], Hidden: true),
            new(Guid.NewGuid(), "#F0F2F4",
            [
                new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(30, 24, 46, 22), Fill: "#DF491D"),
                Caption("Portrait", new(65, 50, 73, 28)),
                Caption("Clipped", new(1, 51, 37, 28))
            ]),
            new(Guid.NewGuid(), "#FFFFFF", [Caption("Last slide", new(60, 50, 96, 28))])
        ], 200, 100);

    private static SlideObject Caption(string text, LogicalBounds bounds) =>
        new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, bounds, text, 11, "#1F335A")
        { TextBox = new(LatinFont: OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans", Wrap: false, Fit: SlideTextFit.None) };

    private static async Task<DecodedRaster> Render(PresentationPrintJob job, PngPageOptions options)
    {
        using var output = new MemoryStream();
        var receipt = await job.RenderPagePngAsync(output, options);
        var pixels = RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray()));
        Assert.Equal((receipt.PixelWidth, receipt.PixelHeight), (pixels.Width, pixels.Height));
        return pixels;
    }

    private static void Pixel(DecodedRaster page, int x, int y, byte[] color) =>
        Assert.Equal(color, page.Pixels.AsSpan((y * page.Width + x) * 4, 4).ToArray());
}
