using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using SkiaSharp;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetBubbleRadarChartTests
{
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";

    [Theory]
    [InlineData(WorksheetChartKind.Bubble, WorksheetRadarStyle.Standard, "bubbleChart")]
    [InlineData(WorksheetChartKind.Radar, WorksheetRadarStyle.Standard, "radarChart")]
    [InlineData(WorksheetChartKind.Radar, WorksheetRadarStyle.Filled, "radarChart")]
    [InlineData(WorksheetChartKind.Radar, WorksheetRadarStyle.Marker, "radarChart")]
    public async Task NativeChartTypeStyleAndIndependentCachesSurviveReopen(WorksheetChartKind kind, WorksheetRadarStyle style, string element)
    {
        var (book, sheet, chart) = Fixture(kind);
        bool bubble = kind == WorksheetChartKind.Bubble;
        chart = chart with
        {
            RadarStyle = style, Bubble = bubble ? new(135, true, true) : null,
            Formatting = new(ValueAxis: new(Minimum: 0, Maximum: 100, MajorUnit: 20),
                DataLabels: new(false, !bubble) { ShowBubbleSize = bubble }),
            Series = [.. chart.Series.Select(s => s with { Formatting = new("#2357C1") })]
        };
        await using var session = ExcelSdk.FromDocument(book);
        Apply(session, new SetWorksheetChart(sheet.Id, chart.Id, chart));
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Xlsx);
        using (var package = SpreadsheetDocument.Open(new MemoryStream(output.ToArray()), false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(package).Select(e => e.Description));
            var part = Assert.Single(Assert.Single(package.WorkbookPart!.WorksheetParts).DrawingsPart!.ChartParts);
            using var stream = part.GetStream();
            var xml = XElement.Load(stream);
            var group = Assert.Single(xml.Descendants(C + element));
            Assert.Equal(2, group.Elements(C + "ser").Count());
            Assert.Equal(bubble ? 2 : 1, xml.Descendants(C + "valAx").Count());
            if (bubble)
            {
                var second = group.Elements(C + "ser").Last();
                Assert.Equal("'Market data'!$A$2:$A$5", Formula("xVal"));
                Assert.Equal("'Market data'!$D$2:$D$5", Formula("yVal"));
                Assert.Equal("'Market data'!$E$2:$E$5", Formula("bubbleSize"));
                Assert.Equal("135", (string?)group.Element(C + "bubbleScale")?.Attribute("val"));
                Assert.Equal("1", (string?)group.Descendants(C + "showBubbleSize").Single().Attribute("val"));
                string Formula(string name) => second.Element(C + name)!.Descendants(C + "f").Single().Value;
            }
            else
            {
                Assert.Equal(style.ToString().ToLowerInvariant(), (string?)group.Element(C + "radarStyle")?.Attribute("val"));
                Assert.Equal(style == WorksheetRadarStyle.Marker ? 2 : 0, group.Descendants(C + "marker").Count());
            }
        }
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("metrics.xlsx"));
        Assert.DoesNotContain(reopened.Compatibility, n => n.Code.StartsWith("XLS-CHART", StringComparison.Ordinal));
        var result = ExcelSdk.CalculateChart(reopened, sheet.Id, chart.Id);
        Assert.Equal(kind, result.Chart.Kind);
        Assert.Equal(style, result.Chart.RadarStyle);
        Assert.Equal(chart.Bubble, result.Chart.Bubble);
        Assert.Equal(chart.Series[1].Id, result.Chart.Series[1].Id);
        Assert.Equal("#2357C1", result.Chart.Series[1].Formatting?.Color);
        Assert.Equal(bubble, result.Chart.Formatting!.DataLabels!.ShowBubbleSize);
        Assert.False(result.HasWarnings);
        if (bubble)
        {
            Assert.Empty(chart.Series[0].BubbleSizes!.Cache);
            Assert.Equal(16, result.Chart.Series[1].BubbleSizes!.Cache[0].Number);
            Assert.Equal(16, result.Series[1].BubbleSizes!.Points[0].Value.Number);
            Assert.False(result.Series[1].BubbleSizes!.UsesCache);
        }
        Assert.True(session.Undo());
        Assert.Empty(ExcelSdk.GetDocument(session).Sheets[0].Charts);
        Assert.True(session.Redo());
        Assert.Equal(kind, ExcelSdk.GetDocument(session).Sheets[0].Charts[0].Kind);
    }

    [Fact]
    public async Task SizeReferencesMoveWithCellsAndFallBackOnlyForTheLostVector()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Bubble);
        var other = Worksheet.Create("Scale") with { Cells = sheet.Cells };
        var series = chart.Series[0] with { BubbleSizes = new("='Scale'!$C$2:$C$5") };
        chart = chart with { Series = [series], Bubble = new(90, true) };
        await using var session = ExcelSdk.FromDocument(book with { Sheets = [sheet with { Charts = [chart] }, other] });
        WorksheetChartProjection Read() => ExcelSdk.CalculateChart(session, sheet.Id, chart.Id);
        Assert.Equal(4, Read().Series[0].BubbleSizes!.Points[0].Value.Number);
        Apply(session, new SetCells(other.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 2), new Cell("=7*5"))));
        Assert.Equal(35, Read().Series[0].BubbleSizes!.Points[0].Value.Number);
        Apply(session, new InsertWorksheetAxis(other.Id, WorksheetAxis.Row, 2, 1));
        Apply(session, new RenameWorksheet(other.Id, "New scale"));
        Assert.Equal("='New scale'!$C$2:$C$6", Read().Chart.Series[0].BubbleSizes!.Formula);
        Assert.True(Read().HasWarnings);
        Apply(session, new DeleteWorksheet(other.Id));
        Assert.True(Read().Series[0].BubbleSizes!.UsesCache);
        Assert.False(Read().Series[0].Values.UsesCache);
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, Format.Works);
        file.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(file, new WorksOpenOptions("cache.jwork"));
        var result = ExcelSdk.CalculateChart(restored, sheet.Id, chart.Id);
        Assert.Equal(chart.Bubble, result.Chart.Bubble);
        Assert.True(result.Series[0].BubbleSizes!.UsesCache);
        Assert.Equal(35, result.Series[0].BubbleSizes!.Points[0].Value.Number);
        Assert.True(session.Undo());
        Assert.False(Read().Series[0].BubbleSizes!.UsesCache);
    }

    [Fact]
    public async Task PromotingToChartSheetQualifiesLocalSizeFormula()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Bubble);
        chart = chart with { Series = [chart.Series[0] with { BubbleSizes = new("=$C$2:$C$5") }] };
        await using var session = ExcelSdk.FromDocument(book with { Sheets = [sheet with { Charts = [chart] }] });
        var target = Guid.NewGuid();
        Apply(session, new MoveWorksheetChart(sheet.Id, chart.Id, target, "Chart"));
        var result = ExcelSdk.CalculateChart(session, target, chart.Id);
        Assert.Equal("='Market data'!$C$2:$C$5", result.Chart.Series[0].BubbleSizes!.Formula);
        Assert.False(result.HasWarnings);
        Assert.Equal(4, result.Series[0].BubbleSizes!.Points[0].Value.Number);
    }

    [Theory]
    [InlineData(WorksheetChartKind.Bubble, WorksheetRadarStyle.Standard, "bubble")]
    [InlineData(WorksheetChartKind.Radar, WorksheetRadarStyle.Filled, "filled-radar")]
    [InlineData(WorksheetChartKind.Radar, WorksheetRadarStyle.Marker, "radar")]
    public async Task OdsUsesNativeClassAndDomainOrder(WorksheetChartKind kind, WorksheetRadarStyle style, string name)
    {
        var (book, sheet, chart) = Fixture(kind);
        chart = chart with { RadarStyle = style };
        await using var session = ExcelSdk.FromDocument(book with { Sheets = [sheet with { Charts = [chart] }] });
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Ods, allowLoss: true);
        using (var package = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true))
        {
            using var stream = package.GetEntry("Object 1/content.xml")!.Open();
            XNamespace component = "urn:oasis:names:tc:opendocument:xmlns:chart:1.0";
            XNamespace table = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
            var first = XElement.Load(stream).Descendants(component + "series").First();
            Assert.Equal("chart:" + name, (string?)first.Attribute(component + "class"));
            if (kind == WorksheetChartKind.Bubble)
            {
                Assert.Equal("'Market data'.$C$2:.$C$5", (string?)first.Attribute(component + "values-cell-range-address"));
                Assert.Equal(["'Market data'.$B$2:.$B$5", "'Market data'.$A$2:.$A$5"],
                    first.Elements(component + "domain").Select(d => d.Attribute(table + "cell-range-address")!.Value).ToArray());
            }
        }
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("metrics.ods"));
        var result = ExcelSdk.CalculateChart(reopened, sheet.Id, chart.Id);
        Assert.False(result.HasWarnings);
        Assert.Equal(kind, result.Chart.Kind);
        Assert.Equal(style, result.Chart.RadarStyle);
        Assert.Equal(20, result.Series[0].Values.Points[0].Value.Number);
        if (kind == WorksheetChartKind.Bubble)
            Assert.Equal(4, result.Series[0].BubbleSizes!.Points[0].Value.Number);
        else Assert.NotEqual(true, result.Chart.Formatting?.CategoryAxis?.Reversed);
    }

    [Fact]
    public void BubbleSizesShareAScaleAndBlankErrorHiddenAndNegativeRowsStayAligned()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Bubble);
        var area = Draw(book, chart);
        Assert.Equal(5, area.Circles.Count);
        Assert.Equal(5, new WorkbookCalculation(book).CalculateChart(sheet.Id, chart).CountBubbles());
        Assert.Equal(2, area.Circles[0].Radius / area.Circles[1].Radius, 6);
        Assert.All(area.Circles, c => Assert.True(c.Center.X > c.Radius && c.Center.Y > c.Radius &&
            c.Center.X + c.Radius < 600 && c.Center.Y + c.Radius < 360));
        var diameter = Draw(book, chart with { Bubble = new(150, true, true),
            Formatting = new(DataLabels: new(false, NumberFormat: "0.00", LinkNumberFormat: false) { ShowBubbleSize = true }) });
        Assert.Equal(6, diameter.Circles.Count);
        Assert.Equal(1.5, diameter.Circles[0].Radius / area.Circles[0].Radius, 6);
        Assert.Equal(4, diameter.Circles[0].Radius / diameter.Circles[1].Radius, 6);
        Assert.Single(diameter.Circles, c => c.Fill.Alpha == 0 && c.Pen is not null);
        Assert.Contains("-2.00", diameter.Text);
        var hidden = book with { Sheets = [sheet with { ManuallyHiddenRows = [1] }] };
        Assert.Equal(3, Draw(hidden, chart).Circles.Count);
        Assert.Equal(5, Draw(hidden, chart with { IncludeHiddenRows = true }).Circles.Count);
        Assert.Empty(Draw(book, chart with { Bubble = new(0) }).Circles);
    }

    [Fact]
    public void RadarUsesSeparateSpokesAndStopsFillAtMissingValues()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Radar);
        chart = chart with { RadarStyle = WorksheetRadarStyle.Filled, Series = [chart.Series[0]] };
        var result = Draw(book, chart);
        var vertices = Assert.Single(result.Polygons);
        Assert.Equal(4, vertices.Length);
        Assert.True(vertices[1].X > vertices[0].X);
        var reversed = Draw(book, chart with { Formatting = new(CategoryAxis: new(Reversed: true)) });
        Assert.True(reversed.Polygons[0][1].X < vertices[0].X);
        var gap = book with { Sheets = [sheet with { Cells = sheet.Cells.Remove(new(2, 1)) }] };
        Assert.Empty(Draw(gap, chart).Polygons);
        Assert.Single(Draw(gap, chart with { Blanks = WorksheetChartBlankMode.Zero }).Polygons);
        var hidden = book with { Sheets = [sheet with { ManuallyHiddenRows = [2] }] };
        Assert.Equal(3, Assert.Single(Draw(hidden, chart).Polygons).Length);
        Assert.Equal(4, Draw(book, chart with { RadarStyle = WorksheetRadarStyle.Marker }).Circles.Count);
        var tooFew = book with { Sheets = [sheet with { ManuallyHiddenRows = [2, 3] }] };
        Assert.Contains("雷达图至少需要三个可见类别", Draw(tooFew, chart).Text);
    }

    [Fact]
    public void NumericAxesBoundBubblesAcrossSeriesWithoutFabricatingCoordinates()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Bubble);
        var data = sheet.Cells.SetItem(new(1, 0), new Cell("-5")).Remove(new(3, 3));
        book = book with { Sheets = [sheet with { Cells = data }] };
        chart = chart with
        {
            Formatting = new(CategoryAxis: new(Minimum: 1, Maximum: 20, LogarithmicBase: 10),
                ValueAxis: new(Minimum: 0, Maximum: 100, Reversed: true))
        };
        var result = Draw(book, chart);
        Assert.Single(result.Circles);
        Assert.Equal(1, new WorkbookCalculation(book).CalculateChart(sheet.Id, chart).CountBubbles());
        var zero = chart with { Blanks = WorksheetChartBlankMode.Zero };
        Assert.Equal(2, Draw(book, zero).Circles.Count);
        Assert.Equal(2, new WorkbookCalculation(book).CalculateChart(sheet.Id, zero).CountBubbles());
        var hidden = book with { Sheets = [book.Sheets[0] with { ManuallyHiddenRows = [2] }] };
        Assert.Empty(Draw(hidden, chart).Circles);
        Assert.Equal(0, new WorkbookCalculation(hidden).CalculateChart(sheet.Id, chart).CountBubbles());
    }

    [Fact]
    public void ZeroRadarSeriesCollapsesToCenterInsteadOfFillingTheOuterRing()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Radar);
        var cells = sheet.Cells;
        for (int i = 1; i <= 4; i++) cells = cells.SetItem(new(i, 1), new Cell("0"));
        var zero = book with { Sheets = [sheet with { Cells = cells }] };
        var result = Draw(zero, chart with { RadarStyle = WorksheetRadarStyle.Marker, Series = [chart.Series[0]] });
        Assert.Equal(4, result.Circles.Count);
        Assert.Single(result.Circles.Select(point => point.Center).Distinct());
    }

    [Theory]
    [InlineData("175%", true)]
    [InlineData("301", false)]
    public async Task NativePercentScaleAndUnknownScaleHaveDistinctImportPaths(string scale, bool editable)
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Bubble);
        await using var session = ExcelSdk.FromDocument(book with { Sheets = [sheet with { Charts = [chart] }] });
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Xlsx);
        using (var package = new ZipArchive(output, ZipArchiveMode.Update, leaveOpen: true))
        {
            var part = package.GetEntry("xl/charts/chart1.xml")!;
            XElement root;
            using (var input = part.Open()) root = XElement.Load(input);
            root.Descendants(C + "bubbleScale").Single().SetAttributeValue("val", scale);
            using var stream = part.Open();
            stream.SetLength(0);
            root.Save(stream);
        }
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("scale.xlsx"));
        var restored = ExcelSdk.GetDocument(reopened).Sheets[0];
        if (editable)
            Assert.Equal(175, Assert.Single(restored.Charts).Bubble?.ScalePercent);
        else
        {
            Assert.Empty(restored.Charts);
            Assert.Single(restored.DrawingPassthrough);
            using var saved = new MemoryStream();
            await reopened.SaveCopyAsync(saved, Format.Xlsx);
            using var original = new ZipArchive(saved, ZipArchiveMode.Read);
            using var preserved = original.GetEntry("xl/charts/chart1.xml")!.Open();
            Assert.Equal(scale, (string?)XElement.Load(preserved).Descendants(C + "bubbleScale").Single().Attribute("val"));
        }
    }

    [Fact]
    public void RejectsAmbiguousOrMisleadingCombinations()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Bubble);
        Assert.Throws<ArgumentException>(() => WorksheetCharts.FromSelection(book, sheet.Id, new(new(0, 0), new(4, 3)), chart.Kind, ""));
        Assert.Throws<ArgumentException>(() => WorksheetCharts.FromSelection(book, sheet.Id, new(new(0, 0), new(2, 2)), WorksheetChartKind.Radar, ""));
        Assert.Throws<InvalidDataException>(() => Draw(book, chart with { Bubble = new(301) }));
        Assert.Throws<InvalidDataException>(() => Draw(book, chart with { DateAxis = true }));
        Assert.Throws<InvalidDataException>(() => Draw(book, chart with { Series = [chart.Series[0] with { BubbleSizes = null }] }));
        Assert.Throws<InvalidDataException>(() => Draw(book, chart with { Kind = WorksheetChartKind.Line }));
        var radar = Fixture(WorksheetChartKind.Radar).Chart;
        Assert.Throws<InvalidDataException>(() => Draw(book, radar with { Series =
            [radar.Series[0] with { Formatting = new(LinearTrend: new()) }] }));
    }

    [Theory]
    [InlineData(WorksheetChartKind.Bubble)]
    [InlineData(WorksheetChartKind.Radar)]
    public async Task PrintsLiveGeometryToPdfAndPng(WorksheetChartKind kind)
    {
        var (book, sheet, chart) = Fixture(kind);
        chart = chart with { Anchor = new(new(new CellAddress(6, 0))),
            RadarStyle = kind == WorksheetChartKind.Radar ? WorksheetRadarStyle.Filled : default };
        var snapshot = new DocumentSnapshot(0, book with { Sheets = [sheet with { Charts = [chart] }] });
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Charts");
        Assert.Contains(chart.Title, await DocumentOutput.ReadPdfTextAsync(pdf.Bytes.ToImmutableArray(), 1));
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, png, new(1, 72));
        using var image = SKBitmap.Decode(png.ToArray());
        int colored = 0;
        for (int y = 120; y < image.Height; y += 2)
        for (int x = 36; x < image.Width - 36; x += 2)
        {
            var pixel = image.GetPixel(x, y);
            if (pixel.Green - pixel.Red > 13 || pixel.Blue - pixel.Red > 16) colored++;
        }
        Assert.True(colored > 180, $"Only {colored} colored sample pixels.");
    }

    private static (WorkbookDocument Book, Worksheet Sheet, WorksheetChart Chart) Fixture(WorksheetChartKind kind)
    {
        string[,] rows = { { "X", "Series A", "Size A", "Series B", "Size B" },
            { "5", "20", "4", "25", "16" }, { "8", "45", "-2", "30", "3" },
            { "17", "55", "", "58", "2" }, { "23", "80", "=#N/A", "70", "1" } };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < rows.GetLength(0); row++)
        for (int col = 0; col < rows.GetLength(1); col++)
            if (rows[row, col].Length > 0) cells.Add(new(row, col), new Cell(rows[row, col]));
        var sheet = Worksheet.Create("Market data") with { Cells = cells.ToImmutable() };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        return (book, sheet, WorksheetCharts.FromSelection(book, sheet.Id,
            new(new(0, 0), new(4, kind == WorksheetChartKind.Bubble ? 4 : 2)), kind, "Market analysis"));
    }

    private static void Apply(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "chart-tests", [edit]));

    private static Scene Draw(WorkbookDocument book, WorksheetChart chart)
    {
        var scene = new Scene();
        WorksheetChartGeometry.Draw(scene, new WorkbookCalculation(book).CalculateChart(book.Sheets[0].Id, chart),
            600, 360, CultureInfo.InvariantCulture);
        Assert.Equal(0, scene.Clips);
        return scene;
    }

    private sealed class Scene : IWorksheetChartDrawing
    {
        internal int Clips;
        internal readonly List<(ChartBrush Fill, ChartPen? Pen, ChartPoint Center, double Radius)> Circles = [];
        internal readonly List<ChartPoint[]> Polygons = [];
        internal readonly List<string> Text = [];
        public void PushClip(ChartRect bounds) => Clips++;
        public void PopClip() => Clips--;
        public void DrawLine(ChartPen pen, ChartPoint first, ChartPoint last) { }
        public void DrawRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds) { }
        public void DrawRoundedRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds, double x, double y) { }
        public void DrawEllipse(ChartBrush brush, ChartPen? pen, ChartPoint center, double x, double y)
        {
            Assert.Equal(x, y);
            Circles.Add((brush, pen, center, x));
        }
        public void DrawPolygon(IList<ChartPoint> points, ChartBrush fill) => Polygons.Add(points.ToArray());
        public void DrawText(string text, ChartRect bounds, double size, ChartBrush brush, bool bold, WorksheetChartTextAlignment alignment) =>
            Text.Add(text);
    }
}
