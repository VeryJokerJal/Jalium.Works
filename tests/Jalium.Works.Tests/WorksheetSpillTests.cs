using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Version = DocumentFormat.OpenXml.FileFormatVersions;

namespace Jalium.Works.Tests;

public sealed class WorksheetSpillTests
{
    [Fact]
    public async Task SortedFilterShrinksAcrossRevisionsAndFreesItsReadOnlyDestinations()
    {
        var data = Sheet("Sales data",
            ("A1", "8"), ("B1", "4"), ("A2", "2"), ("B2", "1"), ("A3", "6"), ("B3", "9"),
            ("D1", "=SORT(FILTER(A1:A3,B1:B3>1))"), ("E1", "=SUM(D1#)"), ("F1", "=D2"),
            ("G2", "=@A1:A3"), ("B4", "='[Other.xlsx]Sales data'!A1#"));
        var report = Sheet("Report", ("A1", "=TAKE('Sales data'!D1#,2)"), ("B1", "=SUM('Sales data'!D1#)"));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [data, report]));
        var original = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal(14, original.Value(report.Id, A("B1")).Number);
        Assert.Equal(8, original.Value(report.Id, A("A2")).Number);
        Assert.Equal(2, original.Value(data.Id, A("G2")).Number);
        Assert.Equal("#REF!", original.Value(data.Id, A("B4")).Text);
        Assert.Equal(14, original.Value(data.Id, A("E1")).Number);
        Assert.Equal(8, original.Value(data.Id, A("F1")).Number);
        Assert.Equal(R("D1", "D2"), ExcelSdk.GetSpill(session, data.Id, A("D2"))!.Range);
        var denied = Assert.Throws<WorksSdkException>(() => Write(session, data.Id, ("D2", new Cell("read-only"))));
        Assert.Equal("SPILL_DESTINATION_READ_ONLY", denied.Diagnostic.Code);
        Assert.IsType<WorksheetSpillEditException>(denied.InnerException);
        Assert.Throws<WorksSdkException>(() => Write(session, data.Id, ("D2", null)));
        Assert.Equal(0, session.GetSnapshot().Revision);

        Write(session, data.Id, ("B3", new("0")));
        var resized = original.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal(8, resized.Value(data.Id, A("E1")).Number);
        Assert.Equal(FormulaValueKind.Blank, resized.Value(data.Id, A("F1")).Kind);
        Assert.Null(ExcelSdk.GetSpill(session, data.Id, A("D2")));
        Assert.Equal(R("D1", "D2"), ExcelSdk.GetSpill(session, data.Id, A("D2"), revision: 0)!.Range);
        Write(session, data.Id, ("D2", new("released")));
        Assert.Equal("released", ExcelSdk.GetDocument(session).Sheets[0].Cells[A("D2")].Input);
        Assert.True(session.Undo());
        Assert.True(session.Undo());
        Assert.Equal(R("D1", "D2"), ExcelSdk.GetSpill(session, data.Id, A("D2"))!.Range);
    }

    [Fact]
    public void IdentifiesBlockedRectangleInAddressOrderAndRecoversAfterEdits()
    {
        var merge = new WorksheetMerge(Guid.NewGuid(), R("C3", "D3"));
        var table = new WorkbookTable(Guid.NewGuid(), "Items", R("D4", "D5"), [new("Item")]);
        var sheet = Sheet("Sheet", ("B2", "=SEQUENCE(4,3)"), ("C2", "first"), ("D4", "Item")) with
        {
            Tables = [table], Merges = [merge]
        };
        Check(WorksheetSpillBlockage.OccupiedCell, "C2");
        sheet = sheet with { Cells = sheet.Cells.Remove(A("C2")) };
        Check(WorksheetSpillBlockage.MergedCell, "C3");
        sheet = sheet with { Merges = [] };
        Check(WorksheetSpillBlockage.Table, "D4");
        sheet = sheet with { Tables = [], Cells = sheet.Cells.Remove(A("D4")) };
        var recovered = new WorkbookCalculation(new(Guid.NewGuid(), [sheet]));
        Assert.Equal(12, recovered.Value(sheet.Id, A("D5")).Number);
        Assert.Equal(new WorksheetSpill(A("B2"), R("B2", "D5"), 4, 3), recovered.SpillAt(sheet.Id, A("D5")));

        void Check(WorksheetSpillBlockage reason, string address)
        {
            var calculation = new WorkbookCalculation(new(Guid.NewGuid(), [sheet]));
            Assert.Equal(new WorksheetSpill(A("B2"), R("B2", "D5"), 4, 3, reason, A(address)),
                calculation.SpillAt(sheet.Id, A("B2")));
            Assert.Equal("#SPILL!", calculation.Value(sheet.Id, A("B2")).Text);
            Assert.False(calculation.IsSpillDestination(sheet.Id, A("C4")));
        }
    }

    [Fact]
    public void OverlapAndBottomEdgeAreDeterministicAndProjectedReadsWorkBeforeAnchorReads()
    {
        var sheet = Sheet("Sheet", ("B1", "=SEQUENCE(4,2)"), ("A2", "=SEQUENCE(2,4)"), ("E1", "=B3*2"),
            ("XFD1048576", "=SEQUENCE(2)"), ("F2", "=SEQUENCE(B3)"), ("G1", "=SUM(F2#)"), ("I1", "=I1#"));
        var calculation = new WorkbookCalculation(new(Guid.NewGuid(), [sheet]));
        Assert.Equal(15, calculation.Value(sheet.Id, A("G1")).Number);
        Assert.Equal(10, calculation.Value(sheet.Id, A("E1")).Number);
        Assert.Equal(WorksheetSpillBlockage.OtherSpill, calculation.SpillAt(sheet.Id, A("A2"))!.Blockage);
        Assert.Equal(A("B2"), calculation.SpillAt(sheet.Id, A("A2"))!.Obstruction);
        Assert.Equal("#SPILL!", calculation.Value(sheet.Id, A("XFD1048576")).Text);
        Assert.Equal(WorksheetSpillBlockage.WorksheetBoundary, calculation.SpillAt(sheet.Id, A("XFD1048576"))!.Blockage);
        Assert.Equal("#CYCLE!", calculation.Value(sheet.Id, A("I1")).Text);
    }

    [Fact]
    public void ArrayFunctionsHonorShapesOptionalArgumentsAndExplicitErrors()
    {
        var sheet = Sheet("Sheet",
            ("A1", "=VSTACK(HSTACK(SEQUENCE(2),9),TAKE(SEQUENCE(4,2),-1))"),
            ("D1", "=TOCOL(SEQUENCE(2,2),,TRUE)"), ("E1", "=TOROW(DROP(SEQUENCE(3,3),1,-1))"),
            ("G4", "=FILTER(SEQUENCE(3),SEQUENCE(3)>8,\"None\")"), ("H4", "=FILTER(SEQUENCE(3),SEQUENCE(3)>8)"),
            ("I4", "=FILTER(SEQUENCE(3),SEQUENCE(2))"), ("J4", "=TAKE(SEQUENCE(2),0)"),
            ("K4", "=SORTBY(SEQUENCE(3),SEQUENCE(3),-1)"), ("L4", "=UNIQUE(VSTACK(2,1,2),,TRUE)"),
            ("M4", "=RANDARRAY(3,1,7,8,TRUE)"));
        var calculation = new WorkbookCalculation(new(Guid.NewGuid(), [sheet]));
        Assert.Equal(new[] { "1", "9", "2", "#N/A", "7", "8" },
            new[] { "A1", "B1", "A2", "B2", "A3", "B3" }.Select(Display));
        Assert.Equal(new[] { "1", "3", "2", "4" }, new[] { "D1", "D2", "D3", "D4" }.Select(Display));
        Assert.Equal(new[] { "4", "5", "7", "8" }, new[] { "E1", "F1", "G1", "H1" }.Select(Display));
        Assert.Equal(new[] { "None", "#CALC!", "#VALUE!", "#CALC!", "3", "1" },
            new[] { "G4", "H4", "I4", "J4", "K4", "L4" }.Select(Display));
        Assert.Contains(calculation.Value(sheet.Id, A("M6")).Number, new[] { 7d, 8d });

        string Display(string cell) => calculation.Value(sheet.Id, A(cell)).Display(culture: System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task XlsxAndJworkPersistDynamicAnchorsWithoutConvertingCachedDestinationsToInputs()
    {
        var sheet = Sheet("Output", ("A1", "=SORT(SEQUENCE(3,2,10,-1))"), ("D1", "=SUM(A1#)"), ("E2", "=@A1:A3"));
        sheet = sheet with { Cells = sheet.Cells.Add(A("A2"), new Cell("", Style: new(Bold: true))) };
        await using var original = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var bytes = new MemoryStream();
            await original.SaveCopyAsync(bytes, format);
            if (format == Format.Xlsx) CheckNative(bytes.ToArray());
            bytes.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Dynamic" + DocumentStore.Extension(format)));
            var workbook = ExcelSdk.GetDocument(reopened);
            var restored = Assert.Single(workbook.Sheets);
            Assert.False(restored.Cells.ContainsKey(A("B3")));
            Assert.True(restored.Cells[A("A2")].Style!.Bold);
            Assert.Equal("=SUM(A1#)", restored.Cells[A("D1")].Input);
            Assert.Equal("=@A1:A3", restored.Cells[A("E2")].Input);
            var calculation = new WorkbookCalculation(workbook);
            Assert.Equal(45, calculation.Value(restored.Id, A("D1")).Number);
            Assert.Equal(8, calculation.Value(restored.Id, A("E2")).Number);
            Assert.Equal(R("A1", "B3"), ExcelSdk.GetSpill(reopened, restored.Id, A("B3"))!.Range);
            Write(reopened, restored.Id, ("A1", new("=SEQUENCE(1)")));
            Assert.Null(ExcelSdk.GetSpill(reopened, restored.Id, A("B3")));
        }
        using var csv = new MemoryStream();
        await original.SaveCopyAsync(csv, Format.Csv, allowLoss: true);
        Assert.Contains("10,9", Encoding.UTF8.GetString(csv.ToArray()));
    }

    private static void CheckNative(byte[] bytes)
    {
        using var input = new MemoryStream(bytes);
        using var file = SpreadsheetDocument.Open(input, false);
        Assert.Empty(new OpenXmlValidator(Version.Microsoft365).Validate(file));
        using var zip = new ZipArchive(new MemoryStream(bytes));
        var metadata = Read("xl/metadata.xml");
        Assert.Contains(metadata.Descendants(), item => item.Name.LocalName == "metadataType" && (string?)item.Attribute("name") == "XLDAPR");
        Assert.Contains(metadata.Descendants(), item => item.Name.LocalName == "ext" &&
            (string?)item.Attribute("uri") == "{bdbb8cdc-fa1e-496e-a857-3c3f30c029c3}");
        var worksheet = Read("xl/worksheets/sheet1.xml");
        var cells = worksheet.Descendants().Where(element => element.Name.LocalName == "c").ToDictionary(element => (string)element.Attribute("r")!);
        XElement AnchorFormula(string address) => cells[address].Elements().Single(element => element.Name.LocalName == "f");
        Assert.Equal("1", (string?)cells["A1"].Attribute("cm"));
        Assert.Equal("array", (string?)AnchorFormula("A1").Attribute("t"));
        Assert.Equal("A1:B3", (string?)AnchorFormula("A1").Attribute("ref"));
        Assert.Equal("_xlfn._xlws.SORT(_xlfn.SEQUENCE(3,2,10,-1))", AnchorFormula("A1").Value);
        Assert.Equal("SUM(_xlfn.ANCHORARRAY(A1))", AnchorFormula("D1").Value);
        Assert.Equal("_xlfn.SINGLE(A1:A3)", AnchorFormula("E2").Value);
        Assert.Equal("9", cells["B3"].Elements().Single().Value);

        XElement Read(string name)
        {
            using var part = zip.GetEntry(name)!.Open();
            return XElement.Load(part);
        }
    }

    private static Worksheet Sheet(string name, params (string Address, string Input)[] cells) =>
        Worksheet.Create(name) with { Cells = cells.ToImmutableDictionary(pair => A(pair.Address), pair => new Cell(pair.Input)) };

    private static CellAddress A(string address) => CellAddress.TryParse(address, out var result) ? result
        : throw new ArgumentException(address);
    private static CellRange R(string start, string end) => new(A(start), A(end));

    private static void Write(WorksSession session, Guid sheetId, params (string Address, Cell? Cell)[] cells) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests.spill",
            [new SetCells(sheetId, cells.ToImmutableDictionary(pair => A(pair.Address), pair => pair.Cell))]));
}
