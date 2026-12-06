using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetPivotCalculatedItemTests
{
    [Fact]
    public async Task NonlinearItemsSolveAtLeafIntersectionsAndCarryIntoTotals()
    {
        var (book, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotCalculatedItem(session, report.Id, definition.Id, 1, "Bundle", "=A*B");
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        var north = preview.Rows.Single(row => row[0].Text == "North" && row[1].Text == "Bundle");
        Assert.Equal(FormulaValue.Numeric(3000), north[2]);
        Assert.Equal(FormulaValue.Numeric(0), north[3]);
        Assert.Equal(FormulaValue.Numeric(7398), preview.Rows[^1][^1]);

        var labelIndex = Array.FindIndex(preview.Rows.ToArray(), row => row[0].Text == "North" && row[1].Text == "Bundle");
        var cell = new CellAddress(preview.Range.Top + labelIndex, preview.Range.Left + 2);
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, cell));
        Assert.Equal(11, ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, preview.Range.End).Records.Length);

        var hidden = new WorkbookPivotAxisOptions { HiddenMembers = [new(1, FormulaValue.String("A"))] };
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, hidden);
        preview = ExcelSdk.PreviewPivot(session, report.Id, ExcelSdk.GetPivotTables(session, report.Id).Single().Definition);
        Assert.DoesNotContain(preview.Rows, row => row[1].Text == "A");
        Assert.Equal(FormulaValue.Numeric(7188), preview.Rows[^1][^1]);
    }

    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Works)]
    public async Task SolveOrderAndPhysicalRecordsSurviveRoundTrip(Format format)
    {
        var (book, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotCalculatedItem(session, report.Id, definition.Id, 1, "Bundle", "=A*B");
        ExcelSdk.SetPivotCalculatedItem(session, report.Id, definition.Id, 2, "Channel Total", "=Web*2+Store");
        var table = ExcelSdk.GetPivotTables(session, report.Id).Single();
        Assert.Equal(FormulaValue.Numeric(17944), ExcelSdk.PreviewPivot(session, report.Id, table.Definition).Rows[^1][^1]);
        ExcelSdk.MovePivotCalculatedItem(session, report.Id, definition.Id, 1, 0);
        table = ExcelSdk.GetPivotTables(session, report.Id).Single();
        Assert.Equal(FormulaValue.Numeric(38744), ExcelSdk.PreviewPivot(session, report.Id, table.Definition).Rows[^1][^1]);

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format);
        if (format == Format.Xlsx)
        {
            using var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
            Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Microsoft365).Validate(native));
        }
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("CalculatedItems" + DocumentStore.Extension(format)));
        var restored = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
        Assert.Equal(table.Definition.CalculatedItems.ToArray(), restored.Definition.CalculatedItems.ToArray());
        Assert.Equal(11, restored.Cache.Records.Length);
        Assert.All(restored.Cache.Records, row => Assert.Equal(5, row.Values.Length));
        Assert.Equal(FormulaValue.Numeric(38744), ExcelSdk.PreviewPivot(reopened, report.Id, restored.Definition).Rows[^1][^1]);
    }

    [Fact]
    public async Task CountSupportsFractionalCalculatedItemsAndChecksNamedDependencies()
    {
        var (book, report, definition) = Fixture(WorkbookPivotAggregate.Count);
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotCalculatedItem(session, report.Id, definition.Id, 1, "Bundle", "=A+B/2");
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        var north = preview.Rows.Single(row => row[0].Text == "North" && row[1].Text == "Bundle");
        Assert.Equal(FormulaValue.Numeric(2.5), north[2]);
        Assert.Equal(FormulaValue.Numeric(17.5), preview.Rows[^1][^1]);

        ExcelSdk.SetPivotCalculatedItem(session, report.Id, definition.Id, 1, "Adjusted", "=Bundle+B");
        long revision = session.GetSnapshot().Revision;
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotCalculatedItem(session, report.Id, definition.Id, 1, "Bundle", "=Adjusted"));
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotCalculatedItem(session, report.Id, definition.Id, 1, "Bundle", null));
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotCalculatedItem(session, report.Id, definition.Id, 1, "Bundle", "=Channel[Web]"));
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotCalculatedItem(session, report.Id, definition.Id, 1, "Bundle", "=Missing"));
        Assert.Equal(revision, session.GetSnapshot().Revision);
        Assert.True(session.Undo());
        Assert.Single(ExcelSdk.GetPivotTables(session, report.Id).Single().Definition.CalculatedItems);
    }

    [Fact]
    public async Task MixedDateGroupsAndCalculatedItemsKeepAnEditableWorksFileAndAnExplicitExcelCopy()
    {
        var (book, report, definition) = Fixture();
        var orders = book.Sheets[0];
        var cells = orders.Cells.Add(new CellAddress(0, 5), new Cell("Order Date"));
        for (int row = 1; row <= 11; row++)
            cells = cells.Add(new CellAddress(row, 5), new Cell("45292", CellValueKind.Number, new(NumberFormat: CellNumberFormat.Date)));
        book = book with { Sheets = book.Sheets.SetItem(0, orders with { Cells = cells }) };
        definition = definition with { Source = definition.Source with { Range = new(new(0, 0), new(11, 5)) } };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotCalculatedItem(session, report.Id, definition.Id, 1, "Bundle", "=A*B");
        ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 5, new([WorkbookPivotDateUnit.Years]));
        var table = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var value = ExcelSdk.GetDocument(session).Sheets.Single(sheet => sheet.Id == report.Id).Cells[table.Output.End].Input;

        var plan = session.PreviewSave(Format.Xlsx);
        Assert.True(plan.RequiresConfirmation);
        Assert.Contains(plan.Notices, notice => notice.Code == "XLS-PIVOT-GROUPED-CALCULATED-ITEM");
        using var native = new MemoryStream();
        await session.SaveCopyAsync(native, Format.Xlsx, allowLoss: true);
        native.Position = 0;
        await using var fixedCopy = await ExcelSdk.OpenAsync(native, new WorksOpenOptions("GroupedItems.xlsx"));
        var exported = ExcelSdk.GetDocument(fixedCopy).Sheets.Single(sheet => sheet.Id == report.Id);
        Assert.Empty(exported.PivotTables);
        Assert.Equal(value, exported.Cells[table.Output.End].Input);

        using var works = new MemoryStream();
        await session.SaveCopyAsync(works, Format.Works);
        works.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(works, new WorksOpenOptions("GroupedItems.jwork"));
        var restored = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
        Assert.Single(restored.Definition.CalculatedItems);
        Assert.Single(restored.Definition.DateGroups);
    }

    private static (WorkbookDocument Book, Worksheet Report, WorkbookPivotDefinition Definition) Fixture(
        WorkbookPivotAggregate aggregate = WorkbookPivotAggregate.Sum)
    {
        string[][] data =
        [
            ["Area", "Product", "Channel", "Sales", "Cost"],
            ["North", "A", "Web", "20", "10"], ["North", "A", "Web", "80", "30"],
            ["North", "B", "Web", "30", "20"], ["North", "B", "Store", "70", "15"],
            ["South", "A", "Web", "10", "1"], ["South", "A", "Store", "100", "9"],
            ["South", "B", "Store", "20", "5"], ["South", "B", "Store", "20", "2"],
            ["South", "Big Box", "Web", "8", "2"], ["South", "Big Box", "Store", "0", "2"],
            ["West", "B", "Store", "40", "3"]
        ];
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < data.Length; row++)
            for (int column = 0; column < data[row].Length; column++) cells.Add(new(row, column), new(data[row][column]));
        var orders = Worksheet.Create("Orders") with { Cells = cells.ToImmutable() };
        var report = Worksheet.Create("Report");
        var definition = new WorkbookPivotDefinition(Guid.NewGuid(), "CalculatedItems", new(orders.Id, new(new(0, 0), new(11, 4))),
            new(0, 0), [0, 1], [2], [new(3, aggregate, "Revenue")])
        {
            ReportLayout = WorkbookPivotReportLayout.Uniform(WorkbookPivotReportForm.Tabular, [0, 1], true)
        };
        return (new(Guid.NewGuid(), [orders, report]), report, definition);
    }
}
