using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Spreadsheet = DocumentFormat.OpenXml.Spreadsheet;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetFilterTests
{
    [Fact]
    public async Task FiltersDoNotReorderCellsAndSubtotalDistinguishesManuallyHiddenRows()
    {
        var original = Example();
        var first = original.Sheets[0];
        await using var session = ExcelSdk.FromDocument(original);
        Apply(new SetWorksheetFilter(first.Id, Filter()));
        var filtered = ExcelSdk.GetDocument(session);
        Assert.Same(first.Cells, filtered.Sheets[0].Cells);

        var calculation = new WorkbookCalculation(filtered);
        var visibility = calculation.GetRowVisibility(first.Id);
        Assert.True(visibility.IsComplete);
        Assert.Equal([2, 6], visibility.FilteredRows.ToArray());
        Assert.Equal([2, 3, 6], visibility.HiddenRows.ToArray());
        Assert.Equal([0, 1, 4, 5, 7], Enumerable.Range(0, 5).Select(visibility.RowAt).ToArray());
        Assert.Equal(4, visibility.CountBefore(6));
        Assert.Equal(80, calculation.Value(filtered.Sheets[1].Id, Address("A1")).Number);
        Assert.Equal(50, calculation.Value(filtered.Sheets[1].Id, Address("A2")).Number);
        Assert.Equal(230, calculation.Value(filtered.Sheets[1].Id, Address("A3")).Number);

        Apply(new SetWorksheetFilter(first.Id, null));
        var cleared = ExcelSdk.GetDocument(session);
        Assert.Same(first.Cells, cleared.Sheets[0].Cells);
        var restored = new WorkbookCalculation(cleared);
        Assert.Equal([3], restored.GetRowVisibility(first.Id).HiddenRows.ToArray());
        Assert.Equal(220, restored.Value(cleared.Sheets[1].Id, Address("A1")).Number);
        Assert.Equal(190, restored.Value(cleared.Sheets[1].Id, Address("A2")).Number);

        void Apply(DocumentEdit edit) =>
            session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "filter-test", [edit]));
    }

    [Fact]
    public async Task XlsxContainsNativeFilterAndHiddenRowsAndRendersOnlyVisibleContent()
    {
        var original = Example();
        var sheet = original.Sheets[0] with { AutoFilter = Filter() };
        var model = original with { Sheets = original.Sheets.SetItem(0, sheet) };
        await using var session = ExcelSdk.FromDocument(model);
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format);
            output.Position = 0;
            if (format == Format.Xlsx)
            {
                using var inspectStream = new MemoryStream(output.ToArray());
                using var file = SpreadsheetDocument.Open(inspectStream, false);
                Assert.Empty(new OpenXmlValidator().Validate(file));
                var part = Assert.IsType<WorkbookPart>(file.WorkbookPart);
                var worksheet = part.WorksheetParts.First().Worksheet;
                var filter = Assert.Single(worksheet.Elements<Spreadsheet.AutoFilter>());
                Assert.Equal("A1:B7", filter!.Reference!.Value);
                Assert.Equal(2, filter.Elements<Spreadsheet.FilterColumn>().Count());
                Assert.Equal<uint>([3, 4, 7], worksheet.Descendants<Spreadsheet.Row>()
                    .Where(row => row.Hidden?.Value == true).Select(row => row.RowIndex!.Value).ToArray());
                var filterName = Assert.Single(part.Workbook.Descendants<Spreadsheet.DefinedName>());
                Assert.Equal("_xlnm._FilterDatabase", filterName!.Name!.Value);
                Assert.Equal("'Review ''Q4'!$A$1:$B$7", filterName.Text);
            }
            await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("filters" + DocumentStore.Extension(format)));
            var actual = ExcelSdk.GetDocument(reopened);
            Assert.Equal("A1:B7", actual.Sheets[0].AutoFilter!.Range.ToString());
            Assert.Equal([3], actual.Sheets[0].ManuallyHiddenRows.ToArray());
            var filters = actual.Sheets[0].AutoFilter!.Columns;
            Assert.True(Assert.IsType<WorksheetValueFilter>(filters[0].Criteria).IncludeBlank);
            Assert.Equal("90", Assert.IsType<WorksheetComparisonFilter>(filters[1].Criteria).Comparisons[1].Value);
            Assert.Equal([2, 6], new WorkbookCalculation(actual).GetRowVisibility(actual.Sheets[0].Id).FilteredRows.ToArray());
        }

        using var pdf = new MemoryStream();
        await session.ExportAsync(pdf, "Filter proof");
        var bytes = ImmutableArray.CreateRange(pdf.ToArray());
        Assert.NotEmpty(await DocumentOutput.FindPdfAsync(bytes, "Ready"));
        Assert.Empty(await DocumentOutput.FindPdfAsync(bytes, "Hold"));
        Assert.Empty(await DocumentOutput.FindPdfAsync(bytes, "Paused"));
        Assert.Contains(session.PreviewSave(Format.Csv).Notices, notice => notice.Code == "EXPORT-FILTER");
    }

    [Fact]
    public void WorksheetStructureRebasesTheFilterColumnsRangeAndHiddenRows()
    {
        var workbook = Example();
        var sheet = workbook.Sheets[0] with { AutoFilter = Filter() };
        var session = DocumentSession.FromDocument(workbook with { Sheets = workbook.Sheets.SetItem(0, sheet) });
        session.Execute(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Column, 1, 1));
        Assert.Equal("A1:C7", Current().AutoFilter!.Range.ToString());
        Assert.Equal([0, 2], Current().AutoFilter!.Columns.Select(column => column.Column).ToArray());
        session.Execute(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 0, 1));
        Assert.Equal("A2:C8", Current().AutoFilter!.Range.ToString());
        Assert.Equal([4], Current().ManuallyHiddenRows.ToArray());
        session.Execute(new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Column, 2, 1));
        Assert.Single(Current().AutoFilter!.Columns);
        session.Execute(new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 1));
        Assert.Null(Current().AutoFilter);
        Assert.True(session.Undo());
        Assert.Equal("A2:B8", Current().AutoFilter!.Range.ToString());

        Worksheet Current() => ((WorkbookDocument)session.Snapshot.Document).Sheets[0];
    }

    [Fact]
    public async Task TableFiltersKeepIndependentScopesAndRecalculateTotalsInOneUndo()
    {
        var (original, shipments, reviews) = TableExample();
        var source = original.Sheets[0];
        await using var session = ExcelSdk.FromDocument(original);
        Apply(new SetWorkbookTable(source.Id, shipments), new SetWorkbookTable(source.Id, reviews),
            new SetWorksheetFilter(source.Id, new(Area("F20", "F22"), [new(0, new WorksheetValueFilter(["On"]))])));
        ExcelSdk.SetTableFilter(session, source.Id, reviews.Id, [new(0, new WorksheetValueFilter(["Open"]))]);
        var before = Current();
        var oldCalculation = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal(380, oldCalculation.Value(source.Id, Address("D9")).Number);

        var top = new WorksheetRankFilter(2);
        ExcelSdk.SetTableFilter(session, source.Id, shipments.Id, [new(3, top)]);
        Assert.Same(before.Cells, Current().Cells);
        var calculation = oldCalculation.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal([4, 5, 6, 7, 13, 21], calculation.GetRowVisibility(source.Id).FilteredRows.ToArray());
        Assert.Equal(280, calculation.Value(source.Id, Address("D9")).Number);
        Assert.True(calculation.GetRowVisibility(source.Id).IsVisible(8));

        ExcelSdk.SetTableFilter(session, source.Id, shipments.Id,
            [new(1, new WorksheetValueFilter(["East"])), new(3, top)]);
        Assert.Equal(90, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(source.Id, Address("D9")).Number);
        Assert.True(session.Undo());
        Assert.Equal([4, 5, 6, 7, 13, 21], new WorkbookCalculation(ExcelSdk.GetDocument(session)).GetRowVisibility(source.Id).FilteredRows.ToArray());
        ExcelSdk.SetTableFilter(session, source.Id, shipments.Id, []);
        var cleared = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal([13, 21], cleared.GetRowVisibility(source.Id).FilteredRows.ToArray());
        Assert.Equal([5, 13, 21], cleared.GetRowVisibility(source.Id).HiddenRows.ToArray());
        Assert.Equal(380, cleared.Value(source.Id, Address("D9")).Number);
        Assert.True(session.Undo());
        Apply(new InsertWorksheetAxis(source.Id, WorksheetAxis.Row, 4, 1));
        Assert.Equal("A1:D9", ExcelSdk.GetTableFilter(session, source.Id, shipments.Id)!.Range.ToString());
        Assert.Equal(top, ExcelSdk.GetTableFilter(session, source.Id, shipments.Id)!.Columns[0].Criteria);
        Assert.Equal(280, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(source.Id, Address("D10")).Number);
        await using var pdf = new MemoryStream();
        await session.ExportAsync(pdf, "Visible shipments");
        var bytes = ImmutableArray.CreateRange(pdf.ToArray());
        Assert.NotEmpty(await DocumentOutput.FindPdfAsync(bytes, "S-21"));
        Assert.Empty(await DocumentOutput.FindPdfAsync(bytes, "S-24"));

        Worksheet Current() => ExcelSdk.GetDocument(session).Sheets[0];
        void Apply(params DocumentEdit[] edits) =>
            session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "table-filter-test", [.. edits]));
    }

    [Fact]
    public async Task DateGroupsAndRankPercentWriteNativeTableElementsAndRoundTrip()
    {
        var (original, table, _) = TableExample();
        var source = original.Sheets[0];
        await using var session = ExcelSdk.FromDocument(original);
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "test", [new SetWorkbookTable(source.Id, table)]));
        var months = await ExcelSdk.GetFilterDatesAsync(session, source.Id, table.FilterRange, 2, WorksheetFilterDateLevel.Month);
        Assert.True(months.IsComplete);
        Assert.Equal(new[] { new WorksheetFilterDateGroup(2026, 1), new WorksheetFilterDateGroup(2026, 2) }, months.Groups);
        var percent = new WorksheetRankFilter(25, Percent: true);
        ExcelSdk.SetTableFilter(session, source.Id, table.Id, [new(3, percent)]);
        Assert.Equal(100, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(source.Id, Address("D9")).Number);
        var january = new WorksheetValueFilter([]) { DateGroups = [new(2026, 1)] };
        ExcelSdk.SetTableFilter(session, source.Id, table.Id, [new(2, january), new(3, new WorksheetRankFilter(2))]);

        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format);
            data.Position = 0;
            if (format == Format.Xlsx)
            {
                using var copy = new MemoryStream(data.ToArray());
                using var file = SpreadsheetDocument.Open(copy, false);
                Assert.Empty(new OpenXmlValidator().Validate(file));
                var worksheet = file.WorkbookPart!.WorksheetParts.Single();
                Assert.Empty(worksheet.Worksheet!.Elements<Spreadsheet.AutoFilter>());
                var part = worksheet.TableDefinitionParts.Single().Table!;
                var filter = Assert.Single(part.Elements<Spreadsheet.AutoFilter>())!;
                Assert.Equal("A1:D8", filter.Reference!.Value);
                var groups = Assert.Single(filter.Descendants<Spreadsheet.DateGroupItem>());
                Assert.Equal((ushort)2026, groups!.Year!.Value);
                Assert.Equal((ushort)1, groups!.Month!.Value);
                Assert.Equal(Spreadsheet.DateTimeGroupingValues.Month, groups.DateTimeGrouping!.Value);
                var top = Assert.Single(filter.Descendants<Spreadsheet.Top10>());
                Assert.Equal(90, top!.FilterValue!.Value);
            }
            await using var reopened = await ExcelSdk.OpenAsync(data, new WorksOpenOptions("table-filter" + DocumentStore.Extension(format)));
            var book = ExcelSdk.GetDocument(reopened);
            Assert.Equal([5], book.Sheets[0].ManuallyHiddenRows.ToArray());
            Assert.Null(book.Sheets[0].AutoFilter);
            var filterModel = ExcelSdk.GetTableFilter(reopened, source.Id, table.Id)!;
            Assert.Equal(january.DateGroups.ToArray(), Assert.IsType<WorksheetValueFilter>(filterModel.Columns[0].Criteria).DateGroups.ToArray());
            Assert.Equal(280, new WorkbookCalculation(book).Value(source.Id, Address("D9")).Number);
        }
    }

    [Fact]
    public void FilterDatesRespectCellFormatAndTheFictitious1900LeapDay()
    {
        var style = new CellStyle(NumberFormat: CellNumberFormat.Date);
        var sheet = Worksheet.Create("Dates") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(Address("A1"), new("Date"))
                .Add(Address("A2"), new("60", Style: style)).Add(Address("A3"), new("60")).Add(Address("A4"), new("61", Style: style)),
            AutoFilter = new WorksheetFilter(Area("A1", "A4"),
                [new(0, new WorksheetValueFilter([]) { DateGroups = [new(1900, 2, 29)] })])
        };
        var calculation = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        Assert.Equal([2, 3], calculation.GetRowVisibility(sheet.Id).FilteredRows.ToArray());
        Assert.Equal(new[] { new WorksheetFilterDateGroup(1900, 2, 29), new WorksheetFilterDateGroup(1900, 3, 1) },
            calculation.GetFilterDates(sheet.Id, Area("A1", "A4"), 0, WorksheetFilterDateLevel.Day).Groups);
    }

    private static (WorkbookDocument Workbook, WorkbookTable Shipments, WorkbookTable Reviews) TableExample()
    {
        var shipments = new WorkbookTable(Guid.NewGuid(), "Shipments", Area("A1", "D9"),
        [
            new("Batch", TotalsLabel: "Total"), new("District"), new("Date"),
            new("Amount", TotalsFunction: WorkbookTableTotalsFunction.Sum)
        ], HasTotalsRow: true);
        var other = new WorkbookTable(Guid.NewGuid(), "Reviews", Area("A12", "B15"), [new("Status"), new("Review")]);
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        string[] district = ["West", "East", "West", "East", "East", "West", "East"];
        string[] amount = ["100", "90", "90", "70", "50", "20", "10"];
        for (int index = 0; index < district.Length; index++)
        {
            int row = index + 1;
            int serial = new DateOnly(2026, index < 4 ? 1 : 2, row).DayNumber - new DateOnly(1904, 1, 1).DayNumber;
            cells.Add(new(row, 0), new("S-" + (21 + index)));
            cells.Add(new(row, 1), new(district[index]));
            cells.Add(new(row, 2), new(serial.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Style: new CellStyle(NumberFormat: CellNumberFormat.Date)));
            cells.Add(new(row, 3), new(amount[index]));
        }
        cells.Add(Address("A13"), new("Open"));
        cells.Add(Address("A14"), new("Closed"));
        cells.Add(Address("A15"), new("Open"));
        cells.Add(Address("F20"), new("Status"));
        cells.Add(Address("F21"), new("On"));
        cells.Add(Address("F22"), new("Off"));
        var sheet = Worksheet.Create("Dispatch") with { Cells = cells.ToImmutable(), ManuallyHiddenRows = [5] };
        return (new WorkbookDocument(Guid.NewGuid(), [sheet]) { DateSystem = WorkbookDateSystem.Excel1904 }, shipments, other);
    }

    private static CellRange Area(string start, string end) => new(Address(start), Address(end));

    private static WorkbookDocument Example()
    {
        var data = Worksheet.Create("Review 'Q4") with
        {
            Cells = new Dictionary<string, string>
            {
                ["A1"] = "Stage", ["B1"] = "Units", ["A2"] = "Ready", ["B2"] = "10",
                ["A3"] = "Hold", ["B3"] = "20", ["A4"] = "ready", ["B4"] = "30",
                ["B5"] = "40", ["A6"] = "Ready", ["B6"] = "=SUBTOTAL(9,B2:B3)", ["A7"] = "Paused", ["B7"] = "120"
            }.ToImmutableDictionary(item => Address(item.Key), item => new Cell(item.Value)),
            ManuallyHiddenRows = [3]
        };
        var report = Worksheet.Create("Report") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(Address("A1"), new("=SUBTOTAL(9,'Review ''Q4'!B2:B7)"))
                .Add(Address("A2"), new("=SUBTOTAL(109,OFFSET('Review ''Q4'!B1,1,0,6,1))"))
                .Add(Address("A3"), new("=SUM('Review ''Q4'!B2:B7)"))
        };
        return new WorkbookDocument(Guid.NewGuid(), [data, report]);
    }

    private static WorksheetFilter Filter() => new(new CellRange(Address("A1"), Address("B7")),
        [new(0, new WorksheetValueFilter(["Ready"], IncludeBlank: true)),
         new(1, new WorksheetComparisonFilter(
            [new(WorksheetFilterOperator.GreaterOrEqual, "10"), new(WorksheetFilterOperator.Less, "90")], MatchAll: true))]);

    private static CellAddress Address(string text) => CellAddress.TryParse(text, out var address)
        ? address : throw new InvalidOperationException(text);
}
