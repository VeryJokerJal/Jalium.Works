using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordPhoneticOutputTests
{
    [Theory]
    [InlineData(TextPhoneticAlignment.Left)]
    [InlineData(TextPhoneticAlignment.Center)]
    [InlineData(TextPhoneticAlignment.Right)]
    [InlineData(TextPhoneticAlignment.DistributeLetter)]
    [InlineData(TextPhoneticAlignment.DistributeSpace)]
    public async Task ReadingUsesAnIndependentBandAndOnlyBaseTextIsSearchable(TextPhoneticAlignment alignment)
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("MM", new TextFormat(PointSize: 32))])
            { PhoneticGuides = [new(0, 2, "HH", PointSize: 11, Alignment: alignment)] };
        var paper = new PageSetup(220, 180, 20, 20, 20, 20);
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], paper));
        var preview = await WordSdk.OpenPagePreviewAsync(word);
        var frame = await preview.RenderPageAsync(1, 2);
        Check(frame.RgbaPixels.Span, frame.PixelWidth, alignment);
        using var png = new MemoryStream();
        await word.RenderPagePngAsync(png, new(Dpi: 180));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Check(raster.Pixels.AsSpan(), raster.Width, alignment);
        using var printPng = new MemoryStream();
        var print = preview.CreatePrintJob(new() { Paper = new(paper.Width, paper.Height), Margin = 0 });
        await print.RenderPagePngAsync(printPng, new(Dpi: 180));
        var drawn = RasterAssetDecoder.Decode(RasterAsset.Read(printPng.ToArray()));
        Check(drawn.Pixels.AsSpan(), drawn.Width, alignment);

        var artifact = await preview.RenderPdfAsync("Reading");
        using var pdf = PdfFile.Open(artifact.Bytes);
        var page = pdf.GetPage(1);
        Assert.True(page.Paths.Count >= 2);
        Assert.Equal("MM", string.Concat(page.Letters.Select(letter => letter.Value)));
        var layout = await WordSdk.GetPageTextLayoutAsync(word, 1);
        Assert.Equal("MM", layout.GetSelectionText(new(paragraph.Id, 0), new(paragraph.Id, 2)));
    }

    [Fact]
    public async Task HiddenBaseNeverPrintsItsPronunciation()
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [
            new("M", new TextFormat(PointSize: 28)), new("I", new TextFormat(PointSize: 28) { Hidden = true })])
            { PhoneticGuides = [new(0, 2, "secret", PointSize: 12)] };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var preview = await WordSdk.OpenPagePreviewAsync(word);
        var frame = await preview.RenderPageAsync(1, 1);
        Assert.Single(Ink(frame.RgbaPixels.Span, frame.PixelWidth));
        var artifact = await preview.RenderPdfAsync("Hidden");
        using var pdf = PdfFile.Open(artifact.Bytes);
        var page = pdf.GetPage(1);
        Assert.Equal("M", string.Concat(page.Letters.Select(letter => letter.Value)));
        // A clean page has a paper background path. An invisible reading must add no glyph outlines.
        await using var reference = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph with { PhoneticGuides = [] }], new()));
        var clean = await WordSdk.OpenPagePreviewAsync(reference);
        var plain = await clean.RenderPageAsync(1, 1);
        Assert.True(frame.RgbaPixels.Span.SequenceEqual(plain.RgbaPixels.Span));
        var basePdf = await clean.RenderPdfAsync("Hidden");
        using var baseline = PdfFile.Open(basePdf.Bytes);
        Assert.Equal(baseline.GetPage(1).Paths.Count, page.Paths.Count);
    }

    [Fact]
    public async Task NarrowMeasureWrapsBeforeTheGuideAndPreservesSourceCoordinates()
    {
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("预算复核", new TextFormat(PointSize: 22))])
            { PhoneticGuides = [new(2, 2, "fù hé", PointSize: 9)] };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new(113, 230, 20, 20, 20, 20)));
        var layout = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var first = Assert.Single(layout.GetSelectionBounds(new(paragraph.Id, 0), new(paragraph.Id, 2)));
        var second = Assert.Single(layout.GetSelectionBounds(new(paragraph.Id, 2), new(paragraph.Id, 4)));
        Assert.True(second.Y > first.Y);
        Assert.Equal("复核", layout.GetSelectionText(new(paragraph.Id, 2), new(paragraph.Id, 4)));
        Assert.Equal(paragraph.Id, layout.HitTest(new(second.X + 1, second.Y + 1), snapToText: true)?.Position.ParagraphId);
    }

    private static void Check(ReadOnlySpan<byte> rgba, int width, TextPhoneticAlignment alignment)
    {
        var bands = Ink(rgba, width);
        Assert.Equal(2, bands.Count);
        var reading = bands[0];
        var body = bands[1];
        Assert.True(reading.Bottom - reading.Top < (body.Bottom - body.Top) / 2);
        int left = reading.Left - body.Left, right = body.Right - reading.Right;
        if (alignment == TextPhoneticAlignment.Left) Assert.True(left < right - 5);
        else if (alignment == TextPhoneticAlignment.Right) Assert.True(right < left - 5);
        else Assert.InRange(Math.Abs(left - right), 0, 6);
    }

    private static List<(int Top, int Bottom, int Left, int Right)> Ink(ReadOnlySpan<byte> rgba, int width)
    {
        var bands = new List<(int Top, int Bottom, int Left, int Right)>();
        for (int y = 0; y < rgba.Length / (4 * width); y++)
        {
            int left = width, right = -1;
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                if (rgba[i + 3] <= 120 || rgba[i] >= 160) continue;
                left = Math.Min(left, x);
                right = x;
            }
            if (right < left) continue;
            if (bands.Count == 0 || y > bands[^1].Bottom + 1) bands.Add((y, y, left, right));
            else
            {
                var previous = bands[^1];
                bands[^1] = (previous.Top, y, Math.Min(left, previous.Left), Math.Max(right, previous.Right));
            }
        }
        return bands;
    }
}
