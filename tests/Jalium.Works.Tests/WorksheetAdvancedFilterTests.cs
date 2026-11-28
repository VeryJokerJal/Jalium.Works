using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Spreadsheet = DocumentFormat.OpenXml.Spreadsheet;

namespace Jalium.Works.Tests;

public sealed class WorksheetAdvancedFilterTests
{
    [Fact]
    public async Task InPlaceFilterCombinesRepeatedHeadersAndPreservesTheAppliedRowsUntilReapplication()
    {
        var (workbook, list, data) = Example();
        await using var session = ExcelSdk.FromDocument(workbook);
        var criterion = new WorksheetRangeAddress(list.Id, Area("F1", "H3"));
        var apply = new ApplyWorksheetAdvancedFilter(list.Id, data, criterion);
        var preview = await ExcelSdk.PreviewAdvancedFilterAsync(session, apply);
        Assert.Equal([5, 6, 7], preview.MatchingRows.ToArray());
        Assert.Equal(7, preview.DataRows);
        ExcelSdk.ApplyAdvancedFilter(session, apply, preview.Revision);
        AssertVisible(session, list.Id, 200, [5, 6, 7]);

        Set(session, list.Id, "H2", new Cell("<=50", CellValueKind.Text));
        AssertVisible(session, list.Id, 200, [5, 6, 7]);
        ExcelSdk.ReapplyAdvancedFilter(session, list.Id);
        AssertVisible(session, list.Id, 80, [6]);
        Assert.True(session.Undo());
        AssertVisible(session, list.Id, 200, [5, 6, 7]);
        ExcelSdk.ClearAdvancedFilter(session, list.Id);
        AssertVisible(session, list.Id, 446, [5, 6, 7, 8, 9, 10, 11]);
        Assert.False(ExcelSdk.GetAdvancedFilter(session, list.Id)!.IsActive);
        Assert.Same(list.Cells[Address("A6")], ExcelSdk.GetDocument(session).Sheets[0].Cells[Address("A6")]);
    }

    [Fact]
    public async Task FormulaConditionsCanUseAnotherSheetAndRebaseWithStructuralEdits()
    {
        var (original, list, range) = Example();
        var rules = Worksheet.Create("Rules' floor");
        rules = rules with { Cells = rules.Cells
            .Add(Address("A1"), new Cell("Rule"))
            .Add(Address("A2"), new Cell("='Allocation'!D6>$B$1"))
            .Add(Address("B1"), new Cell("80")) };
        await using var session = ExcelSdk.FromDocument(original with { Sheets = original.Sheets.Add(rules) });
        Assert.True(WorksheetRangeAddress.TryParse(ExcelSdk.GetDocument(session), list.Id, "'Rules'' floor'!$A$1:$A$2", out var criteria));
        ExcelSdk.ApplyAdvancedFilter(session, new(list.Id, range, criteria));
        AssertVisible(session, list.Id, 181, [9, 11]);
        Commit(session, new InsertWorksheetAxis(list.Id, WorksheetAxis.Row, 0, 1));
        Commit(session, new InsertWorksheetAxis(rules.Id, WorksheetAxis.Column, 0, 1));
        var moved = ExcelSdk.GetAdvancedFilter(session, list.Id)!;
        Assert.Equal("A6:D13", moved.Source.ToString());
        Assert.Equal(new WorksheetRangeAddress(rules.Id, Area("B1", "B2")), moved.Criteria);
        Assert.Equal([6, 7, 8, 9, 11], moved.FilteredRows.ToArray());
        ExcelSdk.ReapplyAdvancedFilter(session, list.Id);
        Assert.Equal(moved.FilteredRows.ToArray(), ExcelSdk.GetAdvancedFilter(session, list.Id)!.FilteredRows.ToArray());
        Commit(session, new DeleteWorksheet(rules.Id));
        Assert.False(ExcelSdk.GetAdvancedFilter(session, list.Id)!.IsActive);
        Assert.Empty(new WorkbookCalculation(ExcelSdk.GetDocument(session)).GetRowVisibility(list.Id).FilteredRows);
    }

