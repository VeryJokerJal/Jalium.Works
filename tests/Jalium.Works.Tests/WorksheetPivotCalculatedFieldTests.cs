using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetPivotCalculatedFieldTests
{
    [Fact]
    public async Task AFormulaUsesSumsAtEachIntersectionAndItsOwnGrandTotal()
    {
        var (book, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Margin", "=(Sales-'Unit Cost')/Sales");
        var table = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, table.Definition);
        var north = preview.Rows.Single(row => row[0] == FormulaValue.String("North"));
        var south = preview.Rows.Single(row => row[0] == FormulaValue.String("South"));
        Assert.Equal(0.61, north[2].Number, 13);
        Assert.Equal(0.65, north[^1].Number, 13);
        Assert.Equal(FormulaValue.Error("#DIV/0!"), south[2]);
        Assert.Equal(131d / 190, preview.Rows[^1][^1].Number, 13);

        var cells = ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, preview.Range.End);
        Assert.Equal(new[] { "Region", "Channel", "Sales", "Unit Cost", "Occurred" }, cells.Fields.ToArray());
        Assert.Equal(4, cells.Records.Length);
        Assert.Equal(cells.Fields.Length, cells.Records[0].Values.Length);

        ExcelSdk.SetPivotValueDisplay(session, report.Id, definition.Id, 1, WorkbookPivotValueDisplay.PercentOfGrandTotal);
        table = ExcelSdk.GetPivotTables(session, report.Id).Single();
        preview = ExcelSdk.PreviewPivot(session, report.Id, table.Definition);
        Assert.Equal(0.65 / (131d / 190), preview.Rows.Single(row => row[0] == FormulaValue.String("North"))[^1].Number, 13);
        Assert.Equal(FormulaValue.Numeric(1), preview.Rows[^1][^1]);
    }

    [Fact]
    public async Task CalculatedFieldUpdatesAreAtomicAndRejectMissingOrCyclicOperands()
    {
        var (book, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Gross Profit", "=Sales-'Unit Cost'", addToValues: false);
        ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Adjusted", "=IFERROR('Gross Profit'/Sales, 0)");
        var table = ExcelSdk.GetPivotTables(session, report.Id).Single();
        long revision = session.GetSnapshot().Revision;
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Gross Profit", "=Adjusted"));
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Gross Profit", null));
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Gross Profit", "=Orders!C2"));
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Gross Profit", "=INDIRECT(\"A1\")"));
        Assert.Throws<WorksheetPivotException>(() => ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Sales", "=1"));
        Assert.Equal(revision, session.GetSnapshot().Revision);
        var fieldCache = ExcelSdk.GetPivotFieldCache(session, report.Id, definition.Id);
        var moveToRows = new PivotFieldMove(new(PivotFieldArea.Source, 5), new(PivotFieldArea.Row, 0));
        Assert.Throws<WorksheetPivotException>(() => PivotFieldLayout.From(table.Definition).Move(fieldCache, moveToRows, out _));

        ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Adjusted", "=ROUND('Gross Profit' * 0.9, 1)");
        var updated = ExcelSdk.GetPivotTables(session, report.Id).Single();
        Assert.Equal(117.9, ExcelSdk.PreviewPivot(session, report.Id, updated.Definition).Rows[^1][^1].Number, 13);
        Assert.True(session.Undo());
        table = ExcelSdk.GetPivotTables(session, report.Id).Single();
        Assert.Equal(131d / 190, ExcelSdk.PreviewPivot(session, report.Id, table.Definition).Rows[^1][^1].Number, 13);
        ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Adjusted", null);
        ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Gross Profit", null);
        Assert.Empty(ExcelSdk.GetPivotTables(session, report.Id).Single().Definition.CalculatedFields);
    }

    [Fact]
    public async Task CalculatedFieldsParticipateInDateLayoutsSortsAndValueFilters()
    {
        var (book, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Margin", "=1-'Unit Cost'/Sales");
        var current = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var grouped = WorkbookPivots.ConfigureDateGrouping(current.Definition, current.Cache, 4,
            new([WorkbookPivotDateUnit.Years, WorkbookPivotDateUnit.Months]));
        Assert.Equal(7, grouped.Measures[1].Field);
        Assert.Equal("Margin", WorkbookPivots.LayoutCache(grouped, current.Cache).Fields[7]);
        var restored = WorkbookPivots.ConfigureDateGrouping(grouped, current.Cache, 4, null);
        Assert.Equal(5, restored.Measures[1].Field);

        var rules = new WorkbookPivotAxisOptions
        {
            Sorts = [new(0, WorkbookPivotSortDirection.Descending) { Measure = "Sum of Margin" }],
            ValueFilters = [new(0, "Sum of Margin", WorkbookPivotFilterOperator.Greater, 0.66)]
        };
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, rules);
        var filtered = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var result = ExcelSdk.PreviewPivot(session, report.Id, filtered.Definition);
        Assert.DoesNotContain(result.Rows, row => row[0] == FormulaValue.String("North"));
        Assert.Equal(0.8, result.Rows[^1][^1].Number, 13);
    }

    [Fact]
    public async Task AcrossColumnTotalsRetainErrorsFromTheDisplayedRowGroups()
    {
        var (book, report, definition) = Fixture();
        var source = book.Sheets[0];
        var cells = source.Cells.AddRange(new Dictionary<CellAddress, Cell>
        {
            [new(5, 0)] = new("North"), [new(5, 1)] = new("Web"), [new(5, 2)] = new("0"),
            [new(5, 3)] = new("0"), [new(5, 4)] = new("45500", Style: new(NumberFormat: CellNumberFormat.Date))
        });
        book = book with { Sheets = book.Sheets.SetItem(0, source with { Cells = cells }) };
        definition = definition with
        {
            Source = definition.Source with { Range = new(new(0, 0), new(5, 4)) }, RowFields = [0, 4],
            ReportLayout = WorkbookPivotReportLayout.Uniform(WorkbookPivotReportForm.Tabular, [0, 4], true,
                WorkbookPivotSubtotalPosition.Bottom)
        };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Ratio", "=1/Sales");
        var expanded = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var preview = ExcelSdk.PreviewPivot(session, report.Id, expanded.Definition);
        Assert.Equal(FormulaValue.Numeric(0.01), preview.Rows[^1][3]);
        Assert.Equal(FormulaValue.Error("#DIV/0!"), preview.Rows[^1][^1]);
        Assert.Contains(preview.Rows, row => row[0].Text == "North Total" && row[^1].Kind == FormulaValueKind.Error);

        ExcelSdk.SetPivotMemberDetails(session, report.Id, definition.Id, 0, FormulaValue.String("North"), expanded: false);
        var collapsed = ExcelSdk.GetPivotTables(session, report.Id).Single();
        preview = ExcelSdk.PreviewPivot(session, report.Id, collapsed.Definition);
        Assert.Equal(FormulaValue.Numeric(1d / 190), preview.Rows[^1][^1]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task XlsxKeepsGrandTotalsOnTheirActualAxes(bool across, bool down)
    {
        var (book, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition with { RowTotals = across, ColumnTotals = down });
        ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Ratio", "=1/Sales");
        var expected = ExcelSdk.GetPivotTables(session, report.Id).Single();
        using var buffer = new MemoryStream();
        await session.SaveCopyAsync(buffer, Format.Xlsx);
        await Check();
        buffer.Position = 0;
        using (var native = SpreadsheetDocument.Open(buffer, true))
        {
            var pivot = native.WorkbookPart!.WorksheetParts.SelectMany(sheet => sheet.PivotTableParts).Single().PivotTableDefinition!;
            Assert.Equal(across, pivot.ColumnGrandTotals!.Value);
            Assert.Equal(down, pivot.RowGrandTotals!.Value);
            pivot.ColumnGrandTotals = down;
            pivot.RowGrandTotals = across;
            pivot.Save();
        }
        await Check();

        async Task Check()
        {
            using var input = new MemoryStream(buffer.ToArray());
            await using var reopened = await ExcelSdk.OpenAsync(input, new WorksOpenOptions("Totals.xlsx"));
            var restored = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
            Assert.Equal(across, restored.Definition.RowTotals);
            Assert.Equal(down, restored.Definition.ColumnTotals);
            Assert.Equal(expected.Output, restored.Output);
        }
    }

    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Works)]
    public async Task SavedReportsKeepTheDependencyAndPhysicalCacheAcrossARefresh(Format format)
    {
        var (book, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Gross Profit", "=Sales-'Unit Cost'", addToValues: false);
        ExcelSdk.SetPivotCalculatedField(session, report.Id, definition.Id, "Return", "=IFERROR('Gross Profit'/Sales,0)");
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format);
        if (format == Format.Xlsx)
        {
            using var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
            Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Microsoft365).Validate(native));
        }
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Calculated" + DocumentStore.Extension(format)));
        var table = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
        Assert.Equal(new[] { "Gross Profit", "Return" }, table.Definition.CalculatedFields.Select(field => field.Name));
        Assert.Equal(5, table.Cache.Fields.Length);
        Assert.All(table.Cache.Records, record => Assert.Equal(5, record.Values.Length));
        var current = reopened.GetSnapshot();
        var source = ExcelSdk.GetDocument(reopened).Sheets[0].Id;
        reopened.ApplyCommands(new(reopened.DocumentId, current.Revision, Guid.NewGuid(), "test.pivot",
            [new SetCells(source, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 2), new Cell("110")))]));
        Assert.Equal(131d / 190, ExcelSdk.PreviewPivot(reopened, report.Id, table.Definition).Rows[^1][^1].Number, 13);
        ExcelSdk.RefreshPivot(reopened, report.Id, definition.Id);
        table = ExcelSdk.GetPivotTables(reopened, report.Id).Single();
        Assert.Equal(231d / 290, ExcelSdk.PreviewPivot(reopened, report.Id, table.Definition).Rows[^1][^1].Number, 13);
    }

    private static (WorkbookDocument Workbook, Worksheet Report, WorkbookPivotDefinition Definition) Fixture()
    {
        string[][] source =
        [
            ["Region", "Channel", "Sales", "Unit Cost", "Occurred"], ["North", "Web", "10", "9", "45292"],
            ["North", "Web", "90", "30", "45323"], ["North", "Store", "40", "10", "45352"],
            ["South", "Store", "50", "10", "45658"]
        ];
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < source.Length; row++)
            for (int col = 0; col < source[row].Length; col++)
                cells[new(row, col)] = new(source[row][col], Style: row > 0 && col == 4 ? new(NumberFormat: CellNumberFormat.Date) : null);
        var orders = Worksheet.Create("Orders") with { Cells = cells.ToImmutable() };
        var report = Worksheet.Create("Report");
        var definition = new WorkbookPivotDefinition(Guid.NewGuid(), "MarginByRegion", new(orders.Id, new(new(0, 0), new(4, 4))),
            new(0, 0), [0], [1], [new(2, WorkbookPivotAggregate.Sum, "Revenue")])
        {
            ReportLayout = WorkbookPivotReportLayout.Uniform(WorkbookPivotReportForm.Tabular, [0], true)
        };
        return (new(Guid.NewGuid(), [orders, report]), report, definition);
    }
}
