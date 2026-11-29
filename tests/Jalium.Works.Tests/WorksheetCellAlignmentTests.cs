using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using PdfDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WorksheetCellAlignmentTests
{
    [Fact]
    public async Task LayoutChangesKeepValuesAndOtherStylesThroughNativeAndWorksRoundTrips()
    {
        var first = new CellAddress(0, 0);
        var second = new CellAddress(0, 1);
        var original = new CellStyle(Bold: true, Color: "#21517D", NumberFormat: CellNumberFormat.Percent)
            { FontFamily = "Arial", PointSize = 13 };
        var sheet = new Worksheet(Guid.NewGuid(), "Alignment", ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(first, new("0.25", CellValueKind.Number, original)).Add(second, new("Vertical")));
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var alignment = new ExcelCellAlignment(CellHorizontalAlignment.Right, CellVerticalAlignment.Top, 2, false, true, -40);
        Assert.True(ExcelSdk.SetCellAlignment(session, sheet.Id, new(first, first), alignment).Changed);
        Assert.True(ExcelSdk.SetCellAlignment(session, sheet.Id, new(second, second), new(Rotation: CellStyle.StackedTextRotation)).Changed);
        Assert.True(session.Undo());
        Assert.Null(ExcelSdk.GetDocument(session).Sheets[0].Cells[second].Style);
        Assert.True(session.Redo());
        Assert.Equal(original with
        {
            HorizontalAlignment = CellHorizontalAlignment.Right, VerticalAlignment = CellVerticalAlignment.Top,
            Indent = 2, ShrinkToFit = true, TextRotation = -40
        }, ExcelSdk.GetDocument(session).Sheets[0].Cells[first].Style);

        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == EngineFormat.Xlsx)
            {
                using var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(native).Select(issue => issue.Description));
                using var archive = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true);
                using var part = archive.GetEntry("xl/styles.xml")!.Open();
                var root = XDocument.Load(part).Root!;
                var alignments = root.Descendants(root.Name.Namespace + "alignment").ToArray();
                var firstLayout = Assert.Single(alignments, item => (string?)item.Attribute("textRotation") == "130");
                Assert.Equal("right", (string?)firstLayout.Attribute("horizontal"));
                Assert.Equal("top", (string?)firstLayout.Attribute("vertical"));
                Assert.Equal("2", (string?)firstLayout.Attribute("indent"));
                Assert.Equal("1", (string?)firstLayout.Attribute("shrinkToFit"));
                Assert.Contains(alignments, item => (string?)item.Attribute("textRotation") == "255");
            }
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("alignment" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var cells = ExcelSdk.GetDocument(reopened).Sheets[0].Cells;
            Assert.Equal(ExcelSdk.GetDocument(session).Sheets[0].Cells[first], cells[first]);
            Assert.Equal(CellStyle.StackedTextRotation, cells[second].Style!.TextRotation);
        }
    }

    [Fact]
    public async Task AutomaticRowsMeasureTheDisplayedTextAtCurrentWidth()
    {
        var address = new CellAddress(0, 0);
        var range = new CellRange(address, address);
        var sheet = new Worksheet(Guid.NewGuid(), "Fit", ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(address, new("项目进度 Quarter review and deliverables", Style: new CellStyle { FontFamily = "Arial", WrapText = true })))
        {
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 10),
            RowHeights = ImmutableDictionary<int, double>.Empty.Add(0, 24)
        };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        Assert.Equal(24, ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 0));
        Assert.True(ExcelSdk.RestoreAutomaticRowHeight(session, sheet.Id, range).Changed);
        double wrapped = ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 0);
        Assert.True(wrapped > 35);
        Assert.Equal(wrapped, ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 0));
        var snapshot = session.GetSnapshot();
        session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "worksheet-width",
            [new SetWorksheetColumnWidth(sheet.Id, 0, 98)]));
        Assert.Equal(WorksheetGridLayout.DefaultRowHeightPoints, ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 0));
        Assert.True(session.Undo());
        Assert.Equal(wrapped, ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 0));
        Assert.True(session.Undo());
        Assert.Equal(24, ExcelSdk.GetEffectiveRowHeight(session, sheet.Id, 0));
    }

    [Fact]
    public async Task FixedPagesContainWrappedShrunkAndRotatedText()
    {
        var wrap = new CellStyle { WrapText = true, VerticalAlignment = CellVerticalAlignment.Top, FontFamily = "Arial" };
        var cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(0, 0), new("START\nCONTINUE", Style: wrap))
            .Add(new(0, 1), new("ROTATED", Style: wrap with { WrapText = false, TextRotation = 45 }))
            .Add(new(1, 0), new("SHRINK1234567890123", Style: wrap with { WrapText = false, ShrinkToFit = true }));
        var sheet = new Worksheet(Guid.NewGuid(), "Fixed", cells)
        {
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 12).Add(1, 16),
            PrintSettings = new() { PrintArea = new(new(0, 0), new(1, 1)) }
        };
        var snapshot = new DocumentSnapshot(0, new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var output = await DocumentOutput.RenderPdfAsync(snapshot, "Alignment");
        using var pdf = PdfDocument.Open(output.Bytes);
        var page = pdf.GetPage(1);
        var words = page.GetWords().ToArray();
        Assert.Contains(words, word => word.Text == "START");
        Assert.Contains(words, word => word.Text == "CONTINUE");
        Assert.Contains(words, word => word.Text == "SHRINK1234567890123");
        Assert.Contains(page.Letters, letter => letter.Value == "R" &&
            Math.Abs(letter.EndBaseLine.Y - letter.StartBaseLine.Y) > 1);
        using var png = new MemoryStream();
        var receipt = await DocumentOutput.RenderPagePngAsync(snapshot, png, new(Dpi: 72));
        Assert.Equal((int)Math.Ceiling(page.Width), receipt.PixelWidth);
        Assert.Equal((int)Math.Ceiling(page.Height), receipt.PixelHeight);
        Assert.True(png.Length > 1_000);
    }
}
