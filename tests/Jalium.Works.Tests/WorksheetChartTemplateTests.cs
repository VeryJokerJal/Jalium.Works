using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetChartTemplateTests
{
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";

    [Theory]
    [InlineData(WorksheetChartKind.Line, false)]
    [InlineData(WorksheetChartKind.Column, true)]
    [InlineData(WorksheetChartKind.Bar, false)]
    [InlineData(WorksheetChartKind.Area, true)]
    [InlineData(WorksheetChartKind.Combo, false)]
    public async Task NativeDataTableUsesIndependentFlagsAndSurvivesReopening(WorksheetChartKind kind, bool keys)
    {
        var (book, sheet, chart) = Fixture(kind);
        await using var session = ExcelSdk.FromDocument(book);
        var table = new WorksheetChartDataTable(keys, !keys, keys, !keys);
        ExcelSdk.SetChartDataTable(session, sheet.Id, chart.Id, table);
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, Format.Xlsx);
        using (var xlsx = SpreadsheetDocument.Open(new MemoryStream(file.ToArray()), false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(xlsx).Select(e => e.Description));
            var part = Assert.Single(Assert.Single(xlsx.WorkbookPart!.WorksheetParts).DrawingsPart!.ChartParts);
            using var stream = part.GetStream();
            var xml = Assert.Single(XElement.Load(stream).Descendants(C + "dTable"));
            Assert.Equal(new[] { "showHorzBorder", "showVertBorder", "showOutline", "showKeys" },
                xml.Elements().Select(e => e.Name.LocalName));
            Assert.Equal(new[] { !keys, keys, !keys, keys }, xml.Elements().Select(e => (string?)e.Attribute("val") == "1"));
        }
        file.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(file, new WorksOpenOptions("table.xlsx"));
        Assert.DoesNotContain(restored.Compatibility, n => n.Code.StartsWith("XLS-CHART", StringComparison.Ordinal));
        var view = ExcelSdk.CalculateChart(restored, sheet.Id, chart.Id);
        Assert.Equal(table, view.Chart.Formatting?.DataTable);
        Assert.Equal("Jan", view.GetDataTable().Category(0));
        Assert.Equal("Ratio", view.GetDataTable().SeriesName(1));
        ExcelSdk.SetChartDataTable(restored, sheet.Id, chart.Id, null);
        Assert.Null(ExcelSdk.CalculateChart(restored, sheet.Id, chart.Id).Chart.Formatting?.DataTable);
        Assert.True(restored.Undo());
        Assert.Equal(table, ExcelSdk.CalculateChart(restored, sheet.Id, chart.Id).Chart.Formatting?.DataTable);
    }

    [Fact]
    public void TableTracksVisibilityReversalErrorGapsAndPerPointNumberFormats()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Combo);
        var cells = sheet.Cells.Remove(new(2, 1))
            .SetItem(new(3, 2), new Cell("=#N/A"))
            .SetItem(new(1, 1), new Cell("-42", Style: new CellStyle { NumberFormatCode = "0.0;[Red](0.0)" }));
        var filtered = book with { Sheets = [sheet with { Cells = cells, ManuallyHiddenRows = [4] }] };
        var calc = new WorkbookCalculation(filtered);
        var table = calc.CalculateChart(sheet.Id, chart).GetDataTable(CultureInfo.InvariantCulture);
        Assert.Equal(new[] { 0, 1, 2 }, table.PointIndices);
        Assert.Equal("(42.0)", table.Value(0, 0));
        Assert.Equal("25.0%", table.Value(1, 0));
        Assert.Equal("", table.Value(0, 1));
        Assert.Equal("#N/A", table.Value(1, 2));
        var reversed = chart with { IncludeHiddenRows = true, Blanks = WorksheetChartBlankMode.Zero,
            Formatting = new(CategoryAxis: new(Reversed: true)) { DataTable = new() } };
        var all = calc.CalculateChart(sheet.Id, reversed).GetDataTable(CultureInfo.InvariantCulture);
        Assert.Equal(new[] { 3, 2, 1, 0 }, all.PointIndices);
        Assert.Equal("Apr", all.Category(0));
        Assert.Equal("0", all.Value(0, 2));
        Assert.Equal("#N/A", all.Value(1, 1));
    }

    [Fact]
    public async Task TemplateContainsNoWorkbookDataAndKeepsTargetReferencesAndAccessibility()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Combo);
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetChartPalette(session, sheet.Id, chart.Id, WorksheetChartPalette.Orchid);
        ExcelSdk.SetChartDataTable(session, sheet.Id, chart.Id, new(Outline: false));
        var template = ExcelSdk.CaptureChartTemplate(session, sheet.Id, chart.Id);
        byte[] bytes = template.ToCrtx();
        using (var package = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
        {
            Assert.Equal(3, package.Entries.Count);
            using var stream = package.GetEntry("chart/chart.xml")!.Open();
            var xml = XElement.Load(stream);
            Assert.Empty(xml.Descendants(C + "f"));
            Assert.Empty(xml.Descendants(C + "pt"));
            Assert.Empty(xml.Descendants(C + "tx"));
            Assert.DoesNotContain(sheet.Name, xml.ToString());
            Assert.DoesNotContain("Confidential", xml.ToString());
            Assert.DoesNotContain("Ratio", xml.ToString());
            Assert.DoesNotContain(chart.Id.ToString(), xml.ToString());
            Assert.Equal(2, xml.Descendants(C + "ser").Count());
        }
        var restored = WorksheetChartTemplate.FromCrtx(bytes);
        Assert.False(restored.HasUnsupportedStyles);
        var (other, target, original) = Fixture(WorksheetChartKind.Column, "Expenses");
        await using var destination = ExcelSdk.FromDocument(other);
        var revision = destination.GetSnapshot().Revision;
        ExcelSdk.ApplyChartTemplate(destination, target.Id, original.Id, restored, revision);
        WorksheetChart Read() => ExcelSdk.CalculateChart(destination, target.Id, original.Id).Chart;
        var changed = Read();
        Assert.Equal(original.Id, changed.Id);
        Assert.Equal(original.Title, changed.Title);
        Assert.Equal(original.Anchor, changed.Anchor);
        Assert.Equal(original.Formatting?.Description, changed.Formatting?.Description);
        Assert.Equal(original.Formatting?.ValueAxis?.Title, changed.Formatting?.ValueAxis?.Title);
        Assert.Equal(original.Series.Select(s => s.Id), changed.Series.Select(s => s.Id));
        Assert.Equal(original.Series.Select(s => s.Values), changed.Series.Select(s => s.Values));
        Assert.Equal(WorksheetChartKind.Combo, changed.Kind);
        Assert.True(changed.Series[1].Combo?.SecondaryAxis);
        Assert.Equal("#6949BA", changed.Series[0].Formatting?.Color);
        Assert.Equal(new WorksheetChartDataTable(Outline: false), changed.Formatting?.DataTable);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.ApplyChartTemplate(destination, target.Id, original.Id, restored, revision)).Diagnostic.Code);
        Assert.True(destination.Undo());
        Assert.Equal(original, Read());
        Assert.True(destination.Redo());
        Assert.Equal(changed, Read());
    }

    [Fact]
    public void ExternalTemplateDropsBindingsAndCachesButKeepsItsStyleAndReportsExtraParts()
    {
        var (_, _, source) = Fixture(WorksheetChartKind.Line);
        var (_, _, target) = Fixture(WorksheetChartKind.Column, "Target");
        var design = WorksheetChartPalettes.Apply(source, WorksheetChartPalette.Jade);
        using var file = new MemoryStream();
        file.Write(WorksheetChartTemplate.Capture(design).ToCrtx());
        using (var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry("chart/chart.xml")!;
            XElement xml;
            using (var input = entry.Open()) xml = XElement.Load(input);
            foreach (var value in xml.Descendants(C + "val"))
                value.ReplaceNodes(new XElement(C + "numRef", new XElement(C + "f", "'External Data'!$D$1:$D$3"),
                    new XElement(C + "numCache", new XElement(C + "ptCount", new XAttribute("val", 1)),
                        new XElement(C + "pt", new XAttribute("idx", 0), new XElement(C + "v", "98231")))));
            using (var stream = entry.Open())
            {
                stream.SetLength(0);
                xml.Save(stream);
            }
            using var theme = zip.CreateEntry("chart/theme/themeOverride1.xml").Open();
            new XElement("themeOverride").Save(theme);
        }
        var template = WorksheetChartTemplate.FromCrtx(file.ToArray());
        var applied = template.ApplyTo(target);
        Assert.True(template.HasUnsupportedStyles);
        Assert.Equal(WorksheetChartKind.Line, applied.Kind);
        Assert.Equal("#14634F", applied.Series[0].Formatting?.Color);
        Assert.Same(target.Series[0].Values, applied.Series[0].Values);
        Assert.Empty(applied.Series[0].Values.Cache);
        Assert.DoesNotContain("External Data", applied.Series[0].Values.Formula!);
    }

    [Fact]
    public void TemplateRejectsWrongContainersAndIncompatibleSeriesBeforeMutation()
    {
        var (_, _, chart) = Fixture(WorksheetChartKind.Combo);
        var template = WorksheetChartTemplate.Capture(chart);
        var one = chart with { Kind = WorksheetChartKind.Line, Series = [chart.Series[0] with { Combo = null }] };
        Assert.Throws<ArgumentException>(() => template.ApplyTo(one));
        Assert.Throws<InvalidDataException>(() => WorksheetChartTemplate.FromCrtx(Encoding.UTF8.GetBytes("bad data")));
        Assert.Throws<InvalidDataException>(() => WorksheetChartTemplate.FromCrtx(new byte[WorksheetChartTemplate.MaximumBytes + 1]));
        Assert.Throws<OperationCanceledException>(() => template.ToCrtx(new CancellationToken(true)));
        var pie = one with { Kind = WorksheetChartKind.Pie, Formatting = null };
        Assert.Throws<InvalidOperationException>(() =>
            new WorksheetChartProjection(pie, [], WorkbookDateSystem.Excel1900).GetDataTable());
        Assert.Throws<ArgumentException>(() => WorksheetChartTemplate.Capture(pie with { Formatting = new() { DataTable = new() } }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeometryAlignsHeadersWithColumnsAndKeepsValuesIndependentOfExplicitLabelFormats(bool reversed)
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Column);
        chart = chart with
        {
            ShowLegend = false,
            Formatting = new(CategoryAxis: new(Reversed: reversed),
                DataLabels: new(NumberFormat: "0.000", LinkNumberFormat: false)) { DataTable = new() }
        };
        var projection = new WorkbookCalculation(book).CalculateChart(sheet.Id, chart);
        var scene = new TableScene();
        WorksheetChartGeometry.Draw(scene, projection, 640, 380, CultureInfo.InvariantCulture);
        var jan = Assert.Single(scene.Text, t => t.Value == "Jan");
        var apr = Assert.Single(scene.Text, t => t.Value == "Apr");
        Assert.True(reversed ? jan.Box.X > apr.Box.X : jan.Box.X < apr.Box.X);
        Assert.Equal(8, scene.Bars.Count);
        Assert.Equal((scene.Bars[0].Left + scene.Bars[4].Right + 1) / 2, jan.Box.X + jan.Box.Width / 2, 6);
        Assert.True(jan.Box.Top > scene.Plot.Bottom);
        Assert.Contains(scene.Text, t => t.Value == "0.250" && t.Box.Top < scene.Plot.Bottom);
        Assert.Contains(scene.Text, t => t.Value == "25.0%" && t.Box.Top > jan.Box.Bottom);
        Assert.Equal(2, scene.Keys);
        Assert.Equal(10, scene.Grid.Count);
        Assert.All(scene.Grid, edge => Assert.True(edge.A.Y >= scene.Plot.Bottom && edge.B.Y <= 380));

        var simplified = new TableScene();
        WorksheetChartGeometry.Draw(simplified, projection with { Chart = chart with { Formatting = chart.Formatting with
            { DataTable = new(false, false, false, false) } } }, 640, 380, CultureInfo.InvariantCulture);
        Assert.Equal(0, simplified.Keys);
        Assert.Empty(simplified.Grid);
        Assert.Equal(scene.Text.Select(t => t.Value), simplified.Text.Select(t => t.Value));
    }

    [Fact]
    public void FiveMonthSidebarPreservesTheDisplayedPercentages()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Combo);
        var cells = sheet.Cells.ToBuilder();
        string[] rates = ["0.34", "0.42", "0.56", "0.48", "0.62"];
        for (int i = 0; i < rates.Length; i++)
        {
            cells[new(i + 1, 0)] = new Cell($"M{i + 1}");
            cells[new(i + 1, 1)] = new Cell("2300");
            cells[new(i + 1, 2)] = new Cell(rates[i], Style: new(NumberFormat: CellNumberFormat.Percent));
        }
        cells[new(0, 1)] = new Cell("营业收入");
        cells[new(0, 2)] = new Cell("毛利率");
        book = book with { Sheets = [sheet with { Cells = cells.ToImmutable() }] };
        chart = WorksheetCharts.FromSelection(book, sheet.Id, new(new(0, 0), new(5, 2)), chart.Kind, "") with
        {
            Formatting = new() { SecondaryValueAxis = new("毛利率", Maximum: 1), DataTable = new(VerticalBorders: false) }
        };
        var view = new WorkbookCalculation(book).CalculateChart(sheet.Id, chart);
        var scene = new TableScene();
        WorksheetChartGeometry.Draw(scene, view, 310, 228, CultureInfo.InvariantCulture);
        Assert.DoesNotContain(scene.Text, t => t.Value == "###");
        var table = view.GetDataTable(CultureInfo.InvariantCulture);
        for (int i = 0; i < 5; i++)
            Assert.Contains(scene.Text, t => t.Value == table.Value(1, i) && t.Box.Top > scene.Plot.Bottom);
    }

    [Fact]
    public void CompactChartsReportDensityAndExposeEveryValueWithoutCroppingOrDuplicatingRows()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Column);
        chart = chart with { Formatting = new() { DataTable = new() } };
        var projection = new WorkbookCalculation(book).CalculateChart(sheet.Id, chart);
        var scene = new TableScene();
        WorksheetChartGeometry.Draw(scene, projection, 150, 128);
        Assert.Contains(scene.Text, t => t.Value.Contains("2 个系列 × 4 个类别"));
        Assert.Empty(scene.Grid);
        Assert.Equal("40.0%", projection.GetDataTable(CultureInfo.InvariantCulture).Value(1, 3));
    }

    private sealed class TableScene : IWorksheetChartDrawing
    {
        private int _depth;
        public ChartRect Plot;
        public int Keys;
        public List<ChartRect> Bars { get; } = [];
        public List<(ChartPoint A, ChartPoint B)> Grid { get; } = [];
        public List<(string Value, ChartRect Box)> Text { get; } = [];
        public void PushClip(ChartRect bounds) { if (++_depth == 2) Plot = bounds; }
        public void PopClip() => _depth--;
        public void DrawLine(ChartPen pen, ChartPoint first, ChartPoint last)
        {
            if (pen.Thickness == .8 && pen.Brush.Paint == WorksheetChartPaint.Rule) Grid.Add((first, last));
        }
        public void DrawRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds)
        {
            if (_depth == 2) Bars.Add(bounds);
        }
        public void DrawRoundedRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds, double x, double y) => Keys++;
        public void DrawEllipse(ChartBrush brush, ChartPen? pen, ChartPoint center, double x, double y) { }
        public void DrawPolygon(IList<ChartPoint> points, ChartBrush fill) { }
        public void DrawText(string value, ChartRect bounds, double size, ChartBrush brush, bool bold, WorksheetChartTextAlignment alignment) =>
            Text.Add((value, bounds));
    }

    [Fact]
    public async Task ChartDataAndLabelCodesSurviveXlsxAndRenderToPdf()
    {
        var (book, sheet, chart) = Fixture(WorksheetChartKind.Column);
        chart = chart with { Formatting = chart.Formatting! with { DataTable = new(), DataLabels = new() } };
        await using var session = ExcelSdk.FromDocument(book with { Sheets = [sheet with { Charts = [chart] }] });
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, Format.Xlsx);
        file.Position = 0;
        await using var copy = await ExcelSdk.OpenAsync(file, new WorksOpenOptions("labels.xlsx"));
        var view = ExcelSdk.CalculateChart(copy, sheet.Id, chart.Id);
        Assert.Equal("25.0%", view.GetDataTable(CultureInfo.InvariantCulture).Value(1, 0));
        var pdf = await DocumentOutput.RenderPdfAsync(copy.GetSnapshot(), "Chart tables");
        var text = await DocumentOutput.ReadPdfTextAsync(pdf.Bytes.ToImmutableArray(), 1);
        Assert.Contains("Confidential", text);
        Assert.Contains("25.0%", text);
    }

    private static (WorkbookDocument Book, Worksheet Sheet, WorksheetChart Chart) Fixture(WorksheetChartKind kind,
        string name = "Confidential")
    {
        string[,] data =
        {
            { "Period", "Revenue", "Ratio" }, { "Jan", "60", "0.25" }, { "Feb", "75", "0.2" },
            { "Mar", "120", "0.35" }, { "Apr", "100", "0.4" }
        };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int r = 0; r < data.GetLength(0); r++)
        for (int c = 0; c < data.GetLength(1); c++)
            cells.Add(new(r, c), new Cell(data[r, c], Style: r > 0 && c == 2 ? new CellStyle { NumberFormatCode = "0.0%" } : null));
        var sheet = Worksheet.Create(name) with { Cells = cells.ToImmutable() };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var chart = WorksheetCharts.FromSelection(book, sheet.Id, new(new(0, 0), new(4, 2)), kind, name + " report") with
        {
            Anchor = new(new(new CellAddress(6, 0))),
            Formatting = new(ValueAxis: new(name + " axis"), Description: name + " description")
        };
        sheet = sheet with { Charts = [chart] };
        return (book with { Sheets = [sheet] }, sheet, chart);
    }
}
