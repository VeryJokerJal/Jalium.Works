using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using SkiaSharp;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetComboChartTests
{
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly WorksheetChartAxis Margin = new("Margin", 0, 1, .25, NumberFormat: "0%", LinkNumberFormat: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroupedXlsxRetainsSeriesOrderIdentityAndIndependentAxisPairs(bool dates)
    {
        var (book, sheet, chart) = Fixture(dates);
        await using var session = ExcelSdk.FromDocument(book);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Xlsx);
        using (var package = SpreadsheetDocument.Open(new MemoryStream(output.ToArray()), false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(package).Select(e => e.Description));
            var part = Assert.Single(Assert.Single(package.WorkbookPart!.WorksheetParts).DrawingsPart!.ChartParts);
            using var stream = part.GetStream();
            var xml = XElement.Load(stream);
            var primary = Assert.Single(xml.Descendants(C + "barChart"));
            var secondary = Assert.Single(xml.Descendants(C + "lineChart"));
            var area = Assert.Single(xml.Descendants(C + "areaChart"));
            Assert.Equal("2", Val(area.Element(C + "ser")!, "order"));
            Assert.Equal("0", Val(primary.Element(C + "ser")!, "idx"));
            Assert.Equal("1", Val(secondary.Element(C + "ser")!, "order"));
            Assert.Equal("'Metrics'!$C$2:$C$5", secondary.Descendants(C + "val").Single().Descendants(C + "f").Single().Value);
            var right = xml.Descendants(C + "valAx").Single(a => Val(a, "axPos") == "r");
            var mirror = xml.Descendants(C + (dates ? "dateAx" : "catAx")).Single(a => Val(a, "delete") == "1");
            Assert.Equal(Val(right, "axId"), Val(mirror, "crossAx"));
            Assert.Equal(Val(mirror, "axId"), Val(right, "crossAx"));
            Assert.Equal("max", Val(right, "crosses"));
            Assert.Equal(Val(right, "axId"), (string?)secondary.Elements(C + "axId").Last().Attribute("val"));
            Assert.Equal("0%", (string?)right.Element(C + "numFmt")?.Attribute("formatCode"));
            Assert.Equal(2, xml.Descendants(C + "valAx").Count());
        }
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("report.xlsx"));
        Assert.DoesNotContain(reopened.Compatibility, n => n.Code.StartsWith("XLS-CHART", StringComparison.Ordinal));
        var result = ExcelSdk.CalculateChart(reopened, sheet.Id, chart.Id);
        Assert.False(result.HasWarnings);
        Assert.Equal(WorksheetChartKind.Combo, result.Chart.Kind);
        Assert.Equal(dates, result.Chart.DateAxis);
        Assert.Equal(chart.Series.Select(s => s.Id), result.Chart.Series.Select(s => s.Id));
        Assert.Equal(chart.Series.Select(s => s.Combo), result.Chart.Series.Select(s => s.Combo));
        Assert.Equal(Margin, result.Chart.Formatting?.SecondaryValueAxis);
        Assert.Equal("#117B55", result.Chart.Series[1].Formatting?.Color);
        Assert.Equal(.25, result.Chart.Series[1].Values.Cache[0].Number);
        Assert.True(result.Chart.HasSecondaryAxis);
        Assert.False(result.Series[1].Values.UsesCache);
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("stacked")]
    [InlineData("percentStacked")]
    [InlineData("futureGrouping")]
    public async Task SecondaryFirstImportPreservesGroupingAndKeepsUnknownObjects(string grouping)
    {
        var (book, _, _) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Xlsx);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Update, leaveOpen: true))
        {
            var part = zip.GetEntry("xl/charts/chart1.xml")!;
            XElement xml;
            using (var input = part.Open()) xml = XElement.Load(input);
            var line = xml.Descendants(C + "lineChart").Single();
            var plot = line.Parent!;
            line.Remove();
            plot.AddFirst(line);
            var right = plot.Elements(C + "valAx").Single(a => Val(a, "axPos") == "r");
            right.Element(C + "axPos")!.SetAttributeValue("val", "l");
            line.Element(C + "grouping")!.SetAttributeValue("val", grouping);
            using var stream = part.Open();
            stream.SetLength(0);
            xml.Save(stream);
        }
        output.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("other.xlsx"));
        var result = ExcelSdk.GetDocument(restored).Sheets[0];
        if (grouping != "futureGrouping")
        {
            var actual = Assert.Single(result.Charts);
            Assert.Equal(Margin, actual.Formatting?.SecondaryValueAxis);
            Assert.Equal("Revenue", actual.Formatting?.ValueAxis?.Title);
            Assert.True(actual.Series[1].Combo?.SecondaryAxis);
            Assert.Equal(grouping switch
            {
                "stacked" => WorksheetChartGrouping.Stacked,
                "percentStacked" => WorksheetChartGrouping.PercentStacked,
                _ => WorksheetChartGrouping.Standard
            }, actual.Series[1].Combo!.Grouping);
            Assert.Empty(result.DrawingPassthrough);
        }
        else
        {
            Assert.Empty(result.Charts);
            Assert.Single(result.DrawingPassthrough);
        }
        using var saved = new MemoryStream();
        await restored.SaveCopyAsync(saved, Format.Xlsx);
        using var package = new ZipArchive(saved, ZipArchiveMode.Read);
        using var original = package.GetEntry("xl/charts/chart1.xml")!.Open();
        Assert.Equal(grouping, Val(XElement.Load(original).Descendants(C + "lineChart").Single(), "grouping"));
    }

    [Fact]
    public async Task SharedShapeWithInterleavedAxesPreservesEachGroupsLinkedNumberFormat()
    {
        var (book, sheet, chart) = Fixture();
        var cells = sheet.Cells.ToBuilder();
        for (int r = 1; r <= 4; r++)
            cells[new(r, 2)] = cells[new(r, 2)] with { Style = new(NumberFormat: CellNumberFormat.Percent) };
        chart = chart with
        {
            Series = [.. chart.Series.Select((s, i) => s with { Combo = new(WorksheetChartKind.Line, i == 1) })],
            Formatting = chart.Formatting! with { DataLabels = new() }
        };
        await using var session = ExcelSdk.FromDocument(book with
            { Sheets = [sheet with { Cells = cells.ToImmutable(), Charts = [chart] }] });
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Xlsx);
        using (var package = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true))
        {
            using var stream = package.GetEntry("xl/charts/chart1.xml")!.Open();
            var groups = XElement.Load(stream).Descendants(C + "lineChart").ToArray();
            Assert.Equal(2, groups.Length);
            Assert.Equal(new[] { "0", "2" }, groups[0].Elements(C + "ser").Select(s => Val(s, "idx")));
            Assert.Equal("1", Val(groups[1].Element(C + "ser")!, "idx"));
            Assert.Equal("0.00%", (string?)groups[1].Element(C + "dLbls")!.Element(C + "numFmt")!.Attribute("formatCode"));
        }
        output.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("lines.xlsx"));
        Assert.DoesNotContain(restored.Compatibility, n => n.Code == "XLS-CHART-DESIGN");
        var saved = ExcelSdk.CalculateChart(restored, sheet.Id, chart.Id).Chart;
        Assert.Equal(chart.Series.Select(s => s.Id), saved.Series.Select(s => s.Id));
        Assert.Equal(chart.Series.Select(s => s.Combo), saved.Series.Select(s => s.Combo));
        Assert.Equal(chart.Formatting.DataLabels, saved.Formatting?.DataLabels);
        var scene = Draw(ExcelSdk.GetDocument(restored), saved);
        Assert.Contains(scene.Text, t => t.Value.Contains('%') && t.Bounds.Left >= scene.Plot.Left && t.Bounds.Left < scene.Plot.Right);
        Assert.Contains(scene.Text, t => t.Value == "1000" && t.Bounds.Left >= scene.Plot.Left);
    }

    [Fact]
    public async Task OdsBindsEachSeriesToItsNamedValueAxis()
    {
        var (book, _, chart) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Ods, allowLoss: true);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true))
        {
            using var input = zip.GetEntry("Object 1/content.xml")!.Open();
            XNamespace od = "urn:oasis:names:tc:opendocument:xmlns:chart:1.0";
            var xml = XElement.Load(input);
            Assert.Equal(new[] { "chart:bar", "chart:line", "chart:area" },
                xml.Descendants(od + "series").Select(s => (string?)s.Attribute(od + "class")));
            var axes = xml.Descendants(od + "axis").Where(a => (string?)a.Attribute(od + "dimension") == "y").ToArray();
            Assert.Equal(2, axes.Length);
            Assert.Equal((string?)axes[1].Attribute(od + "name"),
                (string?)xml.Descendants(od + "series").ElementAt(1).Attribute(od + "attached-axis"));
        }
        output.Position = 0;
        await using var copy = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("metrics.ods"));
        var restored = Assert.Single(ExcelSdk.GetDocument(copy).Sheets[0].Charts);
        Assert.Equal(WorksheetChartKind.Combo, restored.Kind);
        Assert.Equal(chart.Series.Select(s => s.Combo), restored.Series.Select(s => s.Combo));
        Assert.Equal("Margin", restored.Formatting?.SecondaryValueAxis?.Title);
        Assert.Equal(.25, restored.Formatting?.SecondaryValueAxis?.MajorUnit);
    }

    [Fact]
    public async Task AssigningByIdIsOneRevisionAndSupportsTwoLinesOrOneSharedScale()
    {
        var (book, sheet, chart) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        var initial = session.GetSnapshot().Revision;
        var mapping = chart.Series.Reverse().ToDictionary(s => s.Id,
            s => new WorksheetComboSeries(WorksheetChartKind.Line, s.Id == chart.Series[0].Id));
        ExcelSdk.SetChartCombination(session, sheet.Id, chart.Id, mapping, expectedRevision: initial);
        WorksheetChart Read() => ExcelSdk.GetDocument(session).Sheets[0].Charts.Single();
        Assert.Equal(initial + 1, session.GetSnapshot().Revision);
        Assert.Equal(chart.Series.Select(s => s.Values.Formula), Read().Series.Select(s => s.Values.Formula));
        Assert.True(Read().Series[0].Combo?.SecondaryAxis);
        Assert.Equal(Margin, Read().Formatting?.SecondaryValueAxis);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.SetChartCombination(session, sheet.Id, chart.Id, mapping, expectedRevision: initial)).Diagnostic.Code);
        Assert.True(session.Undo());
        Assert.Equal(WorksheetChartKind.Area, Read().Series[2].Combo?.Kind);
        Assert.True(session.Redo());
        mapping[chart.Series[0].Id] = new(WorksheetChartKind.Column);
        ExcelSdk.SetChartCombination(session, sheet.Id, chart.Id, mapping);
        Assert.False(Read().HasSecondaryAxis);
        Assert.Null(Read().Formatting?.SecondaryValueAxis);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Xlsx);
        output.Position = 0;
        await using var copy = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("shared.xlsx"));
        var result = ExcelSdk.CalculateChart(copy, sheet.Id, chart.Id);
        Assert.False(result.Chart.HasSecondaryAxis);
        Assert.Equal(WorksheetChartKind.Combo, result.Chart.Kind);
        mapping.Remove(chart.Series[0].Id);
        Assert.Throws<ArgumentException>(() => ExcelSdk.SetChartCombination(session, sheet.Id, chart.Id, mapping));
    }

    [Fact]
    public void IndependentAxesPlaceMarksAtTheirOwnFractionsAndReversalAffectsOnlyOneScale()
    {
        var (book, _, chart) = Fixture();
        var scene = Draw(book, chart);
        Assert.Equal(4, scene.Bars.Count);
        Assert.Single(scene.Areas);
        Assert.Equal(4, scene.Dots.Count);
        Assert.Equal(scene.Plot.Height / 2, scene.Bars[0].Height, 6);
        Assert.Equal(scene.Plot.Bottom - scene.Plot.Height / 4, scene.Dots[0].Y, 6);
        Assert.Equal(scene.Bars[0].Left + (scene.Bars[0].Width + 1) / 2, scene.Dots[0].X, 6);
        Assert.Contains(scene.Text, label => label.Value == "1500" && label.Bounds.Right < scene.Plot.Left);
        Assert.Contains(scene.Text, label => label.Value == "75%" && label.Bounds.Left > scene.Plot.Right);
        var reversed = Draw(book, chart with { Formatting = chart.Formatting! with
            { SecondaryValueAxis = Margin with { Reversed = true } } });
        Assert.Equal(scene.Bars, reversed.Bars);
        Assert.Equal(scene.Plot.Top + scene.Plot.Height / 4, reversed.Dots[0].Y, 6);
    }

    [Fact]
    public void TwoValueColumnsUseImplicitCategoriesAndSeparateZeroBaselines()
    {
        var (book, sheet, _) = Fixture();
        sheet = sheet with { Cells = sheet.Cells.SetItem(new(1, 1), new Cell("-1000")) };
        book = book with { Sheets = [sheet] };
        var chart = WorksheetCharts.FromSelection(book, sheet.Id, new(new(0, 1), new(4, 2)),
            WorksheetChartKind.Combo, "Two scales", firstColumnIsCategories: false) with
        {
            Formatting = new(ValueAxis: new(Minimum: -2000, Maximum: 2000))
                { SecondaryValueAxis = new(Minimum: -.5, Maximum: 1.5) }
        };
        Assert.All(chart.Series, s => Assert.Null(s.Categories));
        Assert.Equal(new WorksheetComboSeries(WorksheetChartKind.Column), chart.Series[0].Combo);
        Assert.Equal(new WorksheetComboSeries(WorksheetChartKind.Line, true), chart.Series[1].Combo);
        var scene = Draw(book, chart);
        double middle = scene.Plot.Top + scene.Plot.Height / 2;
        Assert.Equal(middle, scene.Bars[0].Top, 6);
        Assert.Equal(middle, scene.Bars[1].Bottom, 6);
        Assert.Equal(.25 * scene.Plot.Height, scene.Bars[0].Height, 6);
        Assert.Equal(scene.Plot.Bottom - .125 * scene.Plot.Height, scene.Dots[0].Y, 6);
    }

    [Fact]
    public void HiddenDatesGapsErrorsAndLogScaleExcludeOnlyTheAffectedPoints()
    {
        var (book, sheet, chart) = Fixture(dates: true);
        var cells = sheet.Cells.Remove(new(2, 2)).SetItem(new(3, 2), new Cell("=#N/A"));
        var filtered = book with { Sheets = [sheet with { Cells = cells, ManuallyHiddenRows = [4] }] };
        var gaps = Draw(filtered, chart);
        Assert.Equal(3, gaps.Bars.Count);
        Assert.Single(gaps.Dots);
        Assert.All(gaps.Bars, bar => Assert.True(bar.Left >= gaps.Plot.Left && bar.Right <= gaps.Plot.Right));
        var zero = Draw(filtered, chart with { Blanks = WorksheetChartBlankMode.Zero });
        Assert.Equal(2, zero.Dots.Count);
        Assert.Equal(zero.Plot.Bottom, zero.Dots[1].Y, 6);
        var log = Draw(filtered, chart with
        {
            Blanks = WorksheetChartBlankMode.Zero, IncludeHiddenRows = true,
            Formatting = chart.Formatting! with { SecondaryValueAxis = new("Log", .1, 1, LogarithmicBase: 10) }
        });
        Assert.Equal(4, log.Bars.Count);
        Assert.Equal(2, log.Dots.Count);
        Assert.Equal(log.Plot.Bottom - log.Plot.Height * Math.Log10(2.5), log.Dots[0].Y, 6);
    }

    [Fact]
    public void SidebarPreviewReservesRoomForTheFullPercentTickBelowTheAxisTitle()
    {
        var (book, sheet, chart) = Fixture();
        var cells = sheet.Cells.ToBuilder();
        for (int r = 1; r <= 4; r++)
            cells[new(r, 2)] = cells[new(r, 2)] with { Style = new(NumberFormat: CellNumberFormat.Percent) };
        var changed = book with { Sheets = [sheet with { Cells = cells.ToImmutable() }] };
        var scene = new Scene();
        var view = new WorkbookCalculation(changed).CalculateChart(sheet.Id, chart with
        {
            Title = "", Formatting = new() { SecondaryValueAxis = new("Margin", Maximum: 1) }
        });
        WorksheetChartGeometry.Draw(scene, view, 322, 198, CultureInfo.InvariantCulture);
        var top = scene.Text.Single(t => t.Value.Contains("100.00") && t.Value.Contains('%')).Bounds;
        var title = scene.Text.Single(t => t.Value == "Margin").Bounds;
        Assert.True(top.Top > title.Bottom);
        Assert.True(top.Left > scene.Plot.Right && top.Right < 322);
        Assert.True(top.Width >= 54);
    }

    [Fact]
    public void AutomaticScalesUseTheirOwnSourceFormatsAndSurviveMissingPrimaryValues()
    {
        var (book, sheet, chart) = Fixture();
        var cells = sheet.Cells.ToBuilder();
        for (int r = 1; r <= 4; r++)
            cells[new(r, 2)] = cells[new(r, 2)] with { Style = new(NumberFormat: CellNumberFormat.Percent) };
        chart = chart with { Formatting = null };
        var changed = book with { Sheets = [sheet with { Cells = cells.ToImmutable() }] };
        var auto = Draw(changed, chart);
        Assert.True(auto.Dots[2].Y < auto.Plot.Top + .3 * auto.Plot.Height);
        Assert.Contains(auto.Text, label => label.Value.Contains('%') && label.Bounds.Left > auto.Plot.Right);
        Assert.DoesNotContain(auto.Text, label => label.Value.Contains('%') && label.Bounds.Right < auto.Plot.Left);
        for (int r = 1; r <= 4; r++)
        {
            cells.Remove(new CellAddress(r, 1));
            cells.Remove(new CellAddress(r, 3));
        }
        var partial = Draw(book with { Sheets = [sheet with { Cells = cells.ToImmutable() }] }, chart);
        Assert.Empty(partial.Bars);
        Assert.NotEmpty(partial.Dots);
        Assert.DoesNotContain(partial.Text, label => label.Bounds.Right < partial.Plot.Left);
    }

    [Fact]
    public async Task LiveValuesFollowRenamesAndUseIndependentCachesWhenAnExternalSheetIsRemoved()
    {
        var (book, sheet, chart) = Fixture();
        var source = Worksheet.Create("Input") with { Cells = sheet.Cells };
        var ratio = chart.Series[1] with { Values = new("='Input'!$C$2:$C$5") };
        chart = chart with { Series = chart.Series.SetItem(1, ratio) };
        await using var session = ExcelSdk.FromDocument(book with { Sheets = [sheet with { Charts = [chart] }, source] });
        WorksheetChartProjection Read() => ExcelSdk.CalculateChart(session, sheet.Id, chart.Id);
        void Apply(DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision,
            Guid.NewGuid(), "live-combo", [edit]));
        Assert.Equal(.25, Read().Series[1].Values.Points[0].Value.Number);
        Apply(new SetCells(source.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new Cell("3000"))));
        Assert.Equal(.75, Read().Series[1].Values.Points[0].Value.Number);
        Apply(new RenameWorksheet(source.Id, "Input data"));
        Assert.Equal("='Input data'!$C$2:$C$5", Read().Chart.Series[1].Values.Formula);
        Apply(new DeleteWorksheet(source.Id));
        Assert.True(Read().Series[1].Values.UsesCache);
        Assert.False(Read().Series[0].Values.UsesCache);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Works);
        output.Position = 0;
        await using var copy = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("report.jwork"));
        var restored = ExcelSdk.CalculateChart(copy, sheet.Id, chart.Id);
        Assert.True(restored.HasWarnings);
        Assert.Equal(.75, restored.Series[1].Values.Points[0].Value.Number);
        Assert.Equal(ratio.Combo, restored.Chart.Series[1].Combo);
        Assert.Equal(Margin, restored.Chart.Formatting?.SecondaryValueAxis);
    }

    [Fact]
    public void InvalidGroupsOrScalesCannotBeAppliedAsAnotherChartType()
    {
        var (book, sheet, chart) = Fixture();
        Assert.Throws<ArgumentException>(() => WorksheetCharts.FromSelection(book, sheet.Id,
            new(new(0, 0), new(4, 1)), WorksheetChartKind.Combo, "Too few"));
        Assert.Throws<InvalidDataException>(() => Draw(book, chart with { Kind = WorksheetChartKind.Column }));
        Assert.Throws<InvalidDataException>(() => Draw(book, chart with
            { Series = [.. chart.Series.Select(s => s with { Combo = new(WorksheetChartKind.Column) })] }));
        Assert.Throws<InvalidDataException>(() => Draw(book, chart with
            { Series = [.. chart.Series.Select(s => s with { Combo = s.Combo! with { SecondaryAxis = true } })] }));
        Assert.Throws<InvalidDataException>(() => Draw(book, chart with
            { Series = chart.Series.SetItem(0, chart.Series[0] with { Combo = new(WorksheetChartKind.Scatter) }) }));
        Assert.Throws<InvalidDataException>(() => Draw(book, chart with
            { Formatting = chart.Formatting! with { SecondaryValueAxis = new(Minimum: -1, LogarithmicBase: 10) } }));
        Assert.Throws<InvalidDataException>(() => Draw(book, chart with
            { Series = chart.Series.SetItem(2, chart.Series[2] with { Formatting = new(LinearTrend: new()) }) }));
    }

    [Fact]
    public async Task PdfAndPngIncludeTheSecondarySeries()
    {
        var (book, _, _) = Fixture();
        var snapshot = new DocumentSnapshot(0, book);
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Charts");
        var content = await DocumentOutput.ReadPdfTextAsync(pdf.Bytes.ToImmutableArray(), 1);
        Assert.Contains("Revenue", content);
        Assert.Contains("Margin", content);
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, png, new(1, 72));
        using var image = SKBitmap.Decode(png.ToArray());
        int green = 0;
        for (int y = 120; y < image.Height; y++)
        for (int x = 36; x < image.Width - 36; x++)
        {
            var pixel = image.GetPixel(x, y);
            if (pixel.Green - pixel.Red > 60 && pixel.Green - pixel.Blue > 15) green++;
        }
        Assert.True(green > 100, $"Only {green} green series pixels.");
    }

    private static Scene Draw(WorkbookDocument book, WorksheetChart chart)
    {
        var scene = new Scene();
        var view = new WorkbookCalculation(book).CalculateChart(book.Sheets[0].Id, chart with { ShowLegend = false });
        WorksheetChartGeometry.Draw(scene, view, 600, 360, CultureInfo.InvariantCulture);
        Assert.Equal(0, scene.Clips);
        return scene;
    }

    private sealed class Scene : IWorksheetChartDrawing
    {
        internal int Clips;
        internal ChartRect Plot;
        internal readonly List<ChartPoint> Dots = [];
        internal readonly List<ChartRect> Bars = [];
        internal readonly List<ChartPoint[]> Areas = [];
        internal readonly List<(string Value, ChartRect Bounds)> Text = [];
        public void PushClip(ChartRect bounds) { if (++Clips == 2) Plot = bounds; }
        public void PopClip() => Clips--;
        public void DrawRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds) => Bars.Add(bounds);
        public void DrawLine(ChartPen pen, ChartPoint first, ChartPoint last) { }
        public void DrawRoundedRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds, double x, double y) { }
        public void DrawEllipse(ChartBrush brush, ChartPen? pen, ChartPoint center, double x, double y) => Dots.Add(center);
        public void DrawPolygon(IList<ChartPoint> points, ChartBrush fill) => Areas.Add(points.ToArray());
        public void DrawText(string value, ChartRect bounds, double size, ChartBrush brush, bool bold, WorksheetChartTextAlignment alignment) =>
            Text.Add((value, bounds));
    }

    private static string? Val(XElement element, string name) => (string?)element.Element(C + name)?.Attribute("val");

    private static (WorkbookDocument Book, Worksheet Sheet, WorksheetChart Chart) Fixture(bool dates = false)
    {
        string[,] source = { { "Quarter", "Sales", "Ratio", "Plan" }, { "Q1", "1000", "=B2/4000", "950" },
            { "Q2", "1500", "0.5", "1300" }, { "Q3", "1200", "0.75", "1250" }, { "Q4", "1800", "0.4", "1700" } };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < source.GetLength(0); row++)
        for (int col = 0; col < source.GetLength(1); col++)
            cells.Add(new(row, col), dates && row > 0 && col == 0
                ? new Cell((45000 + row * 30).ToString(CultureInfo.InvariantCulture), Style: new(NumberFormat: CellNumberFormat.Date))
                : new Cell(source[row, col]));
        var sheet = Worksheet.Create("Metrics") with { Cells = cells.ToImmutable() };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var chart = WorksheetCharts.FromSelection(book, sheet.Id, new(new(0, 0), new(4, 3)), WorksheetChartKind.Combo, "Overview");
        chart = chart with
        {
            Anchor = new(new(new CellAddress(6, 0))),
            Series = [chart.Series[0], chart.Series[1] with
            {
                Combo = new(WorksheetChartKind.Line, true), Formatting = new("#117B55")
            }, chart.Series[2] with { Combo = new(WorksheetChartKind.Area) }],
            Formatting = new(ValueAxis: new("Revenue", 0, 2000, 500)) { SecondaryValueAxis = Margin }
        };
        sheet = sheet with { Charts = [chart] };
        return (book with { Sheets = [sheet] }, sheet, chart);
    }
}
