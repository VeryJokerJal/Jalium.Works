using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using UglyToad.PdfPig.Actions;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordPrintJobTests
{
    [Theory]
    [InlineData(1, "_,1|_,_")]
    [InlineData(5, "_,1|2,_|_,3|4,5")]
    [InlineData(8, "8,1|2,7|6,3|4,5")]
    public async Task BookletPairsOppositePagesAndPadsBlankSides(int count, string expected)
    {
        await using var document = WordSdk.FromDocument(CreateDocument(count));
        var job = await WordSdk.OpenPrintJobAsync(document, new() { Layout = WordPrintLayout.Booklet });
        Assert.Equal(expected, string.Join('|', job.Sides.Select(side =>
            string.Join(',', side.Slots.Select(slot => slot.SourcePage?.ToString() ?? "_")))));
        for (int index = 0; index < job.SideCount; index++)
        {
            var side = job.Sides[index];
            Assert.Equal(new WordPrintPaper(420, 300), side.Paper);
            Assert.Equal(index / 2 + 1, side.SheetNumber);
            Assert.Equal(index % 2 != 0, side.IsBack);
            Assert.True(side.Slots[0].Cell.X < side.Slots[1].Cell.X);
        }
        var artifact = await job.RenderPdfAsync("Folded report");
        using var pdf = PdfFile.Open(artifact.Bytes);
        Assert.Equal(job.SideCount, pdf.NumberOfPages);
        foreach (var side in job.Sides)
        {
            var paper = pdf.GetPage(side.Number);
            Assert.Equal(side.Paper.Width, paper.Width);
            Assert.Equal(side.Paper.Height, paper.Height);
            foreach (var slot in side.Slots)
            {
                if (slot.SourcePage is not { } source) continue;
                var word = Assert.Single(paper.GetWords(), item => item.Text == $"Sheet{source}");
                var box = slot.PlacedPage!.Value;
                Assert.InRange(word.BoundingBox.Left, box.X, box.X + box.Width);
            }
            Assert.Equal(side.Slots.Count(slot => slot.SourcePage.HasValue),
                paper.GetWords().Count(word => word.Text.StartsWith("Sheet", StringComparison.Ordinal)));
        }
        if (count == 1)
        {
            var blank = await job.RenderPrintPageAsync(2, 420, 300, default);
            Assert.Equal(-1, blank.Pixels.AsSpan().IndexOfAnyExcept((byte)255));
        }
    }

    [Fact]
    public async Task RangedBookletRetainsOriginalFieldsAndRemapsSearchableLinks()
    {
        var model = CreateDocument(5);
        var paragraphs = model.Paragraphs;
        var first = TextParagraph.Create("KeepLink DropLink") with
        {
            Links =
            [
                new(Guid.NewGuid(), 0, 8, TextLinkKind.Bookmark, "Fifth"),
                new(Guid.NewGuid(), 9, 8, TextLinkKind.Bookmark, "Third")
            ]
        };
        model = model with
        {
            Paragraphs = paragraphs.SetItem(0, first)
                .SetItem(2, paragraphs[2] with { Bookmarks = [new(Guid.NewGuid(), "Third", 0)] })
                .SetItem(4, paragraphs[4] with { Bookmarks = [new(Guid.NewGuid(), "Fifth", 0)] }),
            HeaderFooter = new(Header: new("Leaf {PAGE} of {NUMPAGES}"), HeaderDistance: 10),
            SectionBreaks = [new(paragraphs[1].Id, Page: new(420, 300, 30, 42, 24, 24), PageNumberStart: 20)]
        };
        await using var document = WordSdk.FromDocument(model);
        var preview = await WordSdk.OpenPagePreviewAsync(document);
        Assert.Equal(5, preview.PageCount);
        var job = preview.CreatePrintJob(new()
        {
            Layout = WordPrintLayout.Booklet, Paper = new(420, 595), Margin = 18, Gap = 20,
            Ranges = [new(4, 5), new(1, 2), new(2, 2)]
        });
        Assert.Equal(new[] { 1, 2, 4, 5 }, job.SourcePages);
        Assert.Equal(new int?[] { 5, 1 }, job.Sides[0].Slots.Select(slot => slot.SourcePage));
        Assert.Equal(new int?[] { 2, 4 }, job.Sides[1].Slots.Select(slot => slot.SourcePage));

        var original = await preview.RenderPdfAsync("Original");
        document.ApplyCommands(new(document.DocumentId, preview.Revision, Guid.NewGuid(), "test",
            [new ReplaceParagraphs([TextParagraph.Create("Later revision")])]));
        var artifact = await job.RenderPdfAsync("Pinned booklet");
        using var source = PdfFile.Open(original.Bytes);
        using var folded = PdfFile.Open(artifact.Bytes);
        Assert.NotEqual(document.GetSnapshot().Revision, artifact.Revision);
        Assert.Equal(preview.Revision, artifact.Revision);
        Assert.Equal(2, folded.NumberOfPages);
        Assert.Equal(595, folded.GetPage(1).Width);
        Assert.Equal(420, folded.GetPage(1).Height);
        Assert.DoesNotContain("Later", folded.GetPage(1).Text);
        Assert.DoesNotContain(folded.GetPages().SelectMany(page => page.GetWords()), word => word.Text == "Sheet3");
        Assert.Contains("Leaf 22 of 5", string.Join(' ', folded.GetPage(1).GetWords().Select(word => word.Text)));

        var before = Assert.Single(source.GetPage(5).GetWords(), word => word.Text == "Sheet5").BoundingBox;
        var after = Assert.Single(folded.GetPage(1).GetWords(), word => word.Text == "Sheet5").BoundingBox;
        var slot = job.Sides[0].Slots[0].PlacedPage!.Value;
        double scale = slot.Width / preview.GetPageBounds(5).Width;
        Assert.InRange(Math.Abs(after.Left - (slot.X + before.Left * scale)), 0, .1);
        Assert.InRange(Math.Abs(after.Top - (420 - slot.Y - (source.GetPage(5).Height - before.Top) * scale)), 0, .1);

        Assert.True(NativePdfStructure.TryReadNavigation(artifact.Bytes, out var navigation, default));
        var destination = Assert.Single(navigation.NamedDestinations, dest => dest.Name == "Fifth").Destination;
        Assert.Equal(1, destination.PageNumber);
        Assert.DoesNotContain(navigation.NamedDestinations, dest => dest.Name == "Third");
        var link = Assert.Single(folded.GetPage(1).GetAnnotations());
        Assert.Equal(1, Assert.IsType<GoToAction>(link.Action).Destination.PageNumber);
        var linked = Assert.Single(folded.GetPage(1).GetWords(), word => word.Text == "KeepLink").BoundingBox;
        Assert.InRange((linked.Left + linked.Right) / 2, link.Rectangle.Left, link.Rectangle.Right);
        Assert.InRange((linked.Bottom + linked.Top) / 2, link.Rectangle.Bottom, link.Rectangle.Top);
        Assert.InRange(Math.Abs(folded.GetPage(1).Width * destination.Left!.Value - after.Left), 0, .2);
    }

    [Fact]
    public async Task FourUpPngAndPrinterUseSamePlacementAndPaperColor()
    {
        await using var document = WordSdk.FromDocument(CreateDocument(3) with { PageBackgroundColor = "#E2F1DB" });
        var job = await WordSdk.OpenPrintJobAsync(document, new()
        {
            Layout = WordPrintLayout.FourPagesPerSide, Paper = new(600, 840), Margin = 20, Gap = 10
        });
        var side = Assert.Single(job.Sides);
        Assert.Equal(new int?[] { 1, 2, 3, null }, side.Slots.Select(slot => slot.SourcePage));
        Assert.Equal(new LayoutRect(20, 20, 275, 395), side.Slots[0].Cell);
        Assert.Equal(new LayoutRect(305, 425, 275, 395), side.Slots[3].Cell);
        var options = new PngPageOptions(Dpi: 72, CalculationTime: DateTimeOffset.UnixEpoch) { CultureName = "fr-FR" };
        var plan = await job.PreflightPagePngAsync(options);
        Assert.Equal("works-png-word-print-1", plan.RendererVersion);
        Assert.Equal((600d, 840d), (plan.PageWidth, plan.PageHeight));
        Assert.Equal(System.Globalization.CultureInfo.CurrentCulture.Name, plan.Options.CultureName);
        Assert.Null(plan.Options.CalculationTime);
        using var png = new MemoryStream();
        var receipt = await job.RenderPagePngAsync(png, options);
        Assert.Equal(plan.Image, receipt);
        var bitmap = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        var print = await job.RenderPrintPageAsync(1, 600, 840, default);
        Assert.Equal(600, receipt.PixelWidth);
        Assert.Equal(840, receipt.PixelHeight);
        Assert.True(bitmap.Pixels.AsSpan().SequenceEqual(print.Pixels));
        Assert.Equal(new byte[] { 226, 241, 219, 255 }, Pixel(bitmap, 35, 36));
        Assert.Equal(new byte[] { 226, 241, 219, 255 }, Pixel(bitmap, 320, 36));
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(bitmap, 300, 36));
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(bitmap, 320, 440));

        using var transparent = new MemoryStream();
        await job.RenderPagePngAsync(transparent, new(Dpi: 72, Background: PngBackground.Transparent));
        var noPaper = RasterAssetDecoder.Decode(RasterAsset.Read(transparent.ToArray()));
        Assert.Equal(0, Pixel(noPaper, 35, 36)[3]);

        var preview = await WordSdk.OpenPagePreviewAsync(document);
        Assert.Throws<ArgumentOutOfRangeException>(() => preview.CreatePrintJob(new() { Ranges = [new(1, 4)] }));
        Assert.Throws<ArgumentException>(() => preview.CreatePrintJob(new() { Layout = WordPrintLayout.Booklet, Margin = 500 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => job.RenderPagePngAsync(Stream.Null, new(PageNumber: 2)));

        static byte[] Pixel(DecodedRaster image, int x, int y) => image.Pixels[((y * image.Width + x) * 4)..][..4];
    }

    private static TextDocument CreateDocument(int pages) => new(Guid.NewGuid(),
        [.. Enumerable.Range(1, pages).Select(index => TextParagraph.Create($"Sheet{index}") with
        {
            Pagination = index > 1 ? new(PageBreakBefore: true) : null
        })],
        new(300, 420, 24, 42, 24, 24));
}
