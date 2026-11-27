using System.Collections.Immutable;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using Format = Jalium.Works.Engine.DocumentFormat;
using PigDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WorksheetChartPrintTests
{
    [Fact]
    public async Task NativeAnchorsAndRowsFollowTheirOwnMoveAndResizeBehavior()
    {
        var start = new WorksheetChartMarker(new CellAddress(2, 0));
        var end = new WorksheetChartMarker(new CellAddress(10, 4));
        var charts = new[]
        {
            Chart("Fixed chart", new(default, Absolute: new(0, 533_400)), print: false),
            Chart("Moving chart", new(start)),
            Chart("Resizing chart", new(start, end)),
            Chart("Move only", new(start, end, Behavior: WorksheetChartAnchorBehavior.MoveOnly)),
            Chart("Fixed marker", new(start, end, Behavior: WorksheetChartAnchorBehavior.Fixed))
        };
        var sheet = Worksheet.Create("Charts") with { Charts = [.. charts], DefaultRowHeight = 21 };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var edit = new SetWorksheetRowHeight(sheet.Id, 0, 51);
        var request = new ApplyRequest(session.DocumentId, 0, Guid.NewGuid(), "chart-layout", [edit]);
        Assert.Equal(session.ApplyCommands(request), session.ApplyCommands(request));
        Apply(new SetWorksheetRowHeight(sheet.Id, 4, 66));
        var actual = ExcelSdk.GetDocument(session).Sheets[0];
        var before = new WorksheetGridLayout(sheet);
        var after = new WorksheetGridLayout(actual);
        Assert.Equal(before.ChartBounds(charts[0].Anchor), after.ChartBounds(actual.Charts[0].Anchor));
        Check(1, 40, 0);
        Check(2, 40, 60);
        Check(3, 40, 0);
        Check(4, 0, 0);

        using var xlsx = new MemoryStream();
        await session.SaveCopyAsync(xlsx, Format.Xlsx);
        using (var inspection = new MemoryStream(xlsx.ToArray()))
        using (var file = SpreadsheetDocument.Open(inspection, false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(file));
            var worksheet = file.WorkbookPart!.WorksheetParts.Single();
            XNamespace xdr = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
            using var drawing = worksheet.DrawingsPart!.GetStream();
            var root = XElement.Load(drawing);
            Assert.Equal(["absoluteAnchor", "oneCellAnchor", "twoCellAnchor", "twoCellAnchor", "twoCellAnchor"],
                root.Elements().Select(node => node.Name.LocalName).ToArray());
            Assert.Equal("0", (string?)root.Elements().First().Element(xdr + "clientData")?.Attribute("fPrintsWithSheet"));
            Assert.Equal("oneCell", (string?)root.Elements().ElementAt(3).Attribute("editAs"));
            Assert.Equal("absolute", (string?)root.Elements().ElementAt(4).Attribute("editAs"));
            XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            using var markup = worksheet.GetStream();
            var rows = XElement.Load(markup).Descendants(main + "row");
            Assert.Equal(["51", "66"], rows.Select(row => (string)row.Attribute("ht")!).ToArray());
        }
        xlsx.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(xlsx, new WorksOpenOptions("anchors.xlsx"));
        var restored = ExcelSdk.GetDocument(reopened).Sheets[0];
        Assert.Equal(actual.RowHeights.OrderBy(item => item.Key), restored.RowHeights.OrderBy(item => item.Key));
        Assert.Equal(actual.Charts.Select(chart => chart.Anchor), restored.Charts.Select(chart => chart.Anchor));
        Assert.False(restored.Charts[0].PrintWithSheet);

        Apply(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 0, 1));
        var inserted = ExcelSdk.GetDocument(session).Sheets[0];
        var insertedLayout = new WorksheetGridLayout(inserted);
        Assert.Equal(after.ChartBounds(actual.Charts[4].Anchor), insertedLayout.ChartBounds(inserted.Charts[4].Anchor));
        Assert.Equal(after.ChartBounds(actual.Charts[3].Anchor).Height, insertedLayout.ChartBounds(inserted.Charts[3].Anchor).Height, 4);
        Assert.Equal(51d, inserted.RowHeights[1]);
        Assert.True(session.Undo());
        Assert.Equal(actual.Charts.Select(chart => chart.Anchor), ExcelSdk.GetDocument(session).Sheets[0].Charts.Select(chart => chart.Anchor));

        void Apply(DocumentEdit operation) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(),
            "chart-layout", [operation]));
        void Check(int index, double dy, double dh)
        {
            var old = before.ChartBounds(charts[index].Anchor);
            var revised = after.ChartBounds(actual.Charts[index].Anchor);
            Assert.Equal(old.Y + dy, revised.Y, 4);
            Assert.Equal(old.Height + dh, revised.Height, 4);
        }
    }

    [Fact]
    public async Task PrintAndPngClipSameChartAcrossPagesWithoutRestartingTitle()
    {
        var tall = Chart("Revenue Continuation", new(new(new CellAddress(16, 0)), Width: 3_810_000, Height: 6_191_250));
        var hidden = Chart("Exclude From Print", new(default, Absolute: new(0, 0)), print: false);
        var sheet = Worksheet.Create("Printed charts") with
        {
            Charts = [tall, hidden],
            PrintSettings = new WorksheetPrintSettings
            {
                Paper = WorksheetPaperSize.Letter, Margins = new(.5, .5, .5, .5), PrintArea = new(new(0, 0), new(42, 5))
            }
        };
        var snapshot = new DocumentSnapshot(0, new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var result = await DocumentOutput.RenderPdfAsync(snapshot, "Print chart");
        Assert.Equal(2, result.PageCount);
        if (OperatingSystem.IsWindows()) Assert.Equal(DocumentOutput.ManagedWorksheetPdfVersion, result.RendererVersion);
        var bytes = result.Bytes.ToImmutableArray();
        Assert.Contains("Revenue Continuation", await DocumentOutput.ReadPdfTextAsync(bytes, 1));
        Assert.DoesNotContain("Revenue Continuation", await DocumentOutput.ReadPdfTextAsync(bytes, 2));
        Assert.DoesNotContain("Exclude From Print", await DocumentOutput.ReadPdfTextAsync(bytes, 1));
        Assert.True(await ColoredMarks(1) > 150);
        Assert.True(await ColoredMarks(2) > 150);

        async Task<int> ColoredMarks(int page)
        {
            using var png = new MemoryStream();
            await DocumentOutput.RenderPagePngAsync(snapshot, png, new(page, 72));
            using var image = SKBitmap.Decode(png.ToArray());
            int colored = 0;
            for (int y = 36; y < image.Height - 36; y += 2)
            for (int x = 36; x < image.Width - 36; x += 2)
                if (image.GetPixel(x, y) == new SKColor(34, 99, 73)) colored++;
            Assert.Equal(SKColors.White, image.GetPixel(33, 100));
            return colored;
        }
    }

    [Fact]
    public async Task PdfTitlePositionMovesByTheResizedRowHeightInPhysicalPoints()
    {
        var chart = Chart("Calibration", new(new(new CellAddress(2, 0))));
        var sheet = Worksheet.Create("Layout") with
        {
            Charts = [chart],
            PrintSettings = new WorksheetPrintSettings { PrintArea = new(new(0, 0), new(17, 4)) }
        };
        var session = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        double before = await PrintedTitleY();
        session.Execute(new SetWorksheetRowHeight(sheet.Id, 0, 51));
        double after = await PrintedTitleY();
        Assert.Equal(30, before - after, 3);
        Assert.True(session.Undo());
        Assert.Equal(before, await PrintedTitleY(), 3);

        async Task<double> PrintedTitleY()
        {
            var artifact = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Calibration proof");
            using var pdf = PigDocument.Open(artifact.Bytes);
            var title = Assert.Single(pdf.GetPage(1).GetWords(), word => word.Text == "Calibration");
            return title.BoundingBox.Bottom;
        }
    }

    private static WorksheetChart Chart(string title, WorksheetChartAnchor anchor, bool print = true)
        => new(Guid.NewGuid(), title, WorksheetChartKind.Column, anchor,
            [new(Guid.NewGuid(), "Revenue", new WorksheetChartSource(null) { Cache = [FormulaValue.Numeric(18), FormulaValue.Numeric(35)] })],
            ShowLegend: false, PrintWithSheet: print);
}
