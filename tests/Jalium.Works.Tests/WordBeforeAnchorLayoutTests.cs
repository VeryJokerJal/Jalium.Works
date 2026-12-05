using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using PdfDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordBeforeAnchorLayoutTests
{
    private static readonly PageSetup Page = new(320, 242, 24, 24, 24, 24);

    [Fact]
    public async Task MarginPositionedTableWrapsEarlierTextAndLeavesItWholeWhenTheAnchorMoves()
    {
        var before = Paragraph(Repeat("Earlier report text continues with more context.", 7));
        var anchor = Paragraph("Anchor paragraph");
        var table = Table(before.Id, 91, 4);
        var doc = new TextDocument(Guid.NewGuid(), [before, anchor], Page) { Tables = [table] };
        await using var session = WordSdk.FromDocument(doc);

        var page = await WordSdk.GetPageTextLayoutAsync(session, 1);
        var earlier = Bounds(page, before);
        var tableLabel = Assert.Single(Bounds(page, table.Rows[0].Cells[0].Paragraphs[0]));
        Assert.InRange(tableLabel.Y, 24, 32);
        Assert.InRange(tableLabel.X, 205, 217);
        Assert.Contains(earlier, row => row.Y < tableLabel.Bottom && row.Bottom > tableLabel.Y && row.Right < 204);
        Assert.All(earlier.Where(row => row.Y < tableLabel.Bottom + 46), row => Assert.True(row.Right < 204));

        var result = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Before and after table");
        using (var pdf = PdfDocument.Open(result.Bytes))
        {
            var first = pdf.GetPage(1);
            var cell = Assert.Single(first.GetWords(), word => word.Text == "Row01");
            var prior = first.GetWords().Where(word => word.Text == "Earlier").ToArray();
            Assert.Contains(prior, word => word.BoundingBox.Left < cell.BoundingBox.Left &&
                Math.Abs(word.BoundingBox.Bottom - cell.BoundingBox.Bottom) < 8);
        }

        var preview = await WordSdk.OpenPagePreviewAsync(session);
        var frame = await preview.RenderPageAsync(1);
        Assert.Equal(earlier.AsEnumerable(), Bounds(frame.TextLayout, before));
        var print = preview.CreatePrintJob(new() { Paper = new(Page.Width, Page.Height), Margin = 0 });
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(session.GetSnapshot(), png, new PngPageOptions(Dpi: 72));
        CheckTableFill(png);
        using var printPng = new MemoryStream();
        await print.RenderPagePngAsync(printPng, new PngPageOptions(Dpi: 72));
        CheckTableFill(printPng);

        static void CheckTableFill(MemoryStream image)
        {
            var raster = RasterAssetDecoder.Decode(RasterAsset.Read(image.ToArray()));
            Assert.Equal(new byte[] { 235, 200, 121, 255 }, raster.Pixels.AsSpan((26 * raster.Width + 294) * 4, 4).ToArray());
        }

        var changed = doc with { Paragraphs = [before, anchor with { Pagination = new(PageBreakBefore: true) }] };
        await using var moved = WordSdk.FromDocument(changed);
        var firstPage = await WordSdk.GetPageTextLayoutAsync(moved, 1);
        Assert.Empty(Bounds(firstPage, table.Rows[0].Cells[0].Paragraphs[0]));
        Assert.Contains(Bounds(firstPage, before), row => row.Right > 245);
        var secondPage = await WordSdk.GetPageTextLayoutAsync(moved, 2);
        Assert.Equal(tableLabel.Y, Assert.Single(Bounds(secondPage, table.Rows[0].Cells[0].Paragraphs[0])).Y, 2);
    }

    [Fact]
    public async Task APageRelativeShapeWrapsAnEarlierColumnFromTheNextColumn()
    {
        var before = Paragraph(Repeat("Left column words stay beside the figure.", 4));
        var boundary = Paragraph(TextColumnLayout.Break.ToString());
        var anchor = Paragraph("Second column anchor");
        var figure = new TextFigure(anchor.Id, new(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page,
            X: 116, Y: 24, DistanceLeft: 6),
            new(Guid.NewGuid(), TextFigureKind.Rectangle, new(0, 0, 38, 67), Fill: "#A3C3F2"));
        var doc = new TextDocument(Guid.NewGuid(), [before, boundary, anchor], Page)
        {
            Columns = new(2, Gap: 22),
            Figures = [figure]
        };
        await using var word = WordSdk.FromDocument(doc);
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var preamble = Bounds(page, before);
        Assert.Contains(preamble, row => row.Y < 57 && row.Right <= 110.2);
        Assert.All(preamble.Where(row => row.Y < 78), row => Assert.True(row.Right <= 110.2));
        var anchorRows = Bounds(page, anchor);
        Assert.NotEmpty(anchorRows);
        Assert.All(anchorRows, line => Assert.True(line.X > 164));
    }

    [Fact]
    public async Task ALineAnchoredPictureWithANegativeOffsetReflowsThePrecedingParagraph()
    {
        var before = Paragraph(Repeat("Previous prose occupies the lines above.", 7));
        var asset = SolidPicture();
        var placement = new TextPictureAnchor(Vertical: TextPictureVerticalReference.Line, X: 175, Y: -52, DistanceLeft: 6);
        var picture = new TextPicture(Guid.NewGuid(), asset.Id, 94, 57) { Anchor = placement };
        var anchor = Paragraph("Anchor text");
        anchor = anchor with { Runs = [TextRun.FromPicture(picture), .. anchor.Runs] };
        var doc = new TextDocument(Guid.NewGuid(), [before, anchor], Page)
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset)
        };
        await using var word = WordSdk.FromDocument(doc);
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var anchorBox = Assert.Single(Bounds(page, anchor));
        var lines = Bounds(page, before);
        Assert.Contains(lines, row => row.Y >= anchorBox.Y - 48 && row.Bottom <= anchorBox.Y && row.Right <= 194);
        Assert.All(lines.Where(row => row.Y >= anchorBox.Y - 42 && row.Bottom <= anchorBox.Y),
            row => Assert.True(row.Right <= 194));
    }

    [Fact]
    public async Task EarlierLinesUseTheOpeningInAThroughWrapContour()
    {
        var before = Paragraph(Repeat("One two three four five six seven eight nine ten.", 4));
        var anchor = Paragraph("Contour owner");
        var contour = new TextPictureContour(
            "M 0 0 L 3000 0 L 3000 21600 L 0 21600 Z M 18300 0 L 21600 0 L 21600 21600 L 18300 21600 Z");
        var left = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Rectangle, new(0, 0, 16, 66), Fill: "#4965AF");
        var right = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Rectangle, new(100, 0, 16, 66), Fill: "#4965AF");
        var root = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Group, new(0, 0, 116, 66))
        {
            ChildSpace = new(0, 0, 116, 66),
            Children = [left, right]
        };
        var figure = new TextFigure(anchor.Id,
            new(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page, X: 114, Y: 24, Wrap: TextPictureWrap.Through)
            {
                Contour = contour
            }, root);
        var doc = new TextDocument(Guid.NewGuid(), [before, anchor], Page) { Figures = [figure] };
        await using var word = WordSdk.FromDocument(doc);
        var page = await WordSdk.GetPageTextLayoutAsync(word, 1);
        var firstRow = Bounds(page, before).Where(line => line.Y < 25).ToArray();
        Assert.Contains(firstRow, part => part.X >= 130 && part.Right <= 214.5);
        Assert.DoesNotContain(firstRow, part => part.X < 124 && part.Right > 124 || part.X < 222 && part.Right > 222);
    }

    [Fact]
    public async Task AFullWidthFloatAndItsAnchorSettleOnTheSamePageWithoutRepeatedReflow()
    {
        var before = Paragraph(Repeat("Prior material is kept in source order.", 12));
        var anchor = Paragraph("ANCHORVALUE");
        var table = Table(before.Id, 272, 7);
        var doc = new TextDocument(Guid.NewGuid(), [before, anchor], Page) { Tables = [table] };
        await using var word = WordSdk.FromDocument(doc);
        var result = await DocumentOutput.RenderPdfAsync(word.GetSnapshot(), "Conflicting page space");
        Assert.InRange(result.PageCount, 2, 3);
        int sourcePage = Assert.Single(await DocumentOutput.FindPdfAsync([.. result.Bytes], "ANCHORVALUE")).PageNumber;
        int floatPage = Assert.Single(await DocumentOutput.FindPdfAsync([.. result.Bytes], "Row01")).PageNumber;
        Assert.Equal(sourcePage, floatPage);
        Assert.Equal(2, floatPage);
        var original = await WordSdk.GetPageTextLayoutAsync(word, 1);
        Assert.Contains(Bounds(original, before), row => row.Right > 255);
        Assert.Empty(Bounds(original, table.Rows[0].Cells[0].Paragraphs[0]));
        var destination = await WordSdk.GetPageTextLayoutAsync(word, floatPage);
        var lastRow = Assert.Single(Bounds(destination, table.Rows[^1].Cells[0].Paragraphs[0]));
        Assert.True(Assert.Single(Bounds(destination, anchor)).Y >= lastRow.Bottom);
    }

    private static string Repeat(string text, int times) => string.Join(' ', Enumerable.Repeat(text, times));

    private static TextParagraph Paragraph(string text) => new(Guid.NewGuid(),
        [new(text, new(OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans", 10.5))])
    {
        Layout = new(SpaceBefore: 0, SpaceAfter: 0, LineSpacing: new(TextLineSpacingRule.Exact, 15))
    };

    private static TextTable Table(Guid after, double width, int count) =>
        new(Guid.NewGuid(), after, [width], [.. Enumerable.Range(1, count).Select(number =>
            new TextTableRow(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [Paragraph($"Row{number:00}")])
            { Fill = "#EBC879" }]))])
        {
            FloatingPosition = new(Vertical: TextTablePositionReference.Margin,
                HorizontalAlignment: TextTablePositionAlignment.End, DistanceLeft: 5)
        };

    private static ImmutableArray<LayoutRect> Bounds(WordPageTextLayout page, TextParagraph paragraph) =>
        page.GetSelectionBounds(new(paragraph.Id, 0), new(paragraph.Id, paragraph.Text.Length));

    private static RasterAsset SolidPicture() => RasterAsset.Read(Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aVfcAAAAASUVORK5CYII="));
}
