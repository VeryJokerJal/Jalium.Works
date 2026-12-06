using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordPagePreviewTests
{
    [Fact]
    public async Task ShowsTheSamePhysicalPagesPixelsAndSourceAsFixedExports()
    {
        var first = TextParagraph.Create("Alpha tail");
        var second = TextParagraph.Create("Beta ending");
        var document = new TextDocument(Guid.NewGuid(), [first, second], new(300, 240, 24, 40, 24, 24))
        {
            PageBackgroundColor = "#F5EBDB",
            PageDecorations = new(new("#277756", 2, 12)),
            HeaderFooter = new(Header: new("Packet {PAGE} of {NUMPAGES}"), HeaderDistance: 12),
            SectionBreaks = [new(first.Id, Page: new(360, 216, 24, 40, 24, 24))]
        };
        await using var word = WordSdk.FromDocument(document);
        var preview = await WordSdk.OpenPagePreviewAsync(word);
        var pageOne = await preview.RenderPageAsync(1);
        var pageTwo = await preview.RenderPageAsync(2, zoom: 2.5);

        Assert.Equal(document.Id, preview.DocumentId);
        Assert.Equal(word.GetSnapshot().Revision, preview.Revision);
        Assert.Equal(2, preview.PageCount);
        Assert.Equal(new LayoutRect(0, 0, 300, 240), pageOne.TextLayout.Bounds);
        Assert.Equal(new LayoutRect(0, 0, 360, 216), pageTwo.TextLayout.Bounds);
        Assert.Equal(2, pageTwo.TextLayout.PageNumber);
        Assert.Equal(1800, pageTwo.PixelWidth);
        Assert.Equal(1080, pageTwo.PixelHeight);
        byte[] originalPaper = [245, 235, 219, 255];
        Assert.Equal(originalPaper, pageTwo.RgbaPixels.Slice(0, 4).ToArray());

        var dark = ReadingPagePalette.Recolor(pageTwo.RgbaPixels.Span, pageTwo.PixelWidth, pageTwo.PixelHeight,
            pageTwo.PixelWidth * 4, redFirst: true, DocumentReadingTheme.Dark, default);
        var highContrast = ReadingPagePalette.Recolor(pageTwo.RgbaPixels.Span, pageTwo.PixelWidth, pageTwo.PixelHeight,
            pageTwo.PixelWidth * 4, redFirst: true, DocumentReadingTheme.HighContrast, default);
        Assert.All(dark[..3], channel => Assert.InRange(channel, 20, 80));
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, highContrast[..4]);
        Assert.Equal(originalPaper, pageTwo.RgbaPixels.Slice(0, 4).ToArray());

        var printFrame = await preview.CreatePrintJob().RenderPrintPageAsync(2, 1600, 1200, default);
        Assert.Equal(originalPaper, printFrame.Pixels[..4]);

        var start = new TextRangePoint(first.Id, 6);
        var end = new TextRangePoint(second.Id, 4);
        Assert.Equal("tail" + Environment.NewLine + "Beta", pageTwo.TextLayout.GetSelectionText(start, end));
        Assert.Single(pageOne.TextLayout.GetSelectionBounds(start, end));
        var wordBounds = Assert.Single(pageTwo.TextLayout.GetSelectionBounds(start, end));
        var caret = pageTwo.TextLayout.HitTest(new(wordBounds.X + .2, wordBounds.Y + wordBounds.Height / 2));
        Assert.Equal(new TextRangePoint(second.Id, 0), caret?.Position);
        Assert.True(HasInk(pageTwo, wordBounds));

        using var encoded = new MemoryStream();
        await word.RenderPagePngAsync(encoded, new PngPageOptions(PageNumber: 2, Dpi: 360));
        var png = RasterAssetDecoder.Decode(RasterAsset.Read(encoded.ToArray()));
        Assert.Equal(pageTwo.PixelWidth, png.Width);
        Assert.Equal(pageTwo.PixelHeight, png.Height);
        Assert.True(pageTwo.RgbaPixels.Span.SequenceEqual(png.Pixels));

        var exported = await DocumentOutput.RenderPdfAsync(word.GetSnapshot(), "Page preview");
        using var pdf = PdfFile.Open(exported.Bytes);
        Assert.Equal(preview.PageCount, pdf.NumberOfPages);
        var page = pdf.GetPage(2);
        Assert.Equal(pageTwo.TextLayout.Bounds.Width, page.Width, 2);
        Assert.Equal(pageTwo.TextLayout.Bounds.Height, page.Height, 2);
        Assert.Contains("Packet 2 of 2", string.Join(' ', page.GetWords().Select(item => item.Text)));
        var beta = Assert.Single(page.GetWords(), item => item.Text == "Beta").BoundingBox;
        Assert.Equal(wordBounds.X, beta.Left, 1);
    }

    [Fact]
    public async Task ZoomKeepsTheSceneAndOldPagesCanBeRecordedAgain()
    {
        var paragraphs = Enumerable.Range(1, 4).Select(number => TextParagraph.Create($"Page {number}") with
        {
            Pagination = new(PageBreakBefore: number > 1)
        }).ToArray();
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [.. paragraphs], new(288, 216, 24, 24, 24, 24)));
        var preview = await WordSdk.OpenPagePreviewAsync(word);
        var first = await preview.RenderPageAsync(1);
        var zoomed = await preview.RenderPageAsync(1, zoom: 1.5);

        Assert.Same(first.TextLayout, zoomed.TextLayout);
        Assert.Equal(first.DisplayWidth * 1.5, zoomed.DisplayWidth, 8);
        Assert.Equal(first.DisplayHeight * 1.5, zoomed.DisplayHeight, 8);
        Assert.True(zoomed.PixelWidth > first.PixelWidth);

        await preview.RenderPageAsync(2);
        await preview.RenderPageAsync(3);
        await preview.RenderPageAsync(4);
        var revisited = await preview.RenderPageAsync(1);
        Assert.NotSame(first.TextLayout, revisited.TextLayout);
        Assert.True(first.RgbaPixels.Span.SequenceEqual(revisited.RgbaPixels.Span));
    }

    [Fact]
    public async Task FitsEachPaperToTheSameViewportWidthWithoutChangingItsTextGeometry()
    {
        var portrait = TextParagraph.Create("Portrait page");
        var landscape = TextParagraph.Create("Landscape page");
        var document = new TextDocument(Guid.NewGuid(), [portrait, landscape], new(595, 842, 54, 54, 54, 54))
        {
            SectionBreaks = [new(portrait.Id, Page: new(842, 595, 54, 54, 54, 54))]
        };
        await using var word = WordSdk.FromDocument(document);
        var preview = await WordSdk.OpenPagePreviewAsync(word);
        Assert.Equal(2, preview.PageCount);

        const double viewportWidth = 417;
        for (int number = 1; number <= preview.PageCount; number++)
        {
            var standard = await preview.RenderPageAsync(number);
            double zoom = preview.GetFitWidthZoom(number, viewportWidth);
            var fitted = await preview.RenderPageAsync(number, zoom);

            Assert.Equal(viewportWidth, fitted.DisplayWidth, 7);
            Assert.Equal(viewportWidth * standard.TextLayout.Bounds.Height / standard.TextLayout.Bounds.Width, fitted.DisplayHeight, 7);
            Assert.Same(standard.TextLayout, fitted.TextLayout);
            Assert.Equal(preview.GetPageBounds(number), fitted.TextLayout.Bounds);
        }
        Assert.NotEqual(preview.GetFitWidthZoom(1, viewportWidth), preview.GetFitWidthZoom(2, viewportWidth));
        Assert.Equal(.05, preview.GetFitWidthZoom(1, .5));
        Assert.Equal(8, preview.GetFitWidthZoom(1, 100_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => preview.GetFitWidthZoom(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => preview.GetFitWidthZoom(1, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => preview.GetFitWidthZoom(1, double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => preview.GetFitWidthZoom(3, viewportWidth));
    }

    [Fact]
    public async Task KeepsTheRequestedRevisionAndObservesCancellation()
    {
        var paragraph = TextParagraph.Create("Original");
        await using var word = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new(288, 216, 24, 24, 24, 24)));
        var previous = await WordSdk.OpenPagePreviewAsync(word);
        word.ApplyCommands(new ApplyRequest(word.DocumentId, previous.Revision, Guid.NewGuid(), "tests",
            [new ReplaceParagraphs([paragraph with { Runs = [new TextRun("Modified")] }])]));
        var current = await WordSdk.OpenPagePreviewAsync(word);
        var reopened = await WordSdk.OpenPagePreviewAsync(word, previous.Revision);

        Assert.True(current.Revision > previous.Revision);
        Assert.Equal(previous.Revision, reopened.Revision);
        var start = new TextRangePoint(paragraph.Id, 0);
        var end = new TextRangePoint(paragraph.Id, 8);
        Assert.Equal("Original", (await previous.RenderPageAsync(1)).TextLayout.GetSelectionText(start, end));
        Assert.Equal("Modified", (await current.RenderPageAsync(1)).TextLayout.GetSelectionText(start, end));

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WordSdk.OpenPagePreviewAsync(word, cancellationToken: cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => current.RenderPageAsync(1, cancellationToken: cancel.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => current.RenderPageAsync(2));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => current.RenderPageAsync(1, double.NaN));
        Assert.Equal(current.Revision, (await current.RenderPageAsync(1)).TextLayout.Revision);
    }

    private static bool HasInk(WordPagePreviewFrame frame, LayoutRect box)
    {
        var bounds = frame.TextLayout.Bounds;
        double scaleX = frame.PixelWidth / bounds.Width, scaleY = frame.PixelHeight / bounds.Height;
        for (int y = (int)(box.Y * scaleY); y < (int)(box.Bottom * scaleY); y++)
            for (int x = (int)(box.X * scaleX); x < (int)(box.Right * scaleX); x++)
                if (frame.RgbaPixels.Span[(y * frame.PixelWidth + x) * 4] < 100) return true;
        return false;
    }
}
