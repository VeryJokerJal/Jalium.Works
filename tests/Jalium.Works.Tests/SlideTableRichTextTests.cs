using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlideTableRichTextTests
{
    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Odp)]
    [InlineData(WorksFormat.Works)]
    public async Task RebuildingAMergedCellRetainsRunsAndParagraphGeometry(WorksFormat format)
    {
        var table = SlideTable.Create(2, 3, 432, 204)
            .WithCell(0, 0, new("Original", Fill: "#FFFFFF", Color: "#172A24", PointSize: 16, Italic: true,
                Font: "Arial", Anchor: SlideCellAnchor.Center, Direction: SlideCellDirection.VerticalReversed,
                Margins: new(5, 4, 7, 6)))
            .Merge(new(0, 0, 0, 1));
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(20, 28, table.Width, table.Height)) { Table = table };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        var deck = new PresentationDocument(Guid.NewGuid(), [slide], 550, 340);
        var rich = new SlideRichText([
            new([new("Risk "), new("critical", new(PointSize: 20, Color: "#B32038", Bold: true, Underline: true,
                    LatinFont: "Arial", EastAsianFont: "SimSun")), new(" \nnext")],
                ParagraphAlignment.Center, LeftIndent: 6),
            new([new("Accepted", new(Color: "#174D90", Italic: true))],
                ParagraphAlignment.Right, SpaceBefore: 3, LineSpacingRatio: 1.2)
        ]);
        await using var session = PowerPointSdk.FromDocument(deck);
        Assert.Equal(1, PowerPointSdk.SetTableCellRichText(session, slide.Id, shape.Id, 0, 1, rich).Revision);
        Assert.True(session.Undo());
        Assert.Equal("Original", PowerPointSdk.GetTableCellRichText(session, slide.Id, shape.Id, 0, 0).PlainText);
        Assert.True(session.Redo());
        await using var reopened = await RoundTrip(session, format);
        Assert.Empty(reopened.Compatibility);
        var opened = PowerPointSdk.GetDocument(reopened).Slides[0];
        var openedShape = Assert.Single(opened.Objects);
        var loaded = PowerPointSdk.GetTableCellRichText(reopened, opened.Id, openedShape.Id, 0, 1);
        CheckFormatting(loaded, "Risk ");

        var resized = openedShape.Table!.InsertRow(0, 50).InsertColumn(0, 36);
        Assert.Null(resized.Rows[0].Cells[1].RichText);
        var cell = resized.Rows[1].Cells[1].WithText("Updated critical \nnext\nAccepted");
        resized = resized.WithCell(1, 2, cell);
        reopened.ApplyCommands(new(reopened.DocumentId, reopened.GetSnapshot().Revision, Guid.NewGuid(), "table structure",
            [new SetSlideTable(opened.Id, openedShape.Id, resized)]));
        await using var rebuilt = await RoundTrip(reopened, format);
        var result = Assert.Single(PowerPointSdk.GetDocument(rebuilt).Slides);
        var resultShape = Assert.Single(result.Objects);
        Assert.Equal(new SlideTableRange(1, 1, 1, 2), resultShape.Table!.ResolveCell(1, 2));
        var resultCell = resultShape.Table.Rows[1].Cells[1];
        Assert.Equal(SlideCellAnchor.Center, resultCell.Anchor);
        Assert.Equal(SlideCellDirection.VerticalReversed, resultCell.Direction);
        Assert.Equal(new SlideTableMargins(5, 4, 7, 6), resultCell.Margins);
        Assert.Equal(cell.Text, resultCell.Text);
        CheckFormatting(PowerPointSdk.GetTableCellRichText(rebuilt, result.Id, resultShape.Id, 1, 2), "Updated ");

        var pdf = await DocumentOutput.RenderPdfAsync(rebuilt.GetSnapshot(), "Cell formatting");
        Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "critical"));
        Assert.Single(await DocumentOutput.FindPdfAsync([.. pdf.Bytes], "Accepted"));
        using var png = new MemoryStream();
        await rebuilt.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72));
        using var bitmap = SKBitmap.Decode(png.ToArray());
        Assert.Contains(bitmap.Pixels, pixel => pixel.Red >= 145 && pixel.Green < 90 && pixel.Blue < 110);
        Assert.Contains(bitmap.Pixels, pixel => pixel.Blue >= 105 && pixel.Red < 80 && pixel.Green < 130);
    }

    private static void CheckFormatting(SlideRichText content, string prefix)
    {
        Assert.Equal(2, content.Paragraphs.Length);
        var first = content.Paragraphs[0];
        Assert.Equal(ParagraphAlignment.Center, first.Alignment);
        Assert.Equal(6, first.LeftIndent, 5);
        Assert.StartsWith(prefix, first.PlainText);
        Assert.EndsWith(" \nnext", first.PlainText);
        var emphasis = Assert.Single(first.Runs, run => run.Text == "critical");
        Assert.Equal(20, emphasis.Style!.PointSize);
        Assert.Equal("#B32038", emphasis.Style.Color);
        Assert.Equal("SimSun", emphasis.Style.EastAsianFont);
        Assert.True(emphasis.Style.Bold);
        Assert.True(emphasis.Style.Underline);
        Assert.False(emphasis.Style.Italic);
        var second = content.Paragraphs[1];
        Assert.Equal(ParagraphAlignment.Right, second.Alignment);
        Assert.Equal(3, second.SpaceBefore, 5);
        Assert.Equal(1.2, second.LineSpacingRatio!.Value, 5);
        Assert.Equal("#174D90", Assert.Single(second.Runs).Style!.Color);
    }

    private static async Task<WorksSession> RoundTrip(WorksSession session, WorksFormat format)
    {
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        stream.Position = 0;
        if (format == WorksFormat.Pptx)
        {
            using var native = Pptx.Open(stream, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(issue => issue.Description));
        }
        stream.Position = 0;
        return await PowerPointSdk.OpenAsync(stream, new("mixed-cell" + DocumentStore.Extension(format)));
    }
}
