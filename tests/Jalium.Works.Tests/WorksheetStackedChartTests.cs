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
using Format = Jalium.Works.Engine.DocumentFormat;
using Kind = Jalium.Works.Engine.WorksheetChartKind;
using Mode = Jalium.Works.Engine.WorksheetChartGrouping;

namespace Jalium.Works.Tests;

public sealed class WorksheetStackedChartTests
{
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";

    [Theory]
    [InlineData(Kind.Column, Mode.Stacked)]
    [InlineData(Kind.Column, Mode.PercentStacked)]
    [InlineData(Kind.Bar, Mode.Stacked)]
    [InlineData(Kind.Bar, Mode.PercentStacked)]
    [InlineData(Kind.Line, Mode.Stacked)]
    [InlineData(Kind.Line, Mode.PercentStacked)]
    [InlineData(Kind.Area, Mode.Stacked)]
    [InlineData(Kind.Area, Mode.PercentStacked)]
    public async Task NativeChartUsesGroupingNotRewrittenCellValues(Kind kind, Mode grouping)
    {
        var (book, sheet, chart) = Fixture(kind);
        await using var session = ExcelSdk.FromDocument(book);
        var revision = session.GetSnapshot().Revision;
        ExcelSdk.SetChartGrouping(session, sheet.Id, chart.Id, grouping, revision);
        Assert.Equal(revision + 1, session.GetSnapshot().Revision);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.SetChartGrouping(session, sheet.Id, chart.Id, Mode.Standard, revision)).Diagnostic.Code);
        Assert.True(session.Undo());
        Assert.Equal(chart, ExcelSdk.GetDocument(session).Sheets[0].Charts.Single());
        Assert.True(session.Redo());
        var pasted = ExcelSdk.CopyChart(session, sheet.Id, chart.Id).Chart;
        Assert.Equal(grouping, pasted.Grouping);
        Assert.Equal(60d, pasted.Series[0].Values[0]);
        Assert.False(pasted.HasSameData(pasted with { Grouping = Mode.Standard }));
        var template = WorksheetChartTemplate.FromCrtx(ExcelSdk.CaptureChartTemplate(session, sheet.Id, chart.Id).ToCrtx());
        Assert.Equal(grouping, template.Grouping);
        Assert.Equal(grouping, template.ApplyTo(chart).Grouping);
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, Format.Xlsx);
        using (var package = SpreadsheetDocument.Open(new MemoryStream(file.ToArray()), false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(package).Select(issue => issue.Description));
            var part = Assert.Single(package.WorkbookPart!.WorksheetParts.Single().DrawingsPart!.ChartParts);
            using var stream = part.GetStream();
            var xml = XElement.Load(stream);
            Assert.Equal(grouping == Mode.Stacked ? "stacked" : "percentStacked",
                (string?)Assert.Single(xml.Descendants(C + "grouping")).Attribute("val"));
            if (kind is Kind.Bar or Kind.Column)
                Assert.Equal("100", (string?)Assert.Single(xml.Descendants(C + "overlap")).Attribute("val"));
            else Assert.Empty(xml.Descendants(C + "overlap"));
            if (grouping == Mode.PercentStacked)
                Assert.Equal("0%", (string?)xml.Descendants(C + "valAx").Single().Element(C + "numFmt")!.Attribute("formatCode"));
            Assert.Equal("60", xml.Descendants(C + "numCache").First().Descendants(C + "v").First().Value);
        }
        file.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(file, new WorksOpenOptions("sales.xlsx"));
        Assert.DoesNotContain(restored.Compatibility, n => n.Code.StartsWith("XLS-CHART", StringComparison.Ordinal));
        var view = ExcelSdk.CalculateChart(restored, sheet.Id, chart.Id);
        Assert.Equal(grouping, view.Chart.Grouping);
        Assert.Null(view.Chart.Formatting?.ValueAxis?.NumberFormat);
        Assert.Equal(chart.Series[0].Id, view.Chart.Series[0].Id);
        Assert.Equal(chart.Series[0].Values.Formula, view.Chart.Series[0].Values.Formula);
        Assert.Equal(60d, view.GetStackedPoints(0)[0]!.Value.Value);
        Assert.Equal(grouping == Mode.Stacked ? 100d : 1d, view.GetStackedPoints(2)[0]!.Value.End, 9);
        Assert.Equal("30", view.GetDataTable(CultureInfo.InvariantCulture).Value(1, 0));
        restored.ApplyCommands(new(restored.DocumentId, restored.GetSnapshot().Revision, Guid.NewGuid(), "sales",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new Cell("120")))]));
        var updated = ExcelSdk.CalculateChart(restored, sheet.Id, chart.Id);
        Assert.Equal(60d, updated.GetStackedPoints(1)[0]!.Value.Value);
        Assert.Equal(grouping == Mode.Stacked ? 180d : 180d / 190, updated.GetStackedPoints(1)[0]!.Value.End, 9);
    }

    [Theory]
    [InlineData(Kind.Column, true)]
    [InlineData(Kind.Bar, true)]
    [InlineData(Kind.Line, false)]
    [InlineData(Kind.Area, false)]
    public void NegativeContributionsUseTheirOwnBarOrThePreviousCurve(Kind kind, bool separate)
    {
        var (book, sheet, chart) = Fixture(kind);
        var calc = new WorkbookCalculation(book);
        foreach (var mode in new[] { Mode.Stacked, Mode.PercentStacked })
        {
            var view = calc.CalculateChart(sheet.Id, chart with { Grouping = mode });
            double unit = mode == Mode.Stacked ? 1 : 100;
            var second = view.GetStackedPoints(1)[1]!.Value;
            var third = view.GetStackedPoints(2)[1]!.Value;
            Assert.Equal((separate ? 0 : -20d) / unit, second.Start, 10);
            Assert.Equal((separate ? 50d : 30d) / unit, second.End, 10);
            Assert.Equal((separate ? -20d : 30d) / unit, third.Start, 10);
            Assert.Equal((separate ? -50d : 0) / unit, third.End, 10);
            var zero = view.GetStackedPoints(2)[2]!.Value;
            Assert.Equal(0d, zero.Start);
            Assert.Equal(0d, zero.End);
        }
    }

    [Fact]
    public void HiddenCellsErrorsAndGapsDoNotContributeToTheDenominator()
    {
        var (book, sheet, chart) = Fixture(Kind.Column);
        var changed = sheet with
        {
            Cells = sheet.Cells.Remove(new(1, 3)).SetItem(new(2, 2), new Cell("=#N/A")),
            ManuallyHiddenRows = [3]
        };
        var calc = new WorkbookCalculation(book with { Sheets = [changed] });
        var stacked = chart with { Grouping = Mode.PercentStacked };
        var view = calc.CalculateChart(sheet.Id, stacked);
        Assert.Equal(1d, view.GetStackedPoints(1)[0]!.Value.End);
        Assert.Null(view.GetStackedPoints(2)[0]);
        Assert.Null(view.GetStackedPoints(1)[1]);
        Assert.Equal(-1d, view.GetStackedPoints(2)[1]!.Value.End);
        Assert.Null(view.GetStackedPoints(0)[2]);
        var all = calc.CalculateChart(sheet.Id, stacked with { Blanks = WorksheetChartBlankMode.Zero, IncludeHiddenRows = true });
        Assert.Equal(1d, all.GetStackedPoints(2)[0]!.Value.Start);
        Assert.Null(all.GetStackedPoints(1)[1]);
        Assert.Equal(0d, all.GetStackedPoints(0)[2]!.Value.End);
        Assert.Throws<InvalidOperationException>(() => calc.CalculateChart(sheet.Id, chart).GetStackedPoints(0));
    }

    [Fact]
    public void IndependentDateRangesContributeOnlyAtMatchingDates()
    {
        var (book, sheet, chart) = Fixture(Kind.Column);
        var source = new WorkbookCalculation(book).CalculateChart(sheet.Id, chart with { Grouping = Mode.Stacked });
        var dates = source with
        {
            Chart = source.Chart with { DateAxis = true },
            Series = [.. source.Series.Select((series, i) => series with
            {
                Categories = new([.. Enumerable.Range(0, 3).Select(j =>
                    new WorksheetChartPoint(FormulaValue.Numeric(45000 + j + i), false))], "yyyy-mm-dd")
            })]
        };
        // Series 1 starts one day after Series 0, on the day Series 0 is negative.
        Assert.Equal(0, dates.GetStackedPoints(1)[0]!.Value.Start);
        Assert.Equal(50, dates.GetStackedPoints(2)[0]!.Value.Start);
        Assert.Equal(60, dates.GetStackedPoints(2)[0]!.Value.End);
        var percent = dates with { Chart = dates.Chart with { Grouping = Mode.PercentStacked } };
        Assert.Equal(1, percent.GetStackedPoints(0)[0]!.Value.End);
        Assert.Equal(.6, percent.GetStackedPoints(1)[0]!.Value.End, 9);
        Assert.Equal(1, percent.GetStackedPoints(2)[0]!.Value.End);
    }

    [Fact]
    public void NormalizationDoesNotOverflowForLargeFiniteInputs()
    {
        var (book, sheet, chart) = Fixture(Kind.Line);
        var view = new WorkbookCalculation(book).CalculateChart(sheet.Id, chart with { Grouping = Mode.PercentStacked });
        view = view with { Series = [.. view.Series.Select(s => s with
            { Values = new([new(FormulaValue.Numeric(double.MaxValue), false)], "General") })] };
        Assert.Equal(2d / 3, view.GetStackedPoints(1)[0]!.Value.End, 9);
        Assert.Equal(1, view.GetStackedPoints(2)[0]!.Value.End);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroupingRoundTripsThroughOdsAndJworkIncludingMixedAxes(bool mixed)
    {
        var (book, sheet, original) = Fixture(Kind.Column);
        await using var session = ExcelSdk.FromDocument(book);
        if (mixed)
        {
            var stacked = new WorksheetComboSeries(Kind.Column) { Grouping = Mode.Stacked };
            ExcelSdk.SetChartCombination(session, sheet.Id, original.Id, new Dictionary<Guid, WorksheetComboSeries>
            {
                [original.Series[0].Id] = stacked, [original.Series[1].Id] = stacked,
                [original.Series[2].Id] = new(Kind.Line, true)
            });
        }
        else ExcelSdk.SetChartGrouping(session, sheet.Id, original.Id, Mode.PercentStacked);
        var preview = session.PreviewSave(Format.Ods);
        Assert.Equal(mixed, preview.Notices.Any(n => n.Code == "EXPORT-ODS-CHART-GROUPING"));
        if (mixed) Assert.True(preview.RequiresConfirmation);
        foreach (var (format, name) in new[] { (Format.Ods, "channels.ods"), (Format.Works, "channels.jwork") })
        {
            using var file = new MemoryStream();
            await session.SaveCopyAsync(file, format, allowLoss: true);
            if (format == Format.Ods)
            {
                using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
                using var input = zip.GetEntry("Object 1/content.xml")!.Open();
                var xml = XElement.Load(input);
                XNamespace od = "urn:oasis:names:tc:opendocument:xmlns:chart:1.0";
                if (!mixed)
                {
                    Assert.Equal("true", xml.Descendants().Attributes(od + "stacked").Single().Value);
                    Assert.Equal("true", xml.Descendants().Attributes(od + "percentage").Single().Value);
                }
            }
            file.Position = 0;
            await using var copy = await ExcelSdk.OpenAsync(file, new WorksOpenOptions(name));
            var restored = ExcelSdk.GetDocument(copy).Sheets[0];
            var chart = Assert.Single(restored.Charts);
            var view = ExcelSdk.CalculateChart(copy, restored.Id, chart.Id);
            if (mixed)
            {
                Assert.True(chart.HasSecondaryAxis);
                Assert.Equal(Mode.Standard, chart.Series[2].Combo!.Grouping);
                Assert.Equal(90d, view.GetStackedPoints(1)[0]!.Value.End);
            }
            else
            {
                Assert.Equal(Mode.PercentStacked, chart.Grouping);
                Assert.Equal(.9, view.GetStackedPoints(1)[0]!.Value.End, 9);
            }
        }
    }

    [Fact]
    public void ConflictingGroupsAndInvalidScalesAreRejectedBeforeCommit()
    {
        var (book, sheet, chart) = Fixture(Kind.Combo);
        void Reject(WorksheetChart invalid) => Assert.Throws<InvalidDataException>(() =>
            new WorkbookCalculation(book).CalculateChart(sheet.Id, invalid));
        Reject(chart with { Grouping = Mode.Stacked });
        var first = chart.Series[0] with { Combo = new(Kind.Column) { Grouping = Mode.Stacked } };
        Reject(chart with { Series = chart.Series.SetItem(0, first) });
        var stacked = chart with { Series = chart.Series.SetItem(0, first).SetItem(1, chart.Series[1] with { Combo = first.Combo }) };
        Reject(stacked with { Formatting = new(ValueAxis: new(LogarithmicBase: 10)) });
        Reject(stacked with { Series = stacked.Series.SetItem(0, first with { Formatting = new(LinearTrend: new()) }) });
        Assert.True(new WorkbookCalculation(book).CalculateChart(sheet.Id, stacked with
            { Formatting = new() { SecondaryValueAxis = new(LogarithmicBase: 10) } }).Chart.HasSecondaryAxis);
        var (_, _, column) = Fixture(Kind.Column);
        Reject(column with { Grouping = (Mode)42 });
    }

    [Theory]
    [InlineData(Kind.Column, false)]
    [InlineData(Kind.Column, true)]
    [InlineData(Kind.Bar, false)]
    [InlineData(Kind.Bar, true)]
    public void StackedRectanglesMeetAtEdgesAndUseTheSignedPercentScale(Kind kind, bool reversed)
    {
        var (book, sheet, chart) = Fixture(kind);
        var scene = Draw(book, sheet, chart with
        {
            Grouping = Mode.PercentStacked, Formatting = new(ValueAxis: new(Reversed: reversed), DataLabels: new())
        });
        Assert.Equal(6, scene.Bars.Count);
        bool bar = kind == Kind.Bar;
        double Low(ChartRect x) => bar ? x.Left : x.Top;
        double High(ChartRect x) => bar ? x.Right : x.Bottom;
        double Start(ChartRect x) => bar != reversed ? Low(x) : High(x);
        double End(ChartRect x) => bar != reversed ? High(x) : Low(x);
        var bars = scene.Bars;
        Assert.Equal(End(bars[0]), Start(bars[2]), 8);
        Assert.Equal(End(bars[2]), Start(bars[4]), 8);
        Assert.Equal(End(scene.Plot), End(bars[4]), 8);
        Assert.Equal((Low(scene.Plot) + High(scene.Plot)) / 2, Start(bars[0]), 8);
        Assert.Equal((bar ? scene.Plot.Width : scene.Plot.Height) * .30, High(bars[0]) - Low(bars[0]), 8);
        Assert.Equal(High(bars[1]) - Low(bars[1]), (bar ? scene.Plot.Width : scene.Plot.Height) * .1, 8);
        // Negative bars grow in the opposite direction. Their high end starts at the zero line.
        Assert.Equal(End(bars[1]), Start(bars[3]), 8);
        Assert.Equal(End(bars[5]), Start(bars[1]), 8);
        Assert.Equal(bar ? bars[0].Top : bars[0].Left, bar ? bars[4].Top : bars[4].Left, 8);
        Assert.Contains("60", scene.Text);
        Assert.Contains("100%", scene.Text);
        Assert.Contains("-100%", scene.Text);
    }

    [Fact]
    public void AreaFillsFollowBothCurvesAndLinesHaveTheSameEndpoints()
    {
        var (book, sheet, chart) = Fixture(Kind.Area);
        chart = chart with { Grouping = Mode.Stacked };
        var area = Draw(book, sheet, chart);
        var lines = Draw(book, sheet, chart with { Kind = Kind.Line });
        Assert.Equal(3, area.Areas.Count);
        Assert.Equal(6, lines.Strokes.Count);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(6, area.Areas[i].Length);
            Assert.Equal(area.Areas[i][0], lines.Strokes[i * 2].Start);
            Assert.Equal(area.Areas[i][2], lines.Strokes[i * 2 + 1].End);
            for (int j = 0; j < 3; j++)
            {
                if (i > 0) Assert.Equal(area.Areas[i - 1][j], area.Areas[i][5 - j]);
                else Assert.Equal(area.Areas[i][5].Y, area.Areas[i][5 - j].Y, 9);
            }
        }
    }

    [Fact]
    public async Task InterleavedStacksOnDifferentAxesDoNotSharePositionsOrDenominators()
    {
        var (book, sheet, chart) = Fixture(Kind.Combo);
        var left = new WorksheetComboSeries(Kind.Column) { Grouping = Mode.Stacked };
        var right = new WorksheetComboSeries(Kind.Column, true) { Grouping = Mode.PercentStacked };
        chart = chart with
        {
            Series = [chart.Series[0] with { Combo = left }, chart.Series[1] with { Combo = right },
                chart.Series[2] with { Combo = left }, chart.Series[2] with { Id = Guid.NewGuid(), Combo = right }],
            Formatting = new(ValueAxis: new(Minimum: -100, Maximum: 100))
        };
        await using var session = ExcelSdk.FromDocument(book with { Sheets = [sheet with { Charts = [chart] }] });
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, Format.Xlsx);
        file.Position = 0;
        await using var copy = await ExcelSdk.OpenAsync(file, new WorksOpenOptions("revenue.xlsx"));
        var view = ExcelSdk.CalculateChart(copy, sheet.Id, chart.Id);
        Assert.Equal(chart.Series.Select(s => s.Id), view.Chart.Series.Select(s => s.Id));
        Assert.Equal(chart.Series.Select(s => s.Combo), view.Chart.Series.Select(s => s.Combo));
        Assert.Equal(70, view.GetStackedPoints(2)[0]!.Value.End);
        Assert.Equal(.75, view.GetStackedPoints(3)[0]!.Value.Start, 9);
        Assert.Equal(1, view.GetStackedPoints(3)[0]!.Value.End);
        var scene = Draw(book, sheet, view.Chart);
        Assert.Equal(8, scene.Bars.Count);
        Assert.Equal(scene.Bars[0].Left, scene.Bars[4].Left, 9);
        Assert.Equal(scene.Bars[2].Left, scene.Bars[6].Left, 9);
        Assert.True(scene.Bars[0].Right < scene.Bars[2].Left);
        Assert.Equal(scene.Plot.Top, scene.Bars[6].Top, 9);
    }

    [Theory]
    [InlineData(Mode.Stacked)]
    [InlineData(Mode.PercentStacked)]
    public void ErrorBarsUseSourceDistancesFromTheStackedEndpoint(Mode mode)
    {
        var (book, sheet, chart) = Fixture(Kind.Column);
        double scale = mode == Mode.Stacked ? 100 : 1;
        chart = chart with
        {
            Grouping = mode,
            Formatting = new(ValueAxis: new(Minimum: -scale, Maximum: scale),
                DataLabels: new(NumberFormat: "0.0", LinkNumberFormat: false)),
            Series = chart.Series.SetItem(1, chart.Series[1] with
            {
                Formatting = new(ErrorBars: new(WorksheetChartErrorKind.Percentage, 10, EndCaps: false))
            })
        };
        var scene = Draw(book, sheet, chart);
        Assert.Contains("30.0", scene.Text);
        Assert.DoesNotContain("90.0", scene.Text);
        Assert.Equal(2, scene.Errors.Count);
        var (a, b) = scene.Errors[0];
        Assert.Equal(scene.Bars[2].Top, (a.Y + b.Y) / 2, 8);
        Assert.Equal(scene.Plot.Height * .03, Math.Abs(a.Y - b.Y), 8);
    }

    [Fact]
    public void SmallEmbeddedPreviewKeepsBothScaleEndpointsAndAllQuarterLabels()
    {
        var chart = new SlideChart(Kind.Column, "季度趋势", ["第一季度", "第二季度", "第三季度", "第四季度"],
            [new("实际", [25, 38, 35, 52]), new("计划", [30, 32, 40, 48])]) { Grouping = Mode.PercentStacked };
        var scene = new Scene();
        chart.Draw(scene, 322, 153, CultureInfo.InvariantCulture);
        Assert.Contains("0%", scene.Text);
        Assert.Contains("50%", scene.Text);
        Assert.Contains("100%", scene.Text);
        Assert.All(chart.Categories, label => Assert.Contains(label, scene.Text));
    }

    [Fact]
    public async Task FixedPageShowsPercentScaleWithUnmodifiedValues()
    {
        var (book, sheet, chart) = Fixture(Kind.Column);
        chart = chart with { Grouping = Mode.PercentStacked, Formatting = new() { DataTable = new() } };
        var snapshot = new DocumentSnapshot(0, book with { Sheets = [sheet with { Charts = [chart] }] });
        var pdf = await DocumentOutput.RenderPdfAsync(snapshot, "Channels");
        var text = await DocumentOutput.ReadPdfTextAsync(pdf.Bytes.ToImmutableArray(), 1);
        Assert.Contains("100%", text);
        Assert.Contains("60", text);
        Assert.Contains("Online", text);
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(snapshot, png, new(1, 72));
        Assert.True(png.Length > 1000);
    }

    private static Scene Draw(WorkbookDocument book, Worksheet sheet, WorksheetChart chart)
    {
        var scene = new Scene();
        var projection = new WorkbookCalculation(book).CalculateChart(sheet.Id, chart with { ShowLegend = false });
        WorksheetChartGeometry.Draw(scene, projection, 620, 420, CultureInfo.InvariantCulture);
        Assert.Equal(0, scene.Clips);
        return scene;
    }

    private sealed class Scene : IWorksheetChartDrawing
    {
        public int Clips;
        public ChartRect Plot;
        public List<ChartRect> Bars { get; } = [];
        public List<ChartPoint[]> Areas { get; } = [];
        public List<(ChartPoint Start, ChartPoint End)> Strokes { get; } = [];
        public List<(ChartPoint Start, ChartPoint End)> Errors { get; } = [];
        public List<string> Text { get; } = [];
        public void PushClip(ChartRect bounds) { if (++Clips == 2) Plot = bounds; }
        public void PopClip() => Clips--;
        public void DrawRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds) => Bars.Add(bounds);
        public void DrawLine(ChartPen pen, ChartPoint first, ChartPoint last)
        {
            if (Clips == 2 && pen.Thickness == 2) Strokes.Add((first, last));
            if (Clips == 2 && pen.Thickness == 1.3) Errors.Add((first, last));
        }
        public void DrawRoundedRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds, double x, double y) { }
        public void DrawEllipse(ChartBrush brush, ChartPen? pen, ChartPoint center, double x, double y) { }
        public void DrawPolygon(IList<ChartPoint> points, ChartBrush fill) => Areas.Add(points.ToArray());
        public void DrawText(string value, ChartRect bounds, double size, ChartBrush brush, bool bold, WorksheetChartTextAlignment alignment) =>
            Text.Add(value);
    }

    private static (WorkbookDocument, Worksheet, WorksheetChart) Fixture(Kind kind)
    {
        string[,] values =
        {
            { "Period", "Online", "Store", "Reseller" }, { "Jan", "60", "=B2/2", "10" },
            { "Feb", "-20", "50", "-30" }, { "Mar", "0", "0", "0" }
        };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < values.GetLength(0); row++)
        for (int col = 0; col < values.GetLength(1); col++)
            cells.Add(new(row, col), new Cell(values[row, col]));
        var sheet = Worksheet.Create("Channels") with { Cells = cells.ToImmutable() };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var chart = WorksheetCharts.FromSelection(book, sheet.Id, new(new(0, 0), new(3, 3)), kind, "By channel")
            with { Anchor = new(new(new CellAddress(5, 0))) };
        sheet = sheet with { Charts = [chart] };
        return (book with { Sheets = [sheet] }, sheet, chart);
    }
}
