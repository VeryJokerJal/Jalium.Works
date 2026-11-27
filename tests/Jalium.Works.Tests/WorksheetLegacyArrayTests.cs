using System.Collections.Immutable;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Native = DocumentFormat.OpenXml.Spreadsheet;
using Version = DocumentFormat.OpenXml.FileFormatVersions;

namespace Jalium.Works.Tests;

public sealed class WorksheetLegacyArrayTests
{
    [Fact]
    public async Task FixedResultsPadOrTruncateAndRecalculateWithoutChangingTheRange()
    {
        var sheet = Sheet(("A1", "2"), ("A2", "3"), ("A3", "4"), ("F1", "=SEQUENCE(2,1,10)"),
            ("H1", "=SUM(D1:D3)+SUM(F1#)"), ("H2", "=D1#"), ("I1", "=SUM(J:J)"));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var fixedId = Guid.NewGuid();
        ExcelSdk.SetArrayFormula(session, sheet.Id, fixedId, Range("D1", "D4"), "=A1:A3*2");
        ExcelSdk.SetArrayFormula(session, sheet.Id, Guid.NewGuid(), Range("J1", "J2"), "={1;2;3}");
        var original = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal(new[] { "4", "6", "8", "#N/A", "39", "#REF!", "3" },
            new[] { "D1", "D2", "D3", "D4", "H1", "H2", "I1" }.Select(cell => Read(original, sheet.Id, cell)));
        Assert.Null(ExcelSdk.GetSpill(session, sheet.Id, A("D1")));
        Assert.Equal(Range("F1", "F2"), ExcelSdk.GetSpill(session, sheet.Id, A("F2"))!.Range);
        Assert.False(ExcelSdk.GetDocument(session).Sheets[0].Cells.ContainsKey(A("D2")));
        Edit(session, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("A2"), new("7"))));
        var changed = original.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal("14", Read(changed, sheet.Id, "D2"));
        Assert.Equal("47", Read(changed, sheet.Id, "H1"));
        Assert.Equal(Range("D1", "D4"), ExcelSdk.GetArrayFormulas(session, sheet.Id).Single(item => item.Id == fixedId).Range);
        Assert.Equal("6", Read(original, sheet.Id, "D2"));
    }

    [Fact]
    public async Task WholeArrayCommandsRejectPartialWritesProtectEmptyMembersAndUndo()
    {
        var sheet = Sheet(("A1", "2"), ("G1", "=SEQUENCE(2)"), ("B2", "reserved"));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var id = Guid.NewGuid();
        var collision = Assert.Throws<WorksSdkException>(() => ExcelSdk.SetArrayFormula(session, sheet.Id, id, Range("B1", "B3"), "={5;6}"));
        Assert.Equal("FIXED_ARRAY_EDIT_CONFLICT", collision.Diagnostic.Code);
        Assert.Throws<WorksSdkException>(() => ExcelSdk.SetArrayFormula(session, sheet.Id, id, Range("G2", "G3"), "={1;2}"));
        Assert.Equal(0, session.GetSnapshot().Revision);
        ExcelSdk.SetArrayFormula(session, sheet.Id, id, Range("D2", "D4"), "={1;2}");
        Assert.Throws<WorksSdkException>(() => Edit(session, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("D2"), new("9")))));
        Assert.Throws<WorksSdkException>(() => Edit(session, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("D4"), null))));
        Assert.Throws<WorksSdkException>(() => Edit(session, new SetWorksheetMerge(sheet.Id, new(Guid.NewGuid(), Range("C4", "D4")))));
        Assert.Throws<WorksSdkException>(() => Edit(session, new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 2, 1)));
        Assert.Throws<WorksSdkException>(() => ExcelSdk.SetArrayFormula(session, sheet.Id, id, Range("D2", "D4"), "=D2:D4+1"));
        Assert.Equal(1, session.GetSnapshot().Revision);
        Edit(session, new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("D1"), new("=SEQUENCE(4)"))));
        Assert.Equal(WorksheetSpillBlockage.LegacyArray, ExcelSdk.GetSpill(session, sheet.Id, A("D1"))!.Blockage);
        ExcelSdk.SetArrayFormula(session, sheet.Id, id, Range("D2", "D4"), "={6;7;8}");
        var changed = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal("8", Read(changed, sheet.Id, "D4"));
        Assert.True(session.Undo());
        Assert.Equal("#N/A", Read(new WorkbookCalculation(ExcelSdk.GetDocument(session)), sheet.Id, "D4"));
        ExcelSdk.DeleteArrayFormula(session, sheet.Id, id);
        Assert.Empty(ExcelSdk.GetArrayFormulas(session, sheet.Id));
        Assert.Equal("4", Read(new WorkbookCalculation(ExcelSdk.GetDocument(session)), sheet.Id, "D4"));
    }

    [Fact]
    public async Task AStructuralShiftMovesTheEntireArrayAndRebasesItsSource()
    {
        var sheet = Sheet(("A2", "5"), ("A3", "7"));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var id = Guid.NewGuid();
        ExcelSdk.SetArrayFormula(session, sheet.Id, id, Range("D2", "D3"), "=A2:A3*2");
        Edit(session, new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 0, 1));
        var array = Assert.Single(ExcelSdk.GetArrayFormulas(session, sheet.Id));
        Assert.Equal(id, array.Id);
        Assert.Equal(Range("D3", "D4"), array.Range);
        var calculation = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal("", Read(calculation, sheet.Id, "D2"));
        Assert.Equal("10", Read(calculation, sheet.Id, "D3"));
        Assert.Equal("14", Read(calculation, sheet.Id, "D4"));
        Assert.True(session.Undo());
        Assert.Equal(Range("D2", "D3"), Assert.Single(ExcelSdk.GetArrayFormulas(session, sheet.Id)).Range);
    }

    [Fact]
    public async Task CalculatesArrayConditionsMatrixFunctionsAndCompatibilityScalarIntersections()
    {
        var sheet = Sheet(("A1", "2"), ("A2", "3"), ("A3", "4"), ("B2", "=A1:A3+1"), ("H1", "=SUMPRODUCT(A1:A3,{1;2;3})"));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        ExcelSdk.SetArrayFormula(session, sheet.Id, Guid.NewGuid(), Range("D1", "D3"), "=IF(A1:A3>2,A1:A3*10,0)");
        ExcelSdk.SetArrayFormula(session, sheet.Id, Guid.NewGuid(), Range("F1", "F1"), "=SUM(A1:A3*{1;2;3})");
        ExcelSdk.SetArrayFormula(session, sheet.Id, Guid.NewGuid(), Range("I1", "J2"), "=MMULT({1,2;3,4},{5,6;7,8})");
        ExcelSdk.SetArrayFormula(session, sheet.Id, Guid.NewGuid(), Range("L1", "L3"), "=TRANSPOSE({10,20,30})");
        var original = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal(new[] { "0", "30", "40", "20", "20", "19", "50", "30", "#VALUE!" },
            new[] { "D1", "D2", "D3", "F1", "H1", "I1", "J2", "L3", "B2" }.Select(cell => Read(original, sheet.Id, cell)));
        ExcelSdk.SetLegacyImplicitIntersection(session, true);
        var legacy = original.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal("4", Read(legacy, sheet.Id, "B2"));
        Assert.Equal("40", Read(legacy, sheet.Id, "D3"));
        Assert.True(session.Undo());
        Assert.False(ExcelSdk.GetDocument(session).LegacyImplicitIntersection);
    }

    [Fact]
    public async Task NativeAndJworkReopenLegacyAndDynamicArraysWithIndependentIdentity()
    {
        var sheet = Sheet(("A1", "2"), ("A2", "3"), ("A3", "4"), ("F1", "=SEQUENCE(2)"), ("H2", "=A1:A3"));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]) { LegacyImplicitIntersection = true });
        var id = Guid.NewGuid();
        ExcelSdk.SetArrayFormula(session, sheet.Id, id, Range("D1", "D4"), "=A1:A3*2");
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == Format.Xlsx)
            {
                using var native = SpreadsheetDocument.Open(new MemoryStream(bytes.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(Version.Microsoft365).Validate(native));
                var cells = native.WorkbookPart!.WorksheetParts.Single().Worksheet!.Descendants<Native.Cell>()
                    .ToDictionary(cell => cell.CellReference!.Value!);
                Assert.Equal(Native.CellFormulaValues.Array, cells["D1"].CellFormula!.FormulaType!.Value);
                Assert.Equal("D1:D4", cells["D1"].CellFormula!.Reference!.Value);
                Assert.Null(cells["D1"].CellMetaIndex);
                Assert.Null(cells["D2"].CellFormula);
                Assert.Equal("6", cells["D2"].CellValue!.Text);
                Assert.Equal(Native.CellFormulaValues.Array, cells["F1"].CellFormula!.FormulaType!.Value);
                Assert.Equal(1U, cells["F1"].CellMetaIndex!.Value);
            }
            bytes.Position = 0;
            await using var copy = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Legacy" + DocumentStore.Extension(format)));
            var restored = ExcelSdk.GetDocument(copy);
            Assert.True(restored.LegacyImplicitIntersection);
            Assert.Equal(id, Assert.Single(ExcelSdk.GetArrayFormulas(copy, sheet.Id)).Id);
            Assert.Null(ExcelSdk.GetSpill(copy, sheet.Id, A("D3")));
            Assert.NotNull(ExcelSdk.GetSpill(copy, sheet.Id, A("F2")));
            Assert.Equal(new[] { "8", "#N/A", "3" }, new[] { "D3", "D4", "H2" }
                .Select(address => Read(new WorkbookCalculation(restored), sheet.Id, address)));
            ExcelSdk.SetArrayFormula(copy, sheet.Id, id, Range("D1", "D2"), "={5;6;7}");
            Assert.Equal("6", Read(new WorkbookCalculation(ExcelSdk.GetDocument(copy)), sheet.Id, "D2"));
            Assert.Equal("", Read(new WorkbookCalculation(ExcelSdk.GetDocument(copy)), sheet.Id, "D3"));
        }
    }

    [Fact]
    public async Task ForeignXlsxCachesForUnsupportedFixedFormulasStayReadOnlyAndRoundTrip()
    {
        using var source = new MemoryStream();
        using (var package = SpreadsheetDocument.Create(source, DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook))
        {
            var book = package.AddWorkbookPart();
            var part = book.AddNewPart<WorksheetPart>();
            book.Workbook = new Native.Workbook(new Native.Sheets(new Native.Sheet { Name = "Foreign", SheetId = 1, Id = book.GetIdOfPart(part) }));
            part.Worksheet = new Native.Worksheet(new Native.SheetData(
                new Native.Row(new Native.Cell(new Native.CellFormula("UNKNOWNWORKS(A1:A2)")
                    { FormulaType = Native.CellFormulaValues.Array, Reference = "D1:D2" }, new Native.CellValue("23")) { CellReference = "D1" }) { RowIndex = 1 },
                new Native.Row(new Native.Cell(new Native.CellValue("24")) { CellReference = "D2" }) { RowIndex = 2 }));
        }
        source.Position = 0;
        await using var bookSession = await ExcelSdk.OpenAsync(source, new WorksOpenOptions("Foreign.xlsx"));
        var model = ExcelSdk.GetDocument(bookSession);
        var sheet = Assert.Single(model.Sheets);
        Assert.Equal(Range("D1", "D2"), Assert.Single(sheet.ArrayFormulas).Range);
        Assert.False(sheet.Cells.ContainsKey(A("D2")));
        var reading = new WorkbookCalculation(model).Inspect(sheet.Id, A("D2"));
        Assert.Equal("#NAME?", reading.Value.Text);
        Assert.Equal(24, reading.ImportedStaleValue!.Value.Number);
        Assert.Throws<WorksSdkException>(() => Edit(bookSession,
            new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("D2"), new("25")))));
        using var regenerated = new MemoryStream();
        await bookSession.SaveCopyAsync(regenerated, Format.Xlsx);
        regenerated.Position = 0;
        using var reopened = SpreadsheetDocument.Open(regenerated, false);
        Assert.Empty(new OpenXmlValidator(Version.Microsoft365).Validate(reopened));
        var cells = reopened.WorkbookPart!.WorksheetParts.Single().Worksheet!.Descendants<Native.Cell>().ToArray();
        Assert.Equal("UNKNOWNWORKS(A1:A2)", cells.First(cell => cell.CellReference!.Value == "D1").CellFormula!.Text);
        Assert.Equal("24", cells.First(cell => cell.CellReference!.Value == "D2").CellValue!.Text);
    }

    private static Worksheet Sheet(params (string Address, string Input)[] cells) => Worksheet.Create("Sales") with
    {
        Cells = cells.ToImmutableDictionary(item => A(item.Address), item => new Cell(item.Input))
    };
    private static string Read(WorkbookCalculation calculation, Guid sheetId, string address) =>
        calculation.Value(sheetId, A(address)).Display(culture: System.Globalization.CultureInfo.InvariantCulture);
    private static CellAddress A(string address) => CellAddress.TryParse(address, out var value) ? value : throw new ArgumentException(address);
    private static CellRange Range(string first, string last) => new(A(first), A(last));
    private static void Edit(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests.fixed-array", [edit]));
}
