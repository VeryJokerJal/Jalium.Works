using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Version = DocumentFormat.OpenXml.FileFormatVersions;

namespace Jalium.Works.Tests;

public sealed class WorksheetPivotTests
{
    [Fact]
    public async Task ProjectsTypedGroupsAndWeightedTotalsAndDrillsToOriginalRecords()
    {
        var (document, source, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(document);
        var preview = ExcelSdk.PreviewPivot(session, report.Id, definition);
        Assert.Equal(R("E3", "N8"), preview.Range);
        Assert.Equal(40, preview.ValueAt(A("F5")).Number);
        Assert.Equal(2, preview.ValueAt(A("G5")).Number);
        Assert.Equal(20, preview.ValueAt(A("H5")).Number);
        Assert.Equal(0, preview.ValueAt(A("J5")).Number);
        Assert.Equal("#DIV/0!", preview.ValueAt(A("K5")).Text);
        Assert.Equal("(blank)", preview.ValueAt(A("E7")).Text);
        Assert.Equal(65, preview.ValueAt(A("L8")).Number);
        Assert.Equal(5, preview.ValueAt(A("M8")).Number);
        Assert.Equal(16.25, preview.ValueAt(A("N8")).Number);
        Assert.Empty(ExcelSdk.GetPivotTables(session, report.Id));
        Assert.Equal(0, session.GetSnapshot().Revision);

        ExcelSdk.SetPivot(session, report.Id, definition, 0);
        Assert.Same(source, ExcelSdk.GetDocument(session).Sheets[0]);
        var point = ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, A("F5"));
        Assert.Equal(source.Id, point.SourceSheetId);
        Assert.Equal(new[] { 1, 4 }, point.Records.Select(record => record.Row));
        Assert.Equal(30, point.Records[1].Values[2].Number);
        Assert.Equal(65, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(report.Id, A("A1")).Number);
        var denied = Assert.Throws<WorksSdkException>(() => Edit(session, new SetCells(report.Id,
            ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("F5"), new("wrong")))));
        Assert.Equal("PIVOT_EDIT_CONFLICT", denied.Diagnostic.Code);
        Assert.Equal("F5", denied.Diagnostic.Location);
        Assert.Equal(1, session.GetSnapshot().Revision);
    }

    [Fact]
    public async Task RefreshIsAtomicUsesNewMembersAndPreservesPinnedRevisionAndUndo()
    {
        var (document, source, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(document);
        ExcelSdk.SetPivot(session, report.Id, definition);
        Edit(session, new SetCells(source.Id, new Dictionary<CellAddress, Cell?>
        {
            [A("A8")] = new("West"), [A("B8")] = new("Online"), [A("C8")] = new("80"), [A("D8")] = new("Red")
        }.ToImmutableDictionary()));
        Assert.Equal(65, Report(session, report, "L8").Number);
        Edit(session, new SetCells(report.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("L9"), new("reserved"))));
        var rejected = Assert.Throws<WorksSdkException>(() => ExcelSdk.RefreshPivot(session, report.Id, definition.Id));
        Assert.Equal("PIVOT_EDIT_CONFLICT", rejected.Diagnostic.Code);
        Assert.Equal(3, session.GetSnapshot().Revision);
        Assert.Equal("reserved", Report(session, report, "L9").Text);
        Assert.Equal(R("E3", "N8"), Assert.Single(ExcelSdk.GetPivotTables(session, report.Id)).Output);
        Edit(session, new SetCells(report.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("L9"), null)));
        ExcelSdk.RefreshPivot(session, report.Id, definition.Id, 4);
        Assert.Equal("West", Report(session, report, "E8").Text);
        Assert.Equal(145, Report(session, report, "L9").Number);
        Assert.Equal(145, Report(session, report, "N9").Number * 5);
        Assert.Equal(65, Report(session, report, "L8", revision: 1).Number);
        Assert.True(session.Undo());
        Assert.Equal(R("E3", "N8"), Assert.Single(ExcelSdk.GetPivotTables(session, report.Id)).Output);
        Assert.True(session.Redo());
        Assert.Equal(145, Report(session, report, "L9").Number);
    }

    [Fact]
    public async Task ChangingLayoutAndFiltersKeepsSourceCacheAndReleasesPriorOutput()
    {
        var (document, source, report, definition) = Fixture();
        await using var session = ExcelSdk.FromDocument(document);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var filtered = definition with
        {
            Anchor = A("D10"), RowFields = [1, 0], ColumnFields = [], Measures = [new(2, WorkbookPivotAggregate.Sum)],
            Filters = [new(3, FormulaValue.String("Red"))]
        };
        var preview = ExcelSdk.PreviewPivot(session, report.Id, filtered);
        Assert.Equal(R("D10", "F16"), preview.Range);
        Assert.Equal("Team", preview.ValueAt(A("D10")).Text);
        Assert.Equal("Red", preview.ValueAt(A("E10")).Text);
        ExcelSdk.SetPivot(session, report.Id, filtered);
        Assert.Same(source, ExcelSdk.GetDocument(session).Sheets[0]);
        Assert.Equal(35, Report(session, report, "F16").Number);
        Assert.Equal(FormulaValueKind.Blank, Report(session, report, "F5").Kind);
        var detail = ExcelSdk.DrillDownPivot(session, report.Id, definition.Id, A("F16"));
        Assert.Equal(new[] { 1, 2, 5 }, detail.Records.Select(record => record.Row));
        ExcelSdk.DeletePivot(session, report.Id, definition.Id);
        Assert.Empty(ExcelSdk.GetPivotTables(session, report.Id));
        Assert.Equal(FormulaValueKind.Blank, Report(session, report, "F16").Kind);
        Assert.True(session.Undo());
        Assert.Single(ExcelSdk.GetPivotTables(session, report.Id));
    }

    [Fact]
    public async Task XlsxAndJworkPreserveNativePivotCacheFiltersAndMaterializedValues()
    {
        var (document, source, report, draft) = Fixture();
        var definition = draft with { Filters = [new(3, FormulaValue.String("Red"))] };
        await using var session = ExcelSdk.FromDocument(document);
        ExcelSdk.SetPivot(session, report.Id, definition);
        var original = Assert.Single(ExcelSdk.GetPivotTables(session, report.Id));
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == Format.Xlsx)
            {
                using var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(Version.Microsoft365).Validate(native));
                var pivot = Assert.Single(native.WorkbookPart!.WorksheetParts.SelectMany(part => part.PivotTableParts));
                Assert.Equal("SalesPivot", pivot.PivotTableDefinition!.Name!.Value);
                Assert.NotNull(pivot.PivotTableCacheDefinitionPart?.PivotTableCacheRecordsPart);
                Assert.NotNull(native.WorkbookPart.Workbook!.PivotCaches);
            }
            bytes.Position = 0;
            await using var restored = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Pivot" + DocumentStore.Extension(format)));
            Assert.DoesNotContain(restored.Compatibility, notice => notice.Code == "XLS-PIVOT-LIMITED");
            var copy = ExcelSdk.GetDocument(restored);
            var pivotCopy = Assert.Single(ExcelSdk.GetPivotTables(restored, copy.Sheets[1].Id));
            Assert.Equal(original.Definition.Id, pivotCopy.Definition.Id);
            Assert.Equal(original.Definition.Filters.ToArray(), pivotCopy.Definition.Filters.ToArray());
            Assert.Equal(original.Output, pivotCopy.Output);
            Assert.Equal("north", pivotCopy.Cache.Records[2].Values[0].Text);
            var preview = ExcelSdk.PreviewPivot(restored, copy.Sheets[1].Id, pivotCopy.Definition);
            Assert.Equal(35, preview.ValueAt(A("L8") with { Row = original.Output.Bottom }).Number);
            var details = ExcelSdk.DrillDownPivot(restored, report.Id, definition.Id, A("L8") with { Row = original.Output.Bottom });
            Assert.Equal(source.Id, details.SourceSheetId);
            Assert.Equal(new[] { 1, 2, 5 }, details.Records.Select(record => record.Row));
            Assert.False(ExcelSdk.RefreshPivot(restored, report.Id, definition.Id).Changed);
        }
    }

    private static (WorkbookDocument Book, Worksheet Source, Worksheet Report, WorkbookPivotDefinition Pivot) Fixture()
    {
        var data = new string[,]
        {
            { "Region", "Channel", "Amount", "Team" },
            { "North", "Online", "10", "Red" },
            { "South", "Retail", "20", "Red" },
            { "north", "Retail", "", "Blue" },
            { "North", "Online", "30", "Blue" },
            { "", "Online", "5", "Red" },
            { "South", "Online", "pending", "Blue" }
        };
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int row = 0; row < data.GetLength(0); row++)
            for (int column = 0; column < data.GetLength(1); column++)
                if (data[row, column].Length != 0) cells.Add(new(row, column), new(data[row, column]));
        var source = Worksheet.Create("Source Data") with { Cells = cells.ToImmutable() };
        var report = Worksheet.Create("Report") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(A("A1"), new("=SUM(L5:L7)"))
        };
        var definition = new WorkbookPivotDefinition(Guid.NewGuid(), "SalesPivot", new(source.Id, R("A1", "D8")), A("E3"),
            [0], [1], [new(2, WorkbookPivotAggregate.Sum), new(2, WorkbookPivotAggregate.Count), new(2, WorkbookPivotAggregate.Average)]);
        return (new(Guid.NewGuid(), [source, report]), source, report, definition);
    }

    private static CellAddress A(string address) => CellAddress.TryParse(address, out var result) ? result : throw new ArgumentException(address);
    private static CellRange R(string first, string last) => new(A(first), A(last));
    private static FormulaValue Report(WorksSession session, Worksheet sheet, string address, long? revision = null) =>
        new WorkbookCalculation(ExcelSdk.GetDocument(session, revision)).Value(sheet.Id, A(address));
    private static void Edit(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests.pivot", [edit]));
}
