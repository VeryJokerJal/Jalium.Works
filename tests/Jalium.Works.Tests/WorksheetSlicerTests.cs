using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public class WorksheetSlicerTests
{
    [Fact]
    public async Task ConnectedReportsCombineSelectionsAndKeepUnconnectedReportIndependent()
    {
        var (book, orders, reports) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        var links = AddPivots(session, orders, reports);
        var channel = MemberSlicer("Channel", links[..2], reports[0].Id, "Partner", "Web");
        var region = MemberSlicer("Area", links[..2], reports[0].Id, "North", "South");
        ExcelSdk.SetSlicer(session, channel);
        ExcelSdk.SetSlicer(session, region);
        AssertTotals(session, links, 260, 260, 550);
        var state = ExcelSdk.GetSlicerState(session, channel.Id);
        Assert.Equal(new[] { "Partner", "Web" }, state.Items.Where(item => item.IsSelected).Select(item => item.Value.Text));
        Assert.Equal(10, ExcelSdk.GetPivotTables(session, links[0].SheetId).Single().Cache.Records.Length);
        Assert.Equal(5, ExcelSdk.DrillDownPivot(session, links[0].SheetId, links[0].TableId,
            ExcelSdk.GetPivotTables(session, links[0].SheetId).Single().Output.End).Records.Length);

        ExcelSdk.SetSlicerConnections(session, channel.Id, [links[0]]);
        AssertTotals(session, links, 260, 310, 550);
        Assert.True(session.Undo());
        AssertTotals(session, links, 260, 260, 550);
        ExcelSdk.ClearSlicer(session, region.Id);
        AssertTotals(session, links, 430, 430, 550);
    }

    [Fact]
    public async Task RefreshDropsOnlyMissingSelectionsBeforeUpdatingEveryLinkedReport()
    {
        var (book, orders, reports) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        var links = AddPivots(session, orders, reports);
        var slice = MemberSlicer("Channel", links[..2], reports[0].Id, "Partner", "Web");
        ExcelSdk.SetSlicer(session, slice);

        ReplaceChannel(session, orders.Id, "Partner", "Direct");
        ExcelSdk.RefreshPivot(session, links[0].SheetId, links[0].TableId);
        Assert.Equal(FormulaValue.String("Web"), Assert.Single(ExcelSdk.GetSlicers(session).Single().SelectedItems));
        Assert.Contains(ExcelSdk.GetSlicerState(session, slice.Id).Items, item => item.Value.Text == "Partner" && !item.HasData);
        AssertTotals(session, links, 180, 180, 550);

        ReplaceChannel(session, orders.Id, "Web", "Phone");
        ExcelSdk.RefreshSlicer(session, slice.Id);
        Assert.Empty(ExcelSdk.GetSlicers(session).Single().SelectedItems);
        AssertTotals(session, links, 550, 550, 550);
    }

    [Theory]
    [InlineData(WorkbookDateSystem.Excel1900)]
    [InlineData(WorkbookDateSystem.Excel1904)]
    public async Task TimelineUsesInclusiveCalendarDatesAndSurvivesWorksRoundTrip(WorkbookDateSystem system)
    {
        var (book, orders, reports) = Fixture(system);
        await using var session = ExcelSdk.FromDocument(book);
        var links = AddPivots(session, orders, reports);
        var timeline = new WorkbookSlicer(Guid.NewGuid(), "Dates", "When", WorkbookSlicerKind.Timeline, links[..2])
        {
            Views = [new(Guid.NewGuid(), reports[0].Id, "Calendar", "Order dates", new(new(new(12, 4))))
                { Unit = WorkbookTimelineUnit.Quarter, Style = "TimeSlicerStyleLight3" }]
        };
        ExcelSdk.SetSlicer(session, timeline);
        ExcelSdk.SelectTimelineDates(session, timeline.Id, new(new(2024, 2, 1), new(2024, 4, 30)));
        ExcelSdk.SetSlicer(session, MemberSlicer("Channel", links[..2], reports[0].Id, "Partner", "Web"));
        AssertTotals(session, links, 140, 140, 550);

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, Format.Works);
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Slicers.jwork"));
        var restored = ExcelSdk.GetSlicers(reopened).Single(item => item.Id == timeline.Id);
        Assert.Equal(WorkbookTimelineUnit.Quarter, Assert.Single(restored.Views).Unit);
        Assert.Equal(new WorkbookTimelineRange(new(2024, 2, 1), new(2024, 4, 30)), restored.DateRange);
        AssertTotals(reopened, links, 140, 140, 550);
        ExcelSdk.ClearSlicer(reopened, timeline.Id);
        AssertTotals(reopened, links, 430, 430, 550);
    }

    [Fact]
    public async Task OneSlicerFiltersMultipleTablesAndComposesWithTheirManualFilters()
    {
        var (book, orders, reports) = Fixture();
        var copy = reports[0] with { Cells = orders.Cells };
        book = book with { Sheets = book.Sheets.SetItem(1, copy) };
        await using var session = ExcelSdk.FromDocument(book);
        var table = new WorkbookTable(Guid.NewGuid(), "OrdersTable", Range,
            [new("Area"), new("Channel"), new("Product"), new("When"), new("Revenue")]);
        var second = table with
        {
            Id = Guid.NewGuid(), Name = "AnalysisTable",
            FilterColumns = [new(2, new WorksheetValueFilter(["A"]))]
        };
        Edit(session, new SetWorkbookTable(orders.Id, table), new SetWorkbookTable(copy.Id, second));
        WorkbookSlicerConnection[] links =
        [
            new(orders.Id, table.Id, WorkbookSlicerTargetKind.Table),
            new(copy.Id, second.Id, WorkbookSlicerTargetKind.Table)
        ];
        var channel = MemberSlicer("Channel", [.. links], reports[1].Id, "Web", "Partner");
        var region = MemberSlicer("Area", [.. links], reports[1].Id, "North", "South");
        ExcelSdk.SetSlicer(session, channel);
        ExcelSdk.SetSlicer(session, region);
        var workbook = ExcelSdk.GetDocument(session);
        Assert.Equal(new[] { 1, 4, 7, 8, 9 }, new WorkbookCalculation(workbook).GetRowVisibility(orders.Id).FilteredRows.ToArray());
        Assert.Equal(new[] { 1, 3, 4, 5, 7, 8, 9, 10 }, new WorkbookCalculation(workbook).GetRowVisibility(copy.Id).FilteredRows.ToArray());
        Assert.Contains(session.PreviewSave(Format.Xlsx).Notices, notice => notice.Code == "XLS-SLICER-CONNECTION");
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, Format.Xlsx, allowLoss: true);
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("LinkedTables.xlsx"));
        var restored = ExcelSdk.GetDocument(reopened);
        Assert.All(restored.Slicers, slicer => Assert.Equal(links, slicer.Connections.ToArray()));
        var calculation = new WorkbookCalculation(restored);
        Assert.Equal(new[] { 1, 4, 7, 8, 9 }, calculation.GetRowVisibility(orders.Id).FilteredRows.ToArray());
        Assert.Equal(new[] { 1, 3, 4, 5, 7, 8, 9, 10 }, calculation.GetRowVisibility(copy.Id).FilteredRows.ToArray());

        ExcelSdk.DeleteSlicer(reopened, channel.Id);
        ExcelSdk.DeleteSlicer(reopened, region.Id);
        Assert.Empty(new WorkbookCalculation(ExcelSdk.GetDocument(reopened)).GetRowVisibility(orders.Id).FilteredRows);
        Assert.Single(ExcelSdk.GetDocument(reopened).Sheets.Single(sheet => sheet.Id == copy.Id).Tables.Single().FilterColumns);
    }

    [Fact]
    public async Task SlicerAnchorAndTableLinkFollowWorksheetEdits()
    {
        var (book, orders, reports) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        var table = new WorkbookTable(Guid.NewGuid(), "OrdersTable", Range,
            [new("Area"), new("Channel"), new("Product"), new("When"), new("Revenue")]);
        Edit(session, new SetWorkbookTable(orders.Id, table));
        var slicer = MemberSlicer("Channel", [new(orders.Id, table.Id, WorkbookSlicerTargetKind.Table)], reports[0].Id, "Web");
        ExcelSdk.SetSlicer(session, slicer);

        Edit(session, new InsertWorksheetAxis(reports[0].Id, WorksheetAxis.Row, 0, 2));
        Assert.Equal(new CellAddress(4, 5), Assert.Single(ExcelSdk.GetSlicers(session).Single().Views).Anchor.From.Cell);

        Edit(session, new MoveWorksheetRange(orders.Id, Range, reports[1].Id, Range.Start, Guid.NewGuid()));
        var moved = ExcelSdk.GetDocument(session);
        Assert.Equal(reports[1].Id, Assert.Single(moved.Slicers.Single().Connections).SheetId);
        Assert.NotEmpty(new WorkbookCalculation(moved).GetRowVisibility(reports[1].Id).FilteredRows);
        Assert.Empty(new WorkbookCalculation(moved).GetRowVisibility(orders.Id).FilteredRows);
    }

    [Fact]
    public async Task CopiedPivotHasAnIndependentFilterState()
    {
        var (book, orders, reports) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        var links = AddPivots(session, orders, reports);
        ExcelSdk.SetSlicer(session, MemberSlicer("Channel", links[..2], reports[0].Id, "Web"));
        var duplicate = Guid.NewGuid();
        Edit(session, new CopyWorksheet(reports[1].Id, duplicate));
        var pivot = ExcelSdk.GetPivotTables(session, duplicate).Single();
        AssertTotals(session, [.. links, new(duplicate, pivot.Definition.Id, WorkbookSlicerTargetKind.PivotTable)], 180, 180, 550, 550);
    }

    private static WorkbookSlicer MemberSlicer(string field, ImmutableArray<WorkbookSlicerConnection> connections, Guid sheet,
        params string[] values) => new(Guid.NewGuid(), field + "Slicer", field, WorkbookSlicerKind.Members, connections)
        {
            SelectedItems = [.. values.Select(FormulaValue.String)],
            Views = [new(Guid.NewGuid(), sheet, field + "Picker", field, new(new(new(2, 5)))) { Style = "SlicerStyleLight4", Columns = 2 }]
        };

    private static ImmutableArray<WorkbookSlicerConnection> AddPivots(WorksSession session, Worksheet source, Worksheet[] reports)
    {
        var links = ImmutableArray.CreateBuilder<WorkbookSlicerConnection>();
        for (int index = 0; index < reports.Length; index++)
        {
            var report = reports[index];
            var pivot = new WorkbookPivotDefinition(Guid.NewGuid(), "Report" + index, new(source.Id, Range),
                new(3, 1), [index], [], [new(4, WorkbookPivotAggregate.Sum, "Amount")]);
            ExcelSdk.SetPivot(session, report.Id, pivot);
            links.Add(new(report.Id, pivot.Id, WorkbookSlicerTargetKind.PivotTable));
        }
        return links.ToImmutable();
    }

    private static void AssertTotals(WorksSession session, ImmutableArray<WorkbookSlicerConnection> links, params double[] totals)
    {
        var workbook = ExcelSdk.GetDocument(session);
        var calculation = new WorkbookCalculation(workbook);
        for (int index = 0; index < links.Length; index++)
        {
            var link = links[index];
            var pivot = ExcelSdk.GetPivotTables(session, link.SheetId).Single();
            Assert.Equal(FormulaValue.Numeric(totals[index]), calculation.Value(link.SheetId, pivot.Output.End));
        }
    }

    private static void ReplaceChannel(WorksSession session, Guid sheet, string oldName, string name)
    {
        var source = ExcelSdk.GetDocument(session).Sheets.Single(item => item.Id == sheet);
        var cells = source.Cells.Where(pair => pair.Key.Column == 1 && pair.Value.Input == oldName)
            .ToImmutableDictionary(pair => pair.Key, _ => (Cell?)new Cell(name));
        Edit(session, new SetCells(sheet, cells));
    }

    private static void Edit(WorksSession session, params DocumentEdit[] edits) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests.slicer", [.. edits]));

    private static readonly CellRange Range = new(new(0, 0), new(10, 4));

    private static (WorkbookDocument Book, Worksheet Orders, Worksheet[] Reports) Fixture(WorkbookDateSystem system = WorkbookDateSystem.Excel1900)
    {
        string[][] rows =
        [
            ["Area", "Channel", "Product", "When", "Revenue"],
            ["North", "Retail", "A", "2023-11-15", "10"], ["North", "Web", "A", "2024-01-05", "20"],
            ["North", "Web", "B", "2024-02-05", "30"], ["South", "Retail", "B", "2024-02-12", "40"],
            ["South", "Web", "C", "2024-03-01", "50"], ["South", "Partner", "A", "2024-04-30", "60"],
            ["West", "Retail", "B", "2024-06-01", "70"], ["West", "Web", "C", "2024-07-22", "80"],
            ["West", "Partner", "C", "2025-01-02", "90"], ["North", "Partner", "D", "2025-01-31", "100"]
        ];
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < rows.Length; row++)
            for (int column = 0; column < rows[row].Length; column++)
            {
                var text = rows[row][column];
                cells[new(row, column)] = row > 0 && column == 3
                    ? new((DateTime.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToOADate() -
                        (system == WorkbookDateSystem.Excel1904 ? 1462 : 0)).ToString(CultureInfo.InvariantCulture),
                        CellValueKind.Number, new(NumberFormat: CellNumberFormat.Date))
                    : new(text);
            }
        var orders = Worksheet.Create("Orders") with { Cells = cells.ToImmutable() };
        var reports = new[] { Worksheet.Create("Report"), Worksheet.Create("Products"), Worksheet.Create("Unconnected") };
        return (new(Guid.NewGuid(), [orders, .. reports]) { DateSystem = system }, orders, reports);
    }
}
