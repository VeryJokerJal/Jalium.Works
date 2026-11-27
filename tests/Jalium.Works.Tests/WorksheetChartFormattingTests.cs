using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetChartFormattingTests
{
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";

    [Theory]
    [InlineData(WorksheetChartKind.Column)]
    [InlineData(WorksheetChartKind.Bar)]
    [InlineData(WorksheetChartKind.Line)]
    [InlineData(WorksheetChartKind.Area)]
    [InlineData(WorksheetChartKind.Scatter)]
    public async Task WritesAndReadsNativeAxesLabelsColorsAndAnalysis(WorksheetChartKind kind)
    {
        var sheet = Worksheet.Create("Chart inputs");
        var chart = Create(kind, [3, -8, 19, 23]);
        var style = new WorksheetChartFormatting(
            new WorksheetChartAxis("Periods", Reversed: true, MajorGridlines: true, ShowTickLabels: false),
            new WorksheetChartAxis("Margin", -20, 40, 10, 2, Reversed: true, MajorGridlines: false, MinorGridlines: true,
                NumberFormat: "0.0", LinkNumberFormat: false),
            new WorksheetChartDataLabels(ShowCategory: true, NumberFormat: "#,##0.00", LinkNumberFormat: false),
            WorksheetChartLegendPosition.Right, "Margin compared across four periods");
        var perSeries = new WorksheetChartSeriesFormatting("#345977",
            kind == WorksheetChartKind.Area ? null : new WorksheetChartLinearTrend("Linear fit"),
            new WorksheetChartErrorBars(WorksheetChartErrorKind.Fixed, 3, WorksheetChartErrorDirection.Plus, EndCaps: false));
        await using var input = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet with { Charts = [chart] }]));
        ExcelSdk.SetChartFormatting(input, sheet.Id, chart.Id, style);
        ExcelSdk.SetChartSeriesFormatting(input, sheet.Id, chart.Id, chart.Series[0].Id, perSeries);
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var bytes = new MemoryStream();
            await input.SaveCopyAsync(bytes, format);
            if (format == Format.Xlsx)
            {
                using var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(native).Select(issue => issue.Description));
                bytes.Position = 0;
                using var zip = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true);
                using var xml = zip.GetEntry("xl/charts/chart1.xml")!.Open();
                var nativeChart = XDocument.Load(xml);
                Assert.Contains(nativeChart.Descendants(C + "majorUnit"), item => (string?)item.Attribute("val") == "10");
                Assert.Contains(nativeChart.Descendants(C + "numFmt"), item => (string?)item.Attribute("formatCode") == "#,##0.00" &&
                    (string?)item.Attribute("sourceLinked") == "0");
                Assert.Equal("plus", (string?)Assert.Single(nativeChart.Descendants(C + "errBarType")).Attribute("val"));
            }
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Chart" + DocumentStore.Extension(format)));
            var actual = Assert.Single(Assert.Single(ExcelSdk.GetDocument(reopened).Sheets).Charts);
            Assert.Equal(chart.Id, actual.Id);
            Assert.Equal(style, actual.Formatting);
            Assert.Equal(perSeries, Assert.Single(actual.Series).Formatting);
            Assert.Equal(chart.Series[0].Values.Cache.ToArray(), actual.Series[0].Values.Cache.ToArray());
            Assert.DoesNotContain(reopened.Compatibility, issue => issue.Code == "XLS-CHART-DESIGN");
        }
        Assert.True(input.Undo());
        Assert.Null(Assert.Single(ExcelSdk.GetDocument(input).Sheets[0].Charts[0].Series).Formatting);
    }

    [Fact]
    public void AppliesSourceNumberFormatsAndMixedSignsInSharedChartScene()
    {
        var series = new WorksheetChartSeries(Guid.NewGuid(), "Performance", new("=A1:A3"))
        {
            Formatting = new("#446A52", new WorksheetChartLinearTrend(),
                new WorksheetChartErrorBars(WorksheetChartErrorKind.Fixed, .1))
        };
        var chart = new WorksheetChart(Guid.NewGuid(), "Comparison", WorksheetChartKind.Column, new(new(Address("C1"))), [series])
        {
            Formatting = new(ValueAxis: new WorksheetChartAxis("Value", -1, 4, 1, .25, MajorGridlines: false, MinorGridlines: true,
                    NumberFormat: "0.0", LinkNumberFormat: false),
                DataLabels: new WorksheetChartDataLabels(), LegendPosition: WorksheetChartLegendPosition.Left)
        };
        var sheet = Worksheet.Create("Data") with
        {
            Charts = [chart],
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(Address("A1"), new(".25", Style: new(NumberFormat: CellNumberFormat.Percent)))
                .Add(Address("A2"), new("3.5", Style: new(NumberFormat: CellNumberFormat.Decimal)))
                .Add(Address("A3"), new("-.10", Style: new(NumberFormat: CellNumberFormat.Decimal)))
        };
        var scene = Render(sheet, chart);
        Assert.Contains("25.00%", scene.Text);
        Assert.Contains("3.50", scene.Text);
        Assert.Contains("-0.10", scene.Text);
        Assert.Contains("-1.0", scene.Text);
        Assert.Contains("4.0", scene.Text);
        Assert.Contains(scene.Lines, line => line.Pen.Thickness == .7);
        Assert.DoesNotContain(scene.Lines, line => line.Pen.Thickness == 1 && line.Pen.Brush.Paint == WorksheetChartPaint.Rule);
        Assert.Contains(scene.Lines, line => line.Pen.Thickness == 1.3 && line.Pen.Brush.CustomColor == "#446A52");
        Assert.Contains(scene.Lines, line => line.Pen.Thickness == 1.65);
        Assert.Equal(3, scene.Shapes.Count);
        Assert.True(scene.Shapes[2].Y > scene.Shapes[1].Y);
    }

    [Fact]
    public void LogAxesUsePowersAndLeaveNonPositiveSamplesOutOfThePlot()
    {
        var chart = Create(WorksheetChartKind.Line, [-10, 1, 10, 100, 1000]) with
        {
            Formatting = new(ValueAxis: new WorksheetChartAxis(Minimum: 1, Maximum: 1000, LogarithmicBase: 10,
                MinorGridlines: true, NumberFormat: "0", LinkNumberFormat: false),
                DataLabels: new WorksheetChartDataLabels())
        };
        var sheet = Worksheet.Create("Data") with { Charts = [chart] };
        var scene = Render(sheet, chart);
        foreach (var value in new[] { "1", "10", "100", "1000" }) Assert.Contains(value, scene.Text);
        Assert.DoesNotContain("-10", scene.Text);
        var rules = scene.Lines.Where(line => line.Pen.Thickness == 1 && line.Pen.Brush.Paint == WorksheetChartPaint.Rule).ToArray();
        Assert.Equal(4, rules.Length);
        Assert.InRange(Math.Abs((rules[0].Start.Y - rules[1].Start.Y) - (rules[1].Start.Y - rules[2].Start.Y)), 0, .000001);
        Assert.All(scene.Lines, line =>
        {
            Assert.True(double.IsFinite(line.Start.X)); Assert.True(double.IsFinite(line.Start.Y));
            Assert.True(double.IsFinite(line.End.X)); Assert.True(double.IsFinite(line.End.Y));
        });
    }

    [Theory]
    [InlineData(WorksheetChartErrorKind.Percentage, 18)]
    [InlineData(WorksheetChartErrorKind.StandardDeviation, 1.5)]
    public async Task DateUnitsAndAdditionalErrorKindsRemainNative(WorksheetChartErrorKind mode, double amount)
    {
        var source = Create(WorksheetChartKind.Line, [100, 120, 160]);
        var series = source.Series[0] with
        {
            Categories = new WorksheetChartSource(null) { Cache = [FormulaValue.Numeric(45658), FormulaValue.Numeric(45662), FormulaValue.Numeric(45666)], FormatCode = "yyyy-mm-dd" },
            Formatting = new(ErrorBars: new WorksheetChartErrorBars(mode, amount, WorksheetChartErrorDirection.Minus))
        };
        var chart = source with
        {
            DateAxis = true, Series = [series],
            Formatting = new(CategoryAxis: new WorksheetChartAxis("Date", 45658, 45666, 4, 1,
                MajorGridlines: true, MinorGridlines: true, NumberFormat: "yyyy-mm-dd", LinkNumberFormat: true))
        };
        var sheet = Worksheet.Create("Dates") with { Charts = [chart] };
        await using var original = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        using var bytes = new MemoryStream();
        await original.SaveCopyAsync(bytes, Format.Xlsx);
        using (var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false))
            Assert.Empty(new OpenXmlValidator().Validate(native).Select(issue => issue.Description));
        bytes.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Dates.xlsx"));
        var result = Assert.Single(Assert.Single(ExcelSdk.GetDocument(restored).Sheets).Charts);
        Assert.True(result.DateAxis);
        Assert.Equal(chart.Formatting, result.Formatting);
        Assert.Equal(series.Formatting, Assert.Single(result.Series).Formatting);
        var scene = Render(sheet, chart);
        Assert.Contains("2025-01-01", scene.Text);
        Assert.Contains(scene.Lines, line => line.Pen.Thickness == 1.3);
    }

    private static WorksheetChart Create(WorksheetChartKind kind, double[] samples)
    {
        bool scatter = kind == WorksheetChartKind.Scatter;
        var xs = Enumerable.Range(1, samples.Length).Select(index => scatter ? FormulaValue.Numeric(index) : FormulaValue.String("Period " + index));
        var data = new WorksheetChartSource(null) { Cache = samples.Select(FormulaValue.Numeric).ToImmutableArray() };
        var category = new WorksheetChartSource(null, scatter ? WorksheetChartDataKind.Numbers : WorksheetChartDataKind.Labels) { Cache = [.. xs] };
        return new(Guid.NewGuid(), "Progress", kind, new(new(Address("C1"))), [new(Guid.NewGuid(), "Delta", data, category)]);
    }

    private static RecordingScene Render(Worksheet sheet, WorksheetChart chart)
    {
        var evaluation = new WorkbookCalculation(new(Guid.NewGuid(), [sheet]));
        var view = new RecordingScene();
        WorksheetChartGeometry.Draw(view, evaluation.CalculateChart(sheet.Id, chart), 560, 320, CultureInfo.GetCultureInfo("en-US"));
        return view;
    }

    private static CellAddress Address(string label) => CellAddress.TryParse(label, out var address) ? address : throw new ArgumentException(label);

    private sealed class RecordingScene : IWorksheetChartDrawing
    {
        public List<string> Text { get; } = [];
        public List<ChartRect> Shapes { get; } = [];
        public List<(ChartPen Pen, ChartPoint Start, ChartPoint End)> Lines { get; } = [];
        public void PushClip(ChartRect bounds) { }
        public void PopClip() { }
        public void DrawLine(ChartPen pen, ChartPoint first, ChartPoint last) => Lines.Add((pen, first, last));
        public void DrawRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds) => Shapes.Add(bounds);
        public void DrawRoundedRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds, double radiusX, double radiusY) { }
        public void DrawEllipse(ChartBrush brush, ChartPen? pen, ChartPoint center, double radiusX, double radiusY) { }
        public void DrawPolygon(IList<ChartPoint> points, ChartBrush fill) { }
        public void DrawText(string text, ChartRect bounds, double size, ChartBrush brush, bool bold, WorksheetChartTextAlignment alignment) => Text.Add(text);
    }
}
