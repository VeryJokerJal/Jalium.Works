using System.Collections.Immutable;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public class WorksheetPivotMissingMembersTests
{
    [Fact]
    public async Task RefreshKeepsNewestMissingMembersWithinLimitWithoutAddingSourceRows()
    {
        var (book, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotMissingItems(session, report.Id, definition.Id, 1, [1]);
        ReplaceProducts(session, definition, "Fresh A", "Fresh B");
        ExcelSdk.RefreshPivot(session, report.Id, definition.Id);

        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        var a = FormulaValue.String("A");
        Assert.Equal(new WorkbookPivotMember(1, a), Assert.Single(pivot.Cache.RetainedMembers));
        Assert.DoesNotContain(a, WorkbookPivots.MembersFor(pivot.Cache, 1));
        Assert.Contains(a, WorkbookPivots.MembersFor(pivot.Cache, 1, includeMissing: true));
        var preview = ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition);
        var northA = preview.Rows.Single(row => row[0].Text == "North" && row[1] == a);
        Assert.All(northA.Skip(2), value => Assert.Equal(FormulaValue.Blank, value));
        Assert.Equal(FormulaValue.Numeric(150), preview.Rows[^1][^1]);
        Assert.Equal(6, ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, preview.Range.End).Records.Length);
        int line = preview.Rows.IndexOf(northA);
        Assert.Empty(ExcelSdk.DrillDownPivot(session, report.Id, definition.Id,
            new(preview.Range.Top + line, preview.Range.Right)).Records);

        ReplaceProducts(session, definition, "Later A", "Later B");
        ExcelSdk.RefreshPivot(session, report.Id, definition.Id);
        Assert.Equal(new WorkbookPivotMember(1, FormulaValue.String("Fresh A")),
            Assert.Single(ExcelSdk.GetPivotTables(session, report.Id).Single().Cache.RetainedMembers));

        ExcelSdk.SetPivotMissingItems(session, report.Id, definition.Id, 0, [1]);
        Assert.Single(ExcelSdk.GetPivotTables(session, report.Id).Single().Cache.RetainedMembers);
        ExcelSdk.RefreshPivot(session, report.Id, definition.Id);
        Assert.Empty(ExcelSdk.GetPivotTables(session, report.Id).Single().Cache.RetainedMembers);
        Assert.True(session.Undo());
        Assert.Single(ExcelSdk.GetPivotTables(session, report.Id).Single().Cache.RetainedMembers);
    }

    [Fact]
    public async Task MissingDetailValuesStayBlankThroughCountValueFiltersAndColumnGroups()
    {
        var (book, report, definition) = Fixture();
        definition = definition with
        {
            ColumnFields = [2, 4],
            Measures = [new(3, WorkbookPivotAggregate.Count, "Count of Amount")],
            AxisOptions = new() { ShowItemsWithoutData = [1, 4] }
        };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var first = ExcelSdk.PreviewPivot(session, report.Id, definition);
        Assert.Equal(7, first.Rows[0].Length);
        Assert.Equal(FormulaValue.Blank, first.Rows.Single(row => row[0].Text == "North" && row[1].Text == "C")[^1]);
        Assert.Equal(FormulaValue.Numeric(1), first.Rows.Single(row => row[0].Text == "South" && row[1].Text == "A")[^1]);
        Assert.Equal(FormulaValue.Numeric(6), first.Rows[^1][^1]);

        var filter = new WorkbookPivotValueFilter(1, "Count of Amount", WorkbookPivotFilterOperator.Greater, 0);
        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, definition.AxisOptions with { ValueFilters = [filter] });
        var positive = ExcelSdk.PreviewPivot(session, report.Id, ExcelSdk.GetPivotTables(session, report.Id).Single().Definition);
        Assert.DoesNotContain(positive.Rows, row => row[0].Text == "North" && row[1].Text == "C");
        Assert.Equal(FormulaValue.Numeric(6), positive.Rows[^1][^1]);

        ExcelSdk.SetPivotAxisOptions(session, report.Id, definition.Id, definition.AxisOptions with
        {
            ValueFilters = [filter with { Operator = WorkbookPivotFilterOperator.GreaterOrEqual }]
        });
        var nonnegative = ExcelSdk.PreviewPivot(session, report.Id, ExcelSdk.GetPivotTables(session, report.Id).Single().Definition);
        Assert.Contains(nonnegative.Rows, row => row[0].Text == "North" && row[1].Text == "C" && row[^1].Kind == FormulaValueKind.Blank);
        Assert.Equal(FormulaValue.Numeric(6), nonnegative.Rows[^1][^1]);
    }

    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Works)]
    public async Task MissingHistoryAndCalendarBinsSurviveReopen(Format format)
    {
        var (book, report, definition) = Fixture();
        definition = definition with
        {
            RowFields = [4, 1], ColumnFields = [],
            ReportLayout = WorkbookPivotReportLayout.Uniform(WorkbookPivotReportForm.Tabular, [4, 1], true)
        };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ExcelSdk.SetPivotDateGrouping(session, report.Id, definition.Id, 4, new([WorkbookPivotDateUnit.Months]));
        var grouped = ExcelSdk.GetPivotTables(session, report.Id).Single().Definition;
        ExcelSdk.SetPivotMissingItems(session, report.Id, definition.Id, 1, [grouped.RowFields[0], 1]);
        ReplaceProducts(session, definition, "Fresh A", "Fresh B");
        ExcelSdk.RefreshPivot(session, report.Id, definition.Id);

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format);
        if (format == Format.Xlsx)
        {
            using var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(native));
        }
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Missing" + DocumentStore.Extension(format)));
        var pivot = Assert.Single(ExcelSdk.GetPivotTables(reopened, report.Id));
        Assert.Equal(1, pivot.Definition.MissingItemsLimit);
        Assert.Equal(new[] { 1, grouped.RowFields[0] }, pivot.Definition.AxisOptions!.ShowItemsWithoutData.Order().ToArray());
        Assert.Equal(new WorkbookPivotMember(1, FormulaValue.String("A")), Assert.Single(pivot.Cache.RetainedMembers));
        var output = ExcelSdk.PreviewPivot(reopened, report.Id, pivot.Definition);
        int february = Array.FindIndex(output.Rows.ToArray(), row => row[0].Text == "2月");
        Assert.True(february > 0);
        var februaryRows = output.Rows.Skip(february).TakeWhile((row, index) => index == 0 || row[0] == FormulaValue.Blank);
        Assert.Contains(februaryRows, row => row[1].Text == "A" && row[^1] == FormulaValue.Blank);
        Assert.Equal(FormulaValue.Numeric(150), output.Rows[^1][^1]);
    }

    [Fact]
    public async Task PurgingAMissingReportFilterRestoresAllSourceRecords()
    {
        var (book, report, definition) = Fixture();
        definition = definition with
        {
            RowFields = [0],
            ReportLayout = WorkbookPivotReportLayout.Uniform(WorkbookPivotReportForm.Tabular, [0], true),
            Filters = [new(1, FormulaValue.String("A"))]
        };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.SetPivot(session, report.Id, definition);
        ReplaceProducts(session, definition, "Fresh A", "Fresh B");
        ExcelSdk.RefreshPivot(session, report.Id, definition.Id);
        var pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        Assert.Equal(FormulaValue.String("A"), Assert.Single(pivot.Definition.Filters).Member);
        Assert.Equal(FormulaValue.Blank, ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition).Rows[^1][^1]);

        ExcelSdk.SetPivotMissingItems(session, report.Id, definition.Id, 0, []);
        ExcelSdk.RefreshPivot(session, report.Id, definition.Id);
        pivot = ExcelSdk.GetPivotTables(session, report.Id).Single();
        Assert.True(Assert.Single(pivot.Definition.Filters).AllMembers);
        Assert.Equal(FormulaValue.Numeric(150), ExcelSdk.PreviewPivot(session, report.Id, pivot.Definition).Rows[^1][^1]);
    }

    private static void ReplaceProducts(WorksSession session, WorkbookPivotDefinition definition, string a, string b)
    {
        var updates = new Dictionary<CellAddress, Cell?>
        {
            [new(1, 1)] = new(a), [new(2, 1)] = new(b), [new(3, 1)] = new(a),
            [new(5, 1)] = new(b), [new(6, 1)] = new(b)
        };
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests.pivot-missing",
            [new SetCells(definition.Source.SheetId, updates.ToImmutableDictionary())]));
    }

    private static (WorkbookDocument Book, Worksheet Report, WorkbookPivotDefinition Definition) Fixture()
    {
        string[][] values =
        [
            ["Area", "Product", "Channel", "Revenue", "When"],
            ["North", "A", "Web", "10", "45300"], ["North", "B", "Store", "20", "45300"],
            ["South", "A", "Store", "0", "45361"], ["South", "C", "Web", "30", "45361"],
            ["West", "B", "Store", "40", "45361"], ["West", "B", "Store", "50", "45361"]
        ];
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < values.Length; row++)
            for (int column = 0; column < values[row].Length; column++)
                cells.Add(new(row, column), row > 0 && column == 4
                    ? new(values[row][column], CellValueKind.Number, new(NumberFormat: CellNumberFormat.Date))
                    : new(values[row][column]));
        var source = Worksheet.Create("Orders") with { Cells = cells.ToImmutable() };
        var report = Worksheet.Create("Report");
        var definition = new WorkbookPivotDefinition(Guid.NewGuid(), "MissingItems", new(source.Id, new(new(0, 0), new(6, 4))),
            new(1, 1), [0, 1], [2], [new(3, WorkbookPivotAggregate.Sum, "Amount")])
        {
            ReportLayout = WorkbookPivotReportLayout.Uniform(WorkbookPivotReportForm.Tabular, [0, 1], true)
        };
        return (new(Guid.NewGuid(), [source, report]), report, definition);
    }
}
