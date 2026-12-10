using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookReferenceStyleTests
{
    [Theory]
    [InlineData("=$B4+C$5+$B$2+C3+'O''Brien'!$A$1+Tax_Rate",
        "=R[-6]C2+R5C[-4]+R2C2+R[-7]C[-4]+'O''Brien'!R1C1+Tax_Rate")]
    [InlineData("=SUM($A:$C,5:$6)", "=SUM(C1:C3,R[-5]:R6)")]
    [InlineData("=SUM(A:A,3:3)", "=SUM(C[-6],R[-7])")]
    [InlineData("=SUM(@A1:B2)+SUM(G11#)", "=SUM(@R[-9]C[-6]:R[-8]C[-5])+SUM(R[1]C#)")]
    [InlineData("=LOG10(A1)+N(\"R1C1 A1\")+Sales[R1C1]", "=LOG10(R[-9]C[-6])+N(\"R1C1 A1\")+Sales[R1C1]")]
    [InlineData("=SUM('Q1 Data:Q4 Data'!$A1:$C2)+'[1]Q1 Data'!$F$6",
        "=SUM('Q1 Data:Q4 Data'!R[-9]C1:R[-8]C3)+'[1]Q1 Data'!R6C6")]
    [InlineData("=SUM(B2:C3!$A$2)", "=SUM(B2:C3!R2C1)")]
    [InlineData("=IF(G$1, \"R2C3\", 0)", "=IF(R1C, \"R2C3\", 0)")]
    public void ConvertsAnchoredReferencesWithoutRewritingNamesOrLiterals(string canonical, string referenceStyle)
    {
        var origin = At("G10");
        Assert.Equal(referenceStyle, WorkbookReferences.ToR1C1(canonical, origin));
        Assert.True(WorkbookReferences.TryFromR1C1(referenceStyle, origin, out var restored));
        Assert.Equal(canonical, restored);
    }

    [Fact]
    public void GermanFormulaAndBoundaryWrappingUseTheSameCanonicalCoordinates()
    {
        var origin = At("G10");
        var style = WorkbookReferenceStyle.R1C1;
        var locale = WorksheetFormulaLocale.DeDe;
        Assert.Equal("=SUMME(Z[-1]S[-1];1,5)", ExcelSdk.LocalizeFormula("=SUM(F9,1.5)", locale, style, origin));
        Assert.True(ExcelSdk.TryCanonicalFormula("=SUMME(Z[-1]S[-1];1,5)", locale, style, origin, out var formula));
        Assert.Equal("=SUM(F9,1.5)", formula);
        Assert.True(WorkbookReferences.TryFromR1C1("=R[-1]C[-1]", At("A1"), out formula));
        Assert.Equal("=XFD1048576", formula);
        Assert.Equal("=R[1048575]C[16383]", WorkbookReferences.ToR1C1(formula, At("A1")));
        Assert.False(WorkbookReferences.TryFromR1C1("=R[1048576]C[16384]", origin, out _));
        Assert.False(WorkbookReferences.TryFromR1C1("=SUM(A1)", origin, out _));
    }

    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Works)]
    public async Task WorkbookModeControlsFormulaEntryAndPersistsWithCanonicalCellFormulas(Format format)
    {
        var data = MakeSheet("O'Brien", ("A1", "7"));
        var sheet = MakeSheet("Report", ("B4", "3"), ("C5", "5"), ("B2", "2"), ("C3", "4"));
        var name = new WorkbookDefinedName(Guid.NewGuid(), "Tax_Rate", null, "=0.2");
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet, data]) { DefinedNames = [name] });
        var baseRevision = session.GetSnapshot().Revision;
        Assert.Equal(WorkbookReferenceStyle.A1, ExcelSdk.GetReferenceStyle(session));
        Assert.True(ExcelSdk.SetReferenceStyle(session, WorkbookReferenceStyle.R1C1, baseRevision).Changed);
        Assert.Equal(WorkbookReferenceStyle.A1, ExcelSdk.GetReferenceStyle(session, baseRevision));
        Assert.True(session.Undo());
        Assert.Equal(WorkbookReferenceStyle.A1, ExcelSdk.GetReferenceStyle(session));
        Assert.True(session.Redo());
        var formulaCell = At("G10");
        const string r1c1 = "=R[-6]C2+R5C[-4]+R2C2+R[-7]C[-4]+'O''Brien'!R1C1+Tax_Rate";
        const string a1 = "=$B4+C$5+$B$2+C3+'O''Brien'!$A$1+Tax_Rate";
        ExcelSdk.SetCellFormula(session, sheet.Id, formulaCell, r1c1);
        Assert.Equal(r1c1, ExcelSdk.GetCellFormula(session, sheet.Id, formulaCell));
        Assert.Equal(a1, ExcelSdk.GetLocalizedFormula(session, sheet.Id, formulaCell, WorksheetFormulaLocale.EnUs));
        var located = ExcelSdk.LocateCellReference(session, sheet.Id, "'O''Brien'!R1C1:R4C3", formulaCell);
        Assert.Equal(data.Id, located.SheetId);
        Assert.Equal(new CellRange(At("A1"), At("C4")), Assert.Single(located.Selection.Areas));
        var column = ExcelSdk.LocateCellReference(session, sheet.Id, "C[-1]", formulaCell);
        Assert.Equal(new CellRange(At("F1"), At("F1048576")), Assert.Single(column.Selection.Areas));
        Assert.Throws<ArgumentException>(() => ExcelSdk.SetCellFormula(session, sheet.Id, formulaCell, "=SUM(A1)"));
        Assert.Equal(r1c1, ExcelSdk.GetCellFormula(session, sheet.Id, formulaCell));

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format);
        if (format == Format.Xlsx)
        {
            Assert.Equal("R1C1", Attribute(ReadPart(bytes, "xl/workbook.xml"), "calcPr", "refMode"));
            var native = ReadPart(bytes, "xl/worksheets/sheet1.xml");
            Assert.Equal(a1[1..], native.Descendants(native.Name.Namespace + "f").Single().Value);
        }
        bytes.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Report" + DocumentStore.Extension(format)));
        var book = ExcelSdk.GetDocument(reopened);
        Assert.Equal(WorkbookReferenceStyle.R1C1, book.ReferenceStyle);
        Assert.Equal(a1, book.Sheets[0].Cells[formulaCell].Input);
        Assert.Equal(21.2, new WorkbookCalculation(book).Value(book.Sheets[0].Id, formulaCell).Number);
        Assert.Equal(r1c1, ExcelSdk.GetCellFormula(reopened, book.Sheets[0].Id, formulaCell));
    }

    [Fact]
    public async Task CopyCutInsertAndDeleteUseTheSameReferencesInR1C1Mode()
    {
        var sheet = MakeSheet("Report", ("A1", "4"), ("A5", "3"), ("C3", "7"), ("C5", "9"));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]) { ReferenceStyle = WorkbookReferenceStyle.R1C1 });
        var input = At("B2");
        var single = new CellRange(input, input);
        const string relative = "=R[-1]C[-1]+R1C1+R5C[-1]";
        ExcelSdk.SetCellFormula(session, sheet.Id, input, relative);
        var copy = ExcelSdk.CopyCells(session, sheet.Id, single);
        ExcelSdk.PasteCells(session, ExcelSdk.PreviewPasteCells(session, sheet.Id, At("D4"), copy));
        Assert.Equal(relative, ExcelSdk.GetCellFormula(session, sheet.Id, At("D4")));
        Assert.Equal(20, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet.Id, At("D4")).Number);

        ExcelSdk.MoveCells(session, new(sheet.Id, new(At("A1"), At("A1")), sheet.Id, At("B1"), Guid.NewGuid()));
        Assert.Equal("=R[-1]C+R1C2+R5C[-1]", ExcelSdk.GetCellFormula(session, sheet.Id, input));
        Apply(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 1));
        Assert.Equal("=R[-2]C+R1C2+R6C[-1]", ExcelSdk.GetCellFormula(session, sheet.Id, At("B3")));
        Apply(new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Row, 1, 1));
        Assert.Equal("=R[-1]C+R1C2+R5C[-1]", ExcelSdk.GetCellFormula(session, sheet.Id, input));

        void Apply(DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision,
            Guid.NewGuid(), "reference-test", [edit]));
    }

    [Fact]
    public async Task ChangingTheStylePatchesOnlyTheNativeWorkbookSetting()
    {
        var sheet = MakeSheet("Imported", ("A1", "5"), ("B1", "=A1*2"));
        await using var original = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]) { ReferenceStyle = WorkbookReferenceStyle.R1C1 });
        using var source = new MemoryStream();
        await original.SaveCopyAsync(source, Format.Xlsx);
        var sheetXml = ReadPart(source, "xl/worksheets/sheet1.xml");
        source.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(source, new WorksOpenOptions("Imported.xlsx"));
        Assert.Equal(WorkbookReferenceStyle.R1C1, ExcelSdk.GetReferenceStyle(reopened));
        ExcelSdk.SetReferenceStyle(reopened, WorkbookReferenceStyle.A1);
        using var saved = new MemoryStream();
        await reopened.SaveCopyAsync(saved, Format.Xlsx);
        Assert.Null(Attribute(ReadPart(saved, "xl/workbook.xml"), "calcPr", "refMode"));
        Assert.True(XNode.DeepEquals(sheetXml, ReadPart(saved, "xl/worksheets/sheet1.xml")));
    }

    [Fact]
    public async Task R1C1SearchReplacementsUseEachMatchingCellsAnchor()
    {
        var sheet = MakeSheet("Report", ("B1", "5"), ("C2", "7"), ("B2", "=B1+1"), ("C3", "=C2+1"));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]) { ReferenceStyle = WorkbookReferenceStyle.R1C1 });
        var query = new ExcelSearchOptions("=R[-1]C+1", ExcelSearchTarget.Formulas, MatchWholeCell: true);
        var preview = await ExcelSdk.PreviewReplaceAsync(session, query, "=R[-1]C+2");
        Assert.Equal(2, preview.ChangeCount);
        ExcelSdk.ApplyReplace(session, preview);
        var cells = ExcelSdk.GetDocument(session).Sheets[0].Cells;
        Assert.Equal("=B1+2", cells[At("B2")].Input);
        Assert.Equal("=C2+2", cells[At("C3")].Input);
    }

    private static XElement ReadPart(MemoryStream package, string path)
    {
        package.Position = 0;
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        using var entry = archive.GetEntry(path)!.Open();
        return XElement.Load(entry);
    }

    private static string? Attribute(XElement root, string child, string attribute) =>
        (string?)root.Element(root.Name.Namespace + child)?.Attribute(attribute);

    private static Worksheet MakeSheet(string name, params (string Address, string Input)[] cells) =>
        Worksheet.Create(name) with { Cells = cells.ToImmutableDictionary(cell => At(cell.Address), cell => new Cell(cell.Input)) };

    private static CellAddress At(string address) => CellAddress.TryParse(address, out var point)
        ? point : throw new ArgumentException(nameof(address));
}