    [Fact]
    public async Task ExtractionUsesProjectedDisplayValuesAndConfirmsReplacingAnEarlierResult()
    {
        var (workbook, list, range) = Example();
        var output = Worksheet.Create("Dispatch copy");
        output = output with { Cells = output.Cells.Add(Address("K5"), new Cell("Team"))
            .Add(Address("L5"), new Cell("Score")).Add(Address("M7"), new Cell("unrelated")) };
        await using var session = ExcelSdk.FromDocument(workbook with { Sheets = workbook.Sheets.Add(output) });
        var conditions = new WorksheetRangeAddress(list.Id, Area("F1", "H3"));
        var headers = new WorksheetRangeAddress(output.Id, Area("K5", "L5"));
        var live = new ApplyWorksheetAdvancedFilter(list.Id, range, conditions);
        ExcelSdk.ApplyAdvancedFilter(session, live);
        var copy = live with { CopyTo = headers, UniqueOnly = true };
        var preview = await ExcelSdk.PreviewAdvancedFilterAsync(session, copy);
        Assert.Equal([5, 6], preview.MatchingRows.ToArray());
        Assert.Equal(new WorksheetRangeAddress(output.Id, Area("K5", "L7")), preview.Output);
        ExcelSdk.ApplyAdvancedFilter(session, copy, preview.Revision);
        AssertVisible(session, list.Id, 200, [5, 6, 7]);

        Set(session, list.Id, "D6", new Cell("=60+0", Style: new CellStyle(NumberFormat: CellNumberFormat.Decimal)));
        preview = await ExcelSdk.PreviewAdvancedFilterAsync(session, copy);
        Assert.Equal([5, 6, 7], preview.MatchingRows.ToArray());
        Assert.True(preview.OccupiedCells > 0);
        Assert.Equal("ADVANCED_FILTER_OVERWRITE",
            Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyAdvancedFilter(session, copy, preview.Revision)).Diagnostic.Code);
        Assert.Equal(preview.Revision, session.GetSnapshot().Revision);
        ExcelSdk.ApplyAdvancedFilter(session, copy with { AllowOverwrite = true }, preview.Revision);
        Assert.False(Extracted().Cells[Address("L6")].IsFormula);
        Assert.Equal(CellNumberFormat.Decimal, Extracted().Cells[Address("L6")].Style?.NumberFormat);
        Assert.Equal("60", Extracted().Cells[Address("L8")].Input);

