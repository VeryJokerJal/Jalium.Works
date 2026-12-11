using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordFixedPrintTests
{
    [Fact]
    public async Task FrozenPreviewKeepsPhysicalPaperAndPageLabelsAcrossEdits()
    {
        var first = TextParagraph.Create("Original portrait");
        var second = TextParagraph.Create("Original landscape");
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, second],
            new(300, 240, 24, 42, 24, 24))
        {
            HeaderFooter = new(Header: new("Packet {PAGE} of {NUMPAGES}"), HeaderDistance: 12),
            SectionBreaks = [new(first.Id, Page: new(396, 216, 30, 42, 24, 24), PageNumberStart: 20)],
            PageBackgroundColor = "#EFF2DA"
        });
        var prepared = await WordSdk.OpenPagePreviewAsync(word);
        Assert.Equal(2, prepared.PageCount);
        Assert.Equal(new LayoutRect(0, 0, 300, 240), prepared.GetPageBounds(1));
        Assert.Equal(new LayoutRect(0, 0, 396, 216), prepared.GetPageBounds(2));
        var oldPage = await prepared.RenderPageAsync(2);

        word.ApplyCommands(new ApplyRequest(word.DocumentId, prepared.Revision, Guid.NewGuid(), "tests",
            [new ReplaceParagraphs([first, second with { Runs = [new TextRun("Edited landscape")] }])]));
        WordSdk.SetPageSetup(word, new(288, 360, 32, 40, 32, 40), first.Id);
        var changed = await WordSdk.OpenPagePreviewAsync(word);
        Assert.Equal(new LayoutRect(0, 0, 288, 360), changed.GetPageBounds(2));

        var pdf = await prepared.RenderPdfAsync("Prepared Word job");
        Assert.Equal(prepared.Revision, pdf.Revision);
        using var parsed = PdfFile.Open(pdf.Bytes);
        Assert.Equal(prepared.PageCount, parsed.NumberOfPages);
        var paper = parsed.GetPage(2);
        Assert.Equal(396, paper.Width, 2);
        Assert.Equal(216, paper.Height, 2);
        Assert.Contains("Packet 20 of 2", string.Join(' ', paper.GetWords().Select(word => word.Text)));
        var body = Assert.Single(paper.GetWords(), word => word.Text == "Original").BoundingBox;
        var selection = Assert.Single(oldPage.TextLayout.GetSelectionBounds(new(second.Id, 0), new(second.Id, 8)));
        Assert.Equal(selection.X, body.Left, 1);

        var driver = await prepared.RenderPrintPageAsync(2, oldPage.PixelWidth, oldPage.PixelHeight, default);
        Assert.Equal(oldPage.PixelWidth, driver.Width);
        Assert.Equal(oldPage.PixelHeight, driver.Height);
        Assert.True(driver.Pixels.AsSpan().SequenceEqual(oldPage.RgbaPixels.Span));
        Assert.Equal(new byte[] { 239, 242, 218, 255 }, driver.Pixels[..4]);
    }

    [Fact]
    public async Task SavedPngAndPrinterRasterUsePreviewDrawingAndBoundedPixels()
    {
        var source = TextParagraph.Create("Retain the same page and ink.");
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [source], new(480, 300, 36, 36, 36, 36))
        {
            PageBackgroundColor = "#DFF1EB"
        });
        var prepared = await WordSdk.OpenPagePreviewAsync(word);
        var preview = await prepared.RenderPageAsync(1);
        var options = new PngPageOptions(1, 144, new(24, 20, 260, 140));
        var plan = await prepared.PreflightPagePngAsync(options);
        Assert.Equal(word.DocumentId, plan.DocumentId);
        Assert.Equal("works-png-word-preview-1", plan.RendererVersion);
        Assert.Equal((480d, 300d), (plan.PageWidth, plan.PageHeight));
        using var cropped = new MemoryStream();
        var receipt = await prepared.RenderPagePngAsync(cropped, options);
        Assert.Equal(plan.Image, receipt);
        var png = RasterAssetDecoder.Decode(RasterAsset.Read(cropped.ToArray()));
        Assert.Equal(520, png.Width);
        Assert.Equal(280, png.Height);
        Assert.Equal(prepared.Revision, receipt.Revision);
        Assert.Equal(960, preview.PixelWidth);
        for (int row = 0; row < png.Height; row++)
        {
            var expected = preview.RgbaPixels.Span.Slice(((row + 40) * preview.PixelWidth + 48) * 4, png.Width * 4);
            Assert.True(expected.SequenceEqual(png.Pixels.AsSpan(row * png.Width * 4, png.Width * 4)));
        }

        var printer = await prepared.RenderPrintPageAsync(1, 1031, 500, default);
        Assert.Equal(800, printer.Width);
        Assert.Equal(500, printer.Height);
        Assert.Equal(new byte[] { 223, 241, 235, 255 }, printer.Pixels[..4]);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepared.RenderPdfAsync("Cancelled", cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            prepared.RenderPrintPageAsync(1, 1031, 500, cancellation.Token));
    }
}
