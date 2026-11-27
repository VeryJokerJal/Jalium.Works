using System.Collections.Immutable;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetChartTests
{
    private static readonly XNamespace Chart = "http://schemas.openxmlformats.org/drawingml/2006/chart";

    [Theory]
    [InlineData(WorksheetChartKind.Column, "barChart")]
    [InlineData(WorksheetChartKind.Bar, "barChart")]
    [InlineData(WorksheetChartKind.Line, "lineChart")]
    [InlineData(WorksheetChartKind.Area, "areaChart")]
    [InlineData(WorksheetChartKind.Pie, "pieChart")]
    [InlineData(WorksheetChartKind.Doughnut, "doughnutChart")]
    [InlineData(WorksheetChartKind.Scatter, "scatterChart")]
    public async Task NativeXlsxChartIncludesReferencesCachesAndCoexistsWithTable(WorksheetChartKind kind, string element)
    {
        var sheet = Sheet("Metrics", ("A1", new Cell("Date")), ("B1", new Cell("Visits")),
            ("A2", Date(45_000)), ("A3", Date(45_002)), ("A4", Date(45_009)),
            ("B2", new Cell("12")), ("B4", new Cell("=#N/A")));
        var table = new WorkbookTable(Guid.NewGuid(), "MetricsTable", Area("A1", "B4"), [new("Date"), new("Visits")]);
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet with { Tables = [table], ManuallyHiddenRows = [2] }]);
        await using var session = ExcelSdk.FromDocument(book);
        var chart = ExcelSdk.CreateChart(session, sheet.Id, Area("A1", "B4"), kind, "Visits by date");
        var command = new SetWorksheetChart(sheet.Id, chart.Id, chart);
        var request = new ApplyRequest(session.DocumentId, 0, Guid.NewGuid(), "chart-test", [command]);
        var edit = session.ApplyCommands(request);
        Assert.True(edit.Changed);
        Assert.Equal(edit, session.ApplyCommands(request));
        var projected = ExcelSdk.CalculateChart(session, sheet.Id, chart.Id);
        Assert.False(projected.HasWarnings);
        var rows = Assert.Single(projected.Series);
        Assert.Equal("Visits", rows.Name);
        Assert.Equal(12, rows.Values.Points[0].Value.Number);
        Assert.True(rows.Values.Points[1].Hidden);
        Assert.Equal(FormulaValueKind.Blank, rows.Values.Points[1].Value.Kind);
        Assert.Equal(FormulaValueKind.Error, rows.Values.Points[2].Value.Kind);
        Assert.False(rows.Values.Points[2].Hidden);
        Assert.Equal(kind is not (WorksheetChartKind.Pie or WorksheetChartKind.Doughnut or WorksheetChartKind.Scatter), chart.DateAxis);
        var rebound = ExcelSdk.GetDocument(session).Sheets[0].Charts[0];
        Assert.Empty(rebound.Series[0].Values.Cache);

        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Format.Xlsx);
        using (var view = new MemoryStream(output.ToArray()))
        using (var file = SpreadsheetDocument.Open(view, false))
        {
            var errors = new OpenXmlValidator().Validate(file).Select(error => error.Description).ToArray();
            Assert.Empty(errors);
            var worksheet = Assert.Single(file.WorkbookPart!.WorksheetParts);
            Assert.Single(worksheet.TableDefinitionParts);
            var drawing = Assert.IsType<DrawingsPart>(worksheet.DrawingsPart);
            var part = Assert.Single(drawing.ChartParts);
            using var stream = part.GetStream();
            var content = XElement.Load(stream);
            var group = Assert.Single(content.Descendants(Chart + element));
            var values = group.Descendants(Chart + (kind == WorksheetChartKind.Scatter ? "yVal" : "val")).Single();
            Assert.Equal("'Metrics'!$B$2:$B$4", values.Descendants(Chart + "f").Single().Value);
            Assert.Equal("3", (string?)values.Descendants(Chart + "ptCount").Single().Attribute("val"));
            Assert.Equal("12", values.Descendants(Chart + "pt").Single().Element(Chart + "v")!.Value);
        }
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("charts.xlsx"));
        Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code.StartsWith("XLS-CHART", StringComparison.Ordinal));
        var actual = Assert.Single(Assert.Single(ExcelSdk.GetDocument(reopened).Sheets).Charts);
        Assert.Equal(chart.Id, actual.Id);
        Assert.Equal(chart.Anchor, actual.Anchor);
        Assert.Equal(kind, actual.Kind);
        Assert.Equal(chart.Series[0].Id, actual.Series[0].Id);
        Assert.Equal(chart.Series[0].Values.Formula, actual.Series[0].Values.Formula);
        Assert.Equal(12d, actual.Series[0].Values.Cache[0].Number);
        if (actual.DateAxis) Assert.Equal("yyyy-mm-dd", actual.Series[0].Categories!.FormatCode);
        Assert.True(session.Undo());
        Assert.Empty(ExcelSdk.GetDocument(session).Sheets[0].Charts);
    }

    [Fact]
    public async Task ChartBindingRecalculatesNamesTablesAndCrossSheetRangesAndKeepsLostCache()
    {
        var owner = Sheet("Dashboard");
        var source = Sheet("Store 'A", ("A1", new Cell("Product")), ("B1", new Cell("Amount")),
            ("A2", new Cell("First")), ("A3", new Cell("Second")), ("A4", new Cell("Third")),
            ("B2", new Cell("2")), ("B3", new Cell("3")), ("B4", new Cell("4")));
        var table = new WorkbookTable(Guid.NewGuid(), "Sales", Area("A1", "B3"), [new("Product"), new("Amount")]);
        source = source with { Tables = [table] };
        var name = new WorkbookDefinedName(Guid.NewGuid(), "Weekly", null, "='Store ''A'!$B$2:$B$3");
        var chart = new WorksheetChart(Guid.NewGuid(), "Overview", WorksheetChartKind.Line,
            new WorksheetChartAnchor(new WorksheetChartMarker(Address("A5")), new WorksheetChartMarker(Address("F12"))),
            [new(Guid.NewGuid(), "Name", new("=Weekly"), new("=Sales[Product]", WorksheetChartDataKind.Labels)),
             new(Guid.NewGuid(), "Table", new("=Sales[Amount]"), new("='Store ''A'!$A$2:$A$3", WorksheetChartDataKind.Labels))]);
        var book = new WorkbookDocument(Guid.NewGuid(), [owner with { Charts = [chart] }, source]) { DefinedNames = [name] };
        await using var session = ExcelSdk.FromDocument(book);
        Assert.Equal([2, 3], Series(0));
        Apply(new SetCells(source.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address("B2"), new Cell("20"))));
        Assert.Equal([20, 3], Series(0));
        Apply(new SetWorkbookName(name with { Formula = "='Store ''A'!$B$3:$B$4" }));
        Assert.Equal([3, 4], Series(0));
        Apply(new SetWorkbookTable(source.Id, table with { Range = Area("A1", "B4") }));
        Assert.Equal([20, 3, 4], Series(1));
        Assert.Equal(3, Current().Series[0].Categories!.Points.Length);
        Apply(new InsertWorksheetAxis(source.Id, WorksheetAxis.Row, 2, 1));
        Assert.Equal([3, 4], Series(0));
        Assert.Equal([20, 0, 3, 4], Series(1));
        Assert.Equal("='Store ''A'!$A$2:$A$4", Current().Chart.Series[1].Categories!.Formula);
        Apply(new RenameWorksheet(source.Id, "Store B"));
        Assert.Equal("='Store B'!$A$2:$A$4", Current().Chart.Series[1].Categories!.Formula);
        Apply(new DeleteWorksheet(source.Id));
        Assert.Equal([20, 0, 3, 4], Series(1));
        Assert.True(Current().HasWarnings);
        Assert.True(Current().Series[1].Values.UsesCache);
        Assert.True(Current().Series[0].Values.UsesCache);
        Assert.True(Current().Series[0].Categories!.UsesCache);
        using var native = new MemoryStream();
        await session.SaveCopyAsync(native, Format.Works);
        native.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(native, new WorksOpenOptions("charts.jwork"));
        var restored = ExcelSdk.CalculateChart(reopened, owner.Id, chart.Id);
        Assert.True(restored.Series[0].Values.UsesCache);
        Assert.Equal([3, 4], restored.Series[0].Values.Points.Select(point => point.Value.Number).ToArray());
        Assert.True(session.Undo());
        Assert.False(Current().HasWarnings);

        void Apply(DocumentEdit operation) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision,
            Guid.NewGuid(), "chart-test", [operation]));
        WorksheetChartProjection Current() => ExcelSdk.CalculateChart(session, owner.Id, chart.Id);
        double[] Series(int index) => Current().Series[index].Values.Points.Select(point => point.Value.Number).ToArray();
    }

    private static Worksheet Sheet(string name, params (string Address, Cell Cell)[] entries) =>
        Worksheet.Create(name) with { Cells = entries.ToImmutableDictionary(item => Address(item.Address), item => item.Cell) };

    private static Cell Date(int serial) => new(serial.ToString(System.Globalization.CultureInfo.InvariantCulture),
        CellValueKind.Number, new CellStyle(NumberFormat: CellNumberFormat.Date));

    private static CellRange Area(string first, string last) => new(Address(first), Address(last));
    private static CellAddress Address(string value)
    {
        Assert.True(CellAddress.TryParse(value, out var address));
        return address;
    }
}