        var smaller = copy with { Criteria = new WorksheetRangeAddress(list.Id, Area("N1", "N2")) };
        Set(session, list.Id, "O1", new Cell("90"));
        var replacement = await ExcelSdk.PreviewAdvancedFilterAsync(session, smaller);
        Assert.Equal([9], replacement.MatchingRows.ToArray());
        Assert.Equal("ADVANCED_FILTER_OVERWRITE",
            Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyAdvancedFilter(session, smaller, replacement.Revision)).Diagnostic.Code);
        ExcelSdk.ApplyAdvancedFilter(session, smaller with { AllowOverwrite = true }, replacement.Revision);
        Assert.Equal("94", Extracted().Cells[Address("L6")].Input);
        Assert.DoesNotContain(Address("L7"), Extracted().Cells.Keys);
        Assert.DoesNotContain(Address("L8"), Extracted().Cells.Keys);
        Assert.Equal("unrelated", Extracted().Cells[Address("M7")].Input);
        AssertVisible(session, list.Id, 200, [5, 6, 7]);
        Assert.True(session.Undo());
        Assert.Equal("60", Extracted().Cells[Address("L8")].Input);
        Assert.True(session.Redo());
        Assert.DoesNotContain(Address("L8"), Extracted().Cells.Keys);

        Worksheet Extracted() => ExcelSdk.GetDocument(session).Sheets[1];
    }

    [Fact]
    public async Task AdvancedFilterWritesExcelBuiltInNamesAndRestoresIndependentManualVisibility()
    {
        var (original, list, range) = Example();
        var sheet = list with { ManuallyHiddenRows = [5, 8] };
        await using var session = ExcelSdk.FromDocument(original with { Sheets = [sheet] });
        var criteria = new WorksheetRangeAddress(sheet.Id, Area("F1", "H3"));
        ExcelSdk.ApplyAdvancedFilter(session, new(sheet.Id, range, criteria, UniqueOnly: true));
        var projection = new WorkbookCalculation(ExcelSdk.GetDocument(session)).GetRowVisibility(sheet.Id);
        Assert.Equal([8, 9, 10, 11], projection.FilteredRows.ToArray());
        Assert.Equal([5, 8, 9, 10, 11], projection.HiddenRows.ToArray());
        foreach (var format in new[] { Format.Works, Format.Xlsx })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            if (format == Format.Xlsx)
            {
                using var duplicate = new MemoryStream(stream.ToArray());
                using var package = SpreadsheetDocument.Open(duplicate, false);
                Assert.Empty(new OpenXmlValidator().Validate(package));
                var part = package.WorkbookPart!;
                var builtIn = part.Workbook!.Descendants<Spreadsheet.DefinedName>().ToDictionary(item => item.Name!.Value!, item => item.Text);
                Assert.Equal("'Allocation'!$A$5:$D$12", builtIn["_xlnm._FilterDatabase"]);
                Assert.Equal("'Allocation'!$F$1:$H$3", builtIn["_xlnm.Criteria"]);
                var xml = part.WorksheetParts.Single().Worksheet!;
                Assert.True(xml.SheetProperties!.FilterMode!.Value);
                Assert.Empty(xml.Elements<Spreadsheet.AutoFilter>());
            }
            await using var reopened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("allocation" + DocumentStore.Extension(format)));
            var restored = ExcelSdk.GetAdvancedFilter(reopened, sheet.Id)!;
            Assert.True(restored.IsActive);
            Assert.True(restored.UniqueOnly);
            Assert.Equal([8, 9, 10, 11], restored.FilteredRows.ToArray());
            AssertVisible(reopened, sheet.Id, 140, [6, 7]);
            ExcelSdk.ClearAdvancedFilter(reopened, sheet.Id);
            Assert.Equal([5, 8], new WorkbookCalculation(ExcelSdk.GetDocument(reopened)).GetRowVisibility(sheet.Id).HiddenRows.ToArray());
        }
        await using var pdf = new MemoryStream();
        await session.ExportAsync(pdf, "Allocation");
        Assert.NotEmpty(await DocumentOutput.FindPdfAsync(ImmutableArray.CreateRange(pdf.ToArray()), "A-02"));
        Assert.Empty(await DocumentOutput.FindPdfAsync(ImmutableArray.CreateRange(pdf.ToArray()), "A-05"));
    }

    [Fact]
    public async Task StandardXlsxFilterUsesSavedVisibilityUntilExplicitReapply()
    {
        var (workbook, sheet, range) = Example();
        await using var session = ExcelSdk.FromDocument(workbook);
        var criteria = new WorksheetRangeAddress(sheet.Id, Area("N1", "N2"));
        ExcelSdk.ApplyAdvancedFilter(session, new(sheet.Id, range, criteria));
        Set(session, sheet.Id, "O1", new Cell("90"));
        using var data = new MemoryStream();
        await session.SaveCopyAsync(data, Format.Xlsx);
        data.Position = 0;
        using (var zip = new ZipArchive(data, ZipArchiveMode.Update, leaveOpen: true))
        {
            var relationships = zip.GetEntry("xl/worksheets/_rels/sheet1.xml.rels")!;
            using (var xml = relationships.Open())
            {
                var value = XDocument.Load(xml);
                value.Root!.Elements().Single(node => (string?)node.Attribute("Id") == "rIdWorksAdvancedFilter").Remove();
                xml.SetLength(0);
                xml.Position = 0;
                value.Save(xml);
            }
            zip.GetEntry("xl/jalium/advanced-filter1.xml")!.Delete();
        }
        data.Position = 0;
        await using var imported = await ExcelSdk.OpenAsync(data, new WorksOpenOptions("native-advanced.xlsx"));
        AssertVisible(imported, sheet.Id, 181, [9, 11]);
        ExcelSdk.ReapplyAdvancedFilter(imported, sheet.Id);
        AssertVisible(imported, sheet.Id, 94, [9]);
    }

    [Fact]
    public async Task AnEarlierExtractionCanBeUsedAsTheNewDataSource()
    {
        var (workbook, sheet, range) = Example();
        await using var session = ExcelSdk.FromDocument(workbook);
        Set(session, sheet.Id, "K5", new Cell("Team"));
        Set(session, sheet.Id, "L5", new Cell("Score"));
        var rangeToCopy = new ApplyWorksheetAdvancedFilter(sheet.Id, range,
            new WorksheetRangeAddress(sheet.Id, Area("F1", "H3")),
            new WorksheetRangeAddress(sheet.Id, Area("K5", "L5")));
        ExcelSdk.ApplyAdvancedFilter(session, rangeToCopy);
        ExcelSdk.ApplyAdvancedFilter(session, new(sheet.Id, Area("K5", "L8"), UniqueOnly: true));
        using var data = new MemoryStream();
        await session.SaveCopyAsync(data, Format.Xlsx);
        data.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(data, new WorksOpenOptions("extract-filter.xlsx"));
        var filter = ExcelSdk.GetAdvancedFilter(restored, sheet.Id)!;
        Assert.True(filter.IsActive);
        Assert.Equal([7], filter.FilteredRows.ToArray());
        Assert.Equal(new WorksheetRangeAddress(sheet.Id, Area("K5", "L5")), filter.ExtractHeaders);
    }

    private static (WorkbookDocument Book, Worksheet Sheet, CellRange Source) Example()
    {
        var sheet = Worksheet.Create("Allocation");
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        string[] headers = ["Ticket", "Team", "Stage", "Score"];
        for (int column = 0; column < headers.Length; column++)
            cells[new(4, column)] = new(headers[column]);
        string[] teams = ["East", "West", "East", "West", "East", "East", "South"];
        string[] stages = ["Now", "Next", "Now", "Next", "Hold", "Now", "Hold"];
        string[] scores = ["60", "80", "60", "35", "94", "30", "87"];
        for (int index = 0; index < scores.Length; index++)
        {
            cells[new(index + 5, 0)] = new($"A-{index + 1:D2}");
            cells[new(index + 5, 1)] = new(teams[index]);
            cells[new(index + 5, 2)] = new(stages[index]);
            cells[new(index + 5, 3)] = new(scores[index]);
        }
        foreach (var (address, input) in new Dictionary<string, string>
        {
            ["F1"] = "Team", ["G1"] = "Score", ["H1"] = "Score", ["F2"] = "=\"=East\"", ["G2"] = ">40", ["H2"] = "<=90",
            ["F3"] = "=\"=West\"", ["G3"] = ">=70", ["N1"] = "Score over floor", ["N2"] = "=D6>$O$1",
            ["O1"] = "80", ["O5"] = "=SUBTOTAL(109,D6:D12)"
        })
            cells[Address(address)] = new(input);
        sheet = sheet with { Cells = cells.ToImmutable() };
        return (new WorkbookDocument(Guid.NewGuid(), [sheet]), sheet, Area("A5", "D12"));
    }

    private static void AssertVisible(WorksSession session, Guid sheet, double total, int[] expected)
    {
        var calculation = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        var rows = calculation.GetRowVisibility(sheet);
        Assert.Equal(expected, Enumerable.Range(5, 7).Where(rows.IsVisible).ToArray());
        Assert.Equal(total, calculation.Value(sheet, Address("O5")).Number);
    }

    private static void Set(WorksSession session, Guid sheet, string address, Cell value) =>
        Commit(session, new SetCells(sheet, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address(address), value)));
    private static void Commit(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "advanced-filter-test", [edit]));
    private static CellRange Area(string first, string last) => new(Address(first), Address(last));
    private static CellAddress Address(string text) => CellAddress.TryParse(text, out var address) ? address : throw new ArgumentException(text);
}
