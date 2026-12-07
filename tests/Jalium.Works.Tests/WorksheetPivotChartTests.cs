using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetPivotChartTests
{
    [Fact]
    public async Task ReportAndChartLayoutEditsRebuildTheSameChart()
    {
        var (book, source, report, dashboard) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        var pivot = AddPivot(session, source, report);
        var chart = ExcelSdk.CreatePivotChart(session, report.Id, pivot.Id, WorksheetChartKind.Column, "Orders");
        ExcelSdk.SetPivotChart(session, dashboard.Id, chart);
        AssertSeries(Chart(session, dashboard.Id), ("Store", [30, 40, 60]), ("Web", [10, 20, 50]));

        ExcelSdk.SetPivot(session, report.Id, pivot with { RowFields = [2] });
        Assert.Equal("A/B/C", string.Join("/", Chart(session, dashboard.Id).Series[0].Categories!.Cache.Select(value => value.Text)));
        AssertSeries(Chart(session, dashboard.Id), ("Store", [30, 40, 60]), ("Web", [20, 10, 50]));

        var revised = pivot with { RowFields = [2], ColumnFields = [] };
        ExcelSdk.SetPivotChartLayout(session, dashboard.Id, chart.Id, revised, session.GetSnapshot().Revision);
        Assert.Empty(ExcelSdk.GetPivotTables(session, report.Id).Single().Definition.ColumnFields);
        AssertSeries(Chart(session, dashboard.Id), ("Amount", [50, 50, 110]));
    }

    [Theory]
    [InlineData(Format.Works)]
    [InlineData(Format.Xlsx)]
    public async Task FilteredSeriesRestoresItsFormattingAfterSaveAndReopen(Format format)
    {
        var (book, source, report, dashboard) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        var pivot = AddPivot(session, source, report);
        var chart = ExcelSdk.CreatePivotChart(session, report.Id, pivot.Id);
        var store = chart.Series[0] with { Formatting = new("#BF526C") };
        ExcelSdk.SetPivotChart(session, dashboard.Id, chart with
        {
            Series = chart.Series.SetItem(0, store),
            Pivot = chart.Pivot! with { Buttons = WorksheetPivotChartButtons.Categories | WorksheetPivotChartButtons.Series }
        });
        ExcelSdk.SelectPivotChartMembers(session, dashboard.Id, chart.Id, 1, [FormulaValue.String("Web")]);
        AssertSeries(Chart(session, dashboard.Id), ("Web", [10, 20, 50]));

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format, allowLoss: true);
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Chart" + DocumentStore.Extension(format)));
        var selected = ExcelSdk.GetPivotChartMembers(reopened, dashboard.Id, chart.Id, 1);
        Assert.Equal("Web", Assert.Single(selected.Where(item => item.Selected)).Value.Text);
        ExcelSdk.SelectPivotChartMembers(reopened, dashboard.Id, chart.Id, 1, []);
        var restored = Chart(reopened, dashboard.Id);
        Assert.Equal(WorksheetPivotChartButtons.Categories | WorksheetPivotChartButtons.Series, restored.Pivot!.Buttons);
        Assert.Equal(2, restored.Series.Length);
        var restoredStore = Assert.Single(restored.Series.Where(series => series.Name == "Store"));
        Assert.Equal(new[] { 30d, 40d, 60d }.Select(FormulaValue.Numeric), restoredStore.Values.Cache);
        Assert.Equal("#BF526C", restoredStore.Formatting?.Color);
        var restoredWeb = Assert.Single(restored.Series.Where(series => series.Name == "Web"));
        Assert.Equal(new[] { 10d, 20d, 50d }.Select(FormulaValue.Numeric), restoredWeb.Values.Cache);
    }

    [Fact]
    public async Task SlicerSelectionAndRefreshUpdateAChartOnAnotherSheet()
    {
        var (book, source, report, dashboard) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        var pivot = AddPivot(session, source, report);
        var chart = ExcelSdk.CreatePivotChart(session, report.Id, pivot.Id);
        ExcelSdk.SetPivotChart(session, dashboard.Id, chart);
        var slicer = new WorkbookSlicer(Guid.NewGuid(), "Channels", "Channel", WorkbookSlicerKind.Members,
            [new(report.Id, pivot.Id, WorkbookSlicerTargetKind.PivotTable)]);
        ExcelSdk.SetSlicer(session, slicer);
        ExcelSdk.SelectSlicerMembers(session, slicer.Id, [FormulaValue.String("Web")]);
        AssertSeries(Chart(session, dashboard.Id), ("Web", [10, 20, 50]));

        var cells = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(2, 3), new Cell("110", CellValueKind.Number));
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "edit source",
            [new SetCells(source.Id, cells)]));
        AssertSeries(Chart(session, dashboard.Id), ("Web", [10, 20, 50]));
        ExcelSdk.RefreshSlicer(session, slicer.Id);
        AssertSeries(Chart(session, dashboard.Id), ("Web", [110, 20, 50]));
    }

    private static WorkbookPivotDefinition AddPivot(WorksSession session, Worksheet source, Worksheet report)
    {
        var pivot = new WorkbookPivotDefinition(Guid.NewGuid(), "OrderPivot", new(source.Id, new(new(0, 0), new(6, 3))),
            new(4, 1), [0], [1], [new(3, WorkbookPivotAggregate.Sum, "Amount")]);
        ExcelSdk.SetPivot(session, report.Id, pivot);
        return pivot;
    }

    private static WorksheetChart Chart(WorksSession session, Guid sheetId) =>
        Assert.Single(ExcelSdk.GetDocument(session).Sheets.Single(sheet => sheet.Id == sheetId).Charts);

    private static void AssertSeries(WorksheetChart chart, params (string Name, double[] Values)[] expected)
    {
        Assert.Equal(expected.Select(series => series.Name), chart.Series.Select(series => series.Name));
        for (int index = 0; index < expected.Length; index++)
            Assert.Equal(expected[index].Values.Select(FormulaValue.Numeric), chart.Series[index].Values.Cache);
    }

    private static (WorkbookDocument Book, Worksheet Source, Worksheet Report, Worksheet Dashboard) Fixture()
    {
        string[][] rows =
        [
            ["Area", "Channel", "Product", "Revenue"],
            ["North", "Store", "A", "30"], ["North", "Web", "B", "10"],
            ["South", "Store", "B", "40"], ["South", "Web", "A", "20"],
            ["West", "Store", "C", "60"], ["West", "Web", "C", "50"]
        ];
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < rows.Length; row++)
            for (int column = 0; column < rows[row].Length; column++)
                cells.Add(new(row, column), row > 0 && column == 3
                    ? new Cell(rows[row][column], CellValueKind.Number) : new Cell(rows[row][column]));
        var source = Worksheet.Create("Orders") with { Cells = cells.ToImmutable() };
        var report = Worksheet.Create("Sales report");
        var dashboard = Worksheet.Create("Dashboard");
        return (new(Guid.NewGuid(), [source, report, dashboard]), source, report, dashboard);
    }
}
