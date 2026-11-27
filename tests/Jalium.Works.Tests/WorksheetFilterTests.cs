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
