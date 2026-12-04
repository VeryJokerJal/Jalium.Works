using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Word;
using UglyToad.PdfPig.Actions;
using UglyToad.PdfPig.Core;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordRevisionPrintTests
{
    [Fact]
    public async Task InlineMarksCarryAuthorsAndRemovedTextWithoutEditingTheDocument()
    {
        var first = TextParagraph.Create("NewWord StyledWord TransferWord JumpTo") with
        {
            Runs =
            [
                new("NewWord "),
                new("StyledWord", new TextFormat(Bold: true, Color: "#243675")),
                new(" TransferWord JumpTo")
            ],
            Links = [new(Guid.NewGuid(), 32, 6, TextLinkKind.Bookmark, "Destination")]
        };
        var second = TextParagraph.Create("AnchorTarget") with
        {
            Bookmarks = [new(Guid.NewGuid(), "Destination", 0)]
        };
        var cell = TextParagraph.Create("CellNow");
        var move = Guid.NewGuid();
        var revisions = ImmutableArray.CreateBuilder<TextRevision>();
        revisions.Add(new(Guid.NewGuid(), TextRevisionKind.Deletion, first.Id, 0, 0, "Avery", null, [new("OldWord ")]));
        revisions.Add(new(Guid.NewGuid(), TextRevisionKind.Insertion, first.Id, 0, 7, "Avery", null, []));
        revisions.Add(new(Guid.NewGuid(), TextRevisionKind.Formatting, first.Id, 8, 10, "Blair", null, [new("StyledWord")]));
        revisions.Add(new(Guid.NewGuid(), TextRevisionKind.MoveTo, first.Id, 19, 12, "Blair", null, [], move));
        revisions.Add(new(Guid.NewGuid(), TextRevisionKind.MoveFrom, second.Id, 0, 0, "Blair", null, [new("TransferWord ")], move));
        revisions.Add(new(Guid.NewGuid(), TextRevisionKind.Deletion, cell.Id, 0, 0, "Casey", null, [new("CellThen ")]));
        var table = new TextTable(Guid.NewGuid(), second.Id, [320], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [cell])])]);
        var model = new TextDocument(Guid.NewGuid(), [first, second], new(540, 300, 25, 30, 25, 30))
        {
            Revisions = revisions.ToImmutable(), Tables = [table]
        };
        await using var session = WordSdk.FromDocument(model);
        var frozen = session.GetSnapshot();
        var page = await WordSdk.OpenPagePreviewAsync(session);
        var clean = await page.CreatePrintJob().RenderPdfAsync("Clean");
        var markup = await page.CreatePrintJobAsync(new() { IncludeRevisionMarks = true });
        Assert.True(markup.ShowsRevisionMarks);
        Assert.Same(frozen.Document, session.GetSnapshot().Document);
        Assert.Equal(6, WordSdk.GetRevisions(session).Length);

        WordSdk.ReviewRevisions(session, model.Revisions.Select(item => item.Id).ToImmutableArray(), accept: true);
        Assert.Empty(WordSdk.GetRevisions(session));
        var marked = await markup.RenderPdfAsync("Inline marks");
        Assert.Equal(frozen.Revision, marked.Revision);

        using var unmarkedPdf = PdfFile.Open(clean.Bytes);
        using var markedPdf = PdfFile.Open(marked.Bytes);
        var cleanPage = Assert.Single(unmarkedPdf.GetPages());
        var markedPage = Assert.Single(markedPdf.GetPages());
        Assert.DoesNotContain("OldWord", cleanPage.Text);
        Assert.DoesNotContain("CellThen", cleanPage.Text);
        Assert.DoesNotContain("Avery", cleanPage.Text);
        Assert.Contains("OldWord", markedPage.Text);
        Assert.Contains("CellThen", markedPage.Text);
        Assert.Contains("Avery", markedPage.Text);
        Assert.Contains("Blair", markedPage.Text);
        Assert.Contains("Casey", markedPage.Text);
        Assert.Contains("Format", markedPage.Text);
        Assert.Equal(2, markedPage.GetWords().Count(word => word.Text == "TransferWord"));
        Assert.Contains("Move from 1", markedPage.Text);
        Assert.Contains("Move to 1", markedPage.Text);

        Assert.True(NativePdfStructure.TryReadNavigation(marked.Bytes, out var navigation, default));
        var landing = Assert.Single(navigation.NamedDestinations, item => item.Name == "Destination").Destination;
        Assert.Equal(1, landing.PageNumber);
        var target = Assert.Single(markedPage.GetWords(), word => word.Text == "AnchorTarget").BoundingBox;
        Assert.InRange(Math.Abs(landing.Left!.Value * markedPage.Width - target.Left), 0, 1);
        var link = Assert.Single(markedPage.GetAnnotations());
        Assert.Equal(1, Assert.IsType<GoToAction>(link.Action).Destination.PageNumber);
        var text = Assert.Single(markedPage.GetWords(), word => word.Text == "JumpTo").BoundingBox;
        Assert.InRange((text.Left + text.Right) / 2, link.Rectangle.Left, link.Rectangle.Right);

        using var image = new MemoryStream();
        var receipt = await markup.RenderPagePngAsync(image, new(Dpi: 144));
        var png = RasterAssetDecoder.Decode(RasterAsset.Read(image.ToArray()));
        var printer = await markup.RenderPrintPageAsync(1, receipt.PixelWidth, receipt.PixelHeight, default);
        Assert.True(png.Pixels.AsSpan().SequenceEqual(printer.Pixels));
        var removed = Assert.Single(markedPage.GetWords(), word => word.Text == "OldWord").BoundingBox;
        Assert.True(HasRoseStrikeAcross(png, removed), "The restored deletion is visibly crossed out in the shared raster.");
    }

    [Fact]
    public async Task RangesAndBookletUseTheMarkedPaginationAndKeepACompletelyBlankBack()
    {
        var paragraph = TextParagraph.Create("Active text.");
        var deletion = new TextRevision(Guid.NewGuid(), TextRevisionKind.Deletion, paragraph.Id, 0, 0, "Reviewer", null,
            [new(string.Concat(Enumerable.Repeat("Retired content for review. ", 125)))]);
        var model = new TextDocument(Guid.NewGuid(), [paragraph], new(230, 190, 23, 38, 23, 23))
        {
            HeaderFooter = new(Header: new("Sheet {PAGE} of {NUMPAGES}"), HeaderDistance: 12),
            Revisions = [deletion]
        };
        await using var session = WordSdk.FromDocument(model);
        var page = await WordSdk.OpenPagePreviewAsync(session);
        Assert.Equal(1, page.PageCount);
        var job = await page.CreatePrintJobAsync(new()
        {
            Layout = WordPrintLayout.Booklet, IncludeRevisionMarks = true, Ranges = [new(2, 2)]
        });
        Assert.True(job.SourcePageCount > page.PageCount);
        Assert.Equal(new[] { 2 }, job.SourcePages);
        Assert.Equal(new int?[] { null, 2 }, job.Sides[0].Slots.Select(slot => slot.SourcePage));
        Assert.All(job.Sides[1].Slots, slot => Assert.Null(slot.SourcePage));
        using var result = PdfFile.Open((await job.RenderPdfAsync("Second review page")).Bytes);
        var visible = result.GetPage(1);
        Assert.Contains($"Sheet 2 of {job.SourcePageCount}", string.Join(' ', visible.GetWords().Select(word => word.Text)));
        Assert.Contains("Retired", visible.Text);
        Assert.Empty(result.GetPage(2).Letters);
    }

    [Fact]
    public async Task BidiRemovedTextKeepsLogicalOrderAndTheReviewerName()
    {
        var style = new TextFormat(OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans", 16);
        var paragraph = TextParagraph.Create("Kept report") with { Runs = [new("Kept report", style)] };
        var model = new TextDocument(Guid.NewGuid(), [paragraph], new(500, 250, 30, 30, 30, 30))
        {
            Revisions =
            [
                new(Guid.NewGuid(), TextRevisionKind.Deletion, paragraph.Id, 0, 0, "Reviewer", null,
                    [new("سلام 123 ", style)])
            ]
        };
        await using var session = WordSdk.FromDocument(model);
        var job = await WordSdk.OpenPrintJobAsync(session, new() { IncludeRevisionMarks = true });
        var pdf = await job.RenderPdfAsync("Bidi review");
        var text = await DocumentOutput.ReadPdfTextAsync(ImmutableArray.CreateRange(pdf.Bytes), 1);
        Assert.Contains("سلام 123", text);
        Assert.Contains("Reviewer", text);
        Assert.Contains("Kept report", text);
    }

    private static bool HasRoseStrikeAcross(DecodedRaster image, PdfRectangle box)
    {
        var left = (int)Math.Ceiling(box.Left * 2);
        var right = (int)Math.Floor(box.Right * 2);
        var top = Math.Max(0, (int)Math.Floor(image.Height - box.Top * 2));
        var bottom = Math.Min(image.Height, (int)Math.Ceiling(image.Height - box.Bottom * 2));
        for (int y = top; y < bottom; y++)
        {
            int ink = 0;
            for (int x = left; x < right; x++)
            {
                int at = (y * image.Width + x) * 4;
                if (image.Pixels[at] > 125 && image.Pixels[at + 1] < 100 && image.Pixels[at + 2] < 130) ink++;
            }
            if (ink >= .87 * (right - left)) return true;
        }
        return false;
    }
}
