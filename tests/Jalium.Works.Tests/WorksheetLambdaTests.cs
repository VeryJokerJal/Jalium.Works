using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Version = DocumentFormat.OpenXml.FileFormatVersions;

namespace Jalium.Works.Tests;

public sealed class WorksheetLambdaTests
{
    [Theory]
    [InlineData("=LET(rate,2,scale,LAMBDA(value,LET(rate,5,value*rate)),scale(3)+rate)", "17")]
    [InlineData("=LET(rate,2,scale,LAMBDA(value,rate*value),LET(rate,9,scale(3)+rate))", "15")]
    [InlineData("=LET(value,2,value,value+1,value)", "3")]
    [InlineData("=LAMBDA(value,LAMBDA(offset,value+offset))(5)(7)", "12")]
    [InlineData("=LET(thunk,LAMBDA(13),thunk())", "13")]
    [InlineData("=LAMBDA(value,option,IF(ISOMITTED(option),value+1,option))(20,)", "21")]
    [InlineData("=LAMBDA(value,IF(ISOMITTED(value),10,20))(A1)", "20")]
    [InlineData("=LAMBDA(value,IFERROR(value,7))(1/0)", "7")]
    [InlineData("=LAMBDA(value,9)(1/0)", "9")]
    [InlineData("=LAMBDA(value,value+1)", "#CALC!")]
    [InlineData("=LAMBDA(value,VALUE,1)(2,3)", "#VALUE!")]
    [InlineData("=LAMBDA(A1,1)(2)", "#VALUE!")]
    [InlineData("=LAMBDA(value,1)(2,3)", "#VALUE!")]
    [InlineData("=LET(rate,,rate)", "#VALUE!")]
    [InlineData("=LETFROMOTHERAPP(1)", "#NAME?")]
    public void EvaluatesLexicalBindingsInlineInvocationAndValidation(string formula, string display)
    {
        var sheet = Sheet("Lambda", ("B1", formula));
        var calculation = new WorkbookCalculation(new(Guid.NewGuid(), [sheet]));
        Assert.Equal(display, Display(calculation, sheet, "B1"));
    }

    [Fact]
    public async Task ResolvesNamedCallScopeTracksPreciseReferencesAndRecalculatesVersionedSpills()
    {
        var inputs = Sheet("Inputs here", ("A1", "3"), ("A2", "4"), ("B1", "=ScaleFn(4)"));
        var report = Sheet("Report", ("A1", "=ScaleAlias(4)"), ("B1", "='Inputs here'!ScaleFn(4)"),
            ("C1", "=Factorial(5)"), ("D1", "=Endless(1)"), ("E1", "=BuildRows(3)"), ("F1", "=SUM(E1#)"));
        var scale = new WorkbookDefinedName(Guid.NewGuid(), "ScaleFn", null, "=LAMBDA(value,value*'Inputs here'!$A$1)");
        var document = new WorkbookDocument(Guid.NewGuid(), [inputs, report])
        {
            DefinedNames =
            [
                scale, new(Guid.NewGuid(), "ScaleFn", inputs.Id, "=LAMBDA(value,value+$A$2)"),
                new(Guid.NewGuid(), "ScaleAlias", null, "=ScaleFn"),
                new(Guid.NewGuid(), "Factorial", null, "=LAMBDA(number,IF(number<2,1,number*Factorial(number-1)))"),
                new(Guid.NewGuid(), "Endless", null, "=LAMBDA(number,Endless(number+1))"),
                new(Guid.NewGuid(), "BuildRows", null, "=LAMBDA(height,MAP(SEQUENCE(height),ScaleFn))"),
                new(Guid.NewGuid(), "value", null, "='Inputs here'!$Z$1")
            ]
        };
        await using var session = ExcelSdk.FromDocument(document);
        var original = new WorkbookCalculation(document);
        Assert.Equal("8", Display(original, inputs, "B1"));
        Assert.Equal(new[] { "12", "8", "120", "#NUM!", "3", "18" },
            new[] { "A1", "B1", "C1", "D1", "E1", "F1" }.Select(cell => Display(original, report, cell)));
        Assert.Equal(R("E1", "E3"), ExcelSdk.GetSpill(session, report.Id, A("E3"))?.Range);
        var audit = await ExcelSdk.AuditFormulaAsync(session, report.Id, A("A1"));
        Assert.Contains(audit.Precedents, item => item.SheetId == inputs.Id && item.Range == R("A1", "A1"));
        Assert.DoesNotContain(audit.Precedents, item => item.SheetId == inputs.Id && item.Range.Contains(A("Z1")));
        var reverse = await ExcelSdk.AuditFormulaAsync(session, inputs.Id, A("A1"));
        Assert.Contains(reverse.Dependents, item => item.SheetId == report.Id && item.Range == R("A1", "A1"));

        Edit(session, new SetCells(inputs.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("A1"), new("6"))));
        var afterInput = original.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal("24", Display(afterInput, report, "A1"));
        Assert.Equal("36", Display(afterInput, report, "F1"));
        Edit(session, new SetWorkbookName(scale with { Formula = "=LAMBDA(value,2*value)" }));
        var afterName = afterInput.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal("8", Display(afterName, report, "A1"));
        Assert.Equal("12", Display(afterName, report, "F1"));
        Assert.Equal("18", Display(original, report, "F1"));
        Assert.True(session.Undo());
        Assert.Equal("36", Display(new WorkbookCalculation(ExcelSdk.GetDocument(session)), report, "F1"));
        Edit(session, new RenameWorksheet(inputs.Id, "Renamed"));
        var renamed = ExcelSdk.GetDocument(session);
        Assert.Equal("='Renamed'!ScaleFn(4)", renamed.Sheets[1].Cells[A("B1")].Input);
        Assert.Equal("8", Display(new WorkbookCalculation(renamed), report, "B1"));
        Edit(session, new DeleteWorksheet(inputs.Id));
        var removed = ExcelSdk.GetDocument(session);
        Assert.Equal("=#REF!", removed.Sheets[0].Cells[A("B1")].Input);
        Assert.Equal("#REF!", Display(new WorkbookCalculation(removed), report, "B1"));
    }

    [Fact]
    public void MapsAndScansRectanglesInRowOrderAndKeepsReduceAccumulatorShape()
    {
        var sheet = Sheet("Arrays",
            ("A1", "=MAP({1,2;3,4},{10,20;30,40},LAMBDA(left,right,left+right))"),
            ("D1", "=SCAN(1,{1,2;3,4},LAMBDA(total,item,total*item))"),
            ("G1", "=REDUCE(,{20,3;2,1},LAMBDA(total,item,total-item))"),
            ("H1", "=REDUCE({0;1},{2;3},LAMBDA(total,item,VSTACK(total,item)))"),
            ("J1", "=SCAN(,{20,3;2,1},LAMBDA(total,item,total-item))"),
            ("M1", "=MAP({4;0;2},LAMBDA(divisor,12/divisor))"),
            ("N1", "=MAP(O1,LAMBDA(value,IFERROR(value,8)))"), ("O1", "=1/0"),
            ("P1", "=MAP(SEQUENCE(2,2),SEQUENCE(2),LAMBDA(left,right,left+right))"),
            ("Q1", "=MAP(SEQUENCE(3),LAMBDA(first,second,first+second))"),
            ("R1", "=MAP(SEQUENCE(2),LAMBDA(value,SEQUENCE(value)))"),
            ("S1", "=SCAN(0,{1;2},LAMBDA(total,item,VSTACK(total,item)))"),
            ("T1", "=MAP(FILTER(SEQUENCE(2),SEQUENCE(2)>9),LAMBDA(value,value*2))"));
        var calculation = new WorkbookCalculation(new(Guid.NewGuid(), [sheet]));
        Assert.Equal(new[] { "11", "22", "33", "44" }, Values("A1", "B1", "A2", "B2"));
        Assert.Equal(new[] { "1", "2", "6", "24" }, Values("D1", "E1", "D2", "E2"));
        Assert.Equal(new[] { "20", "17", "15", "14" }, Values("J1", "K1", "J2", "K2"));
        Assert.Equal(new[] { "0", "1", "2", "3" }, Values("H1", "H2", "H3", "H4"));
        Assert.Equal(new[] { "3", "#DIV/0!", "6" }, Values("M1", "M2", "M3"));
        Assert.Equal(new[] { "14", "8", "#VALUE!", "#VALUE!", "#CALC!", "#CALC!", "#CALC!" },
            Values("G1", "N1", "P1", "Q1", "R1", "S1", "T1"));
        Assert.Null(calculation.SpillAt(sheet.Id, A("R1")));
        Assert.Null(calculation.SpillAt(sheet.Id, A("S1")));

        string[] Values(params string[] cells) => cells.Select(cell => Display(calculation, sheet, cell)).ToArray();
    }

    [Fact]
    public async Task NativeXlsxAndJworkRoundTripNamesAndLexicalTokensWithoutMaterializingSpills()
    {
        const string namedFormula = "=LAMBDA(height,LET(delta,4,MAP(SEQUENCE(height),LAMBDA(item,item*delta))))";
        var sheet = Sheet("Report", ("A1", "=BuildRows(3)"), ("C1", "=REDUCE(0,A1#,LAMBDA(total,item,total+item))"),
            ("E1", "=SCAN(0,{6,8;10,12},LAMBDA(total,item,total+item))"),
            ("G1", "=LET(func,LAMBDA(value,value+2),func(3))"),
            ("H1", "=LAMBDA(value,\"_xlpm.value\"&value)(\"x\")"));
        var document = new WorkbookDocument(Guid.NewGuid(), [sheet])
        {
            DefinedNames = [new(Guid.NewGuid(), "BuildRows", null, namedFormula)]
        };
        await using var author = ExcelSdk.FromDocument(document);
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var output = new MemoryStream();
            await author.SaveCopyAsync(output, format);
            if (format == Format.Xlsx) ValidateXlsx(output.ToArray());
            output.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("Lambda" + DocumentStore.Extension(format)));
            var restored = ExcelSdk.GetDocument(reopened);
            Assert.Equal(namedFormula, Assert.Single(restored.DefinedNames).Formula);
            Assert.Equal(sheet.Cells.ToDictionary(item => item.Key, item => item.Value.Input),
                restored.Sheets[0].Cells.ToDictionary(item => item.Key, item => item.Value.Input));
            var calculation = new WorkbookCalculation(restored);
            Assert.Equal(new[] { "12", "24", "36", "5", "_xlpm.valuex" },
                new[] { "A3", "C1", "F2", "G1", "H1" }.Select(cell => Display(calculation, restored.Sheets[0], cell)));
            if (format == Format.Xlsx)
            {
                Edit(reopened, new SetCells(restored.Sheets[0].Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("A1"), new("=BuildRows(2)"))));
                using var again = new MemoryStream();
                await reopened.SaveCopyAsync(again, format);
                ValidateXlsx(again.ToArray(), "A1:A2");
            }
        }
    }

    private static void ValidateXlsx(byte[] package, string range = "A1:A3")
    {
        using var document = SpreadsheetDocument.Open(new MemoryStream(package), false);
        Assert.Empty(new OpenXmlValidator(Version.Microsoft365).Validate(document));
        using var zip = new ZipArchive(new MemoryStream(package));
        const string expected = "_xlfn.LAMBDA(_xlpm.height,_xlfn.LET(_xlpm.delta,4,_xlfn.MAP(_xlfn.SEQUENCE(_xlpm.height),_xlfn.LAMBDA(_xlpm.item,_xlpm.item*_xlpm.delta))))";
        var definedName = Assert.Single(Read("xl/workbook.xml").Descendants(), item => item.Name.LocalName == "definedName");
        Assert.Equal(expected, definedName.Value);
        var formulas = Read("xl/worksheets/sheet1.xml").Descendants().Where(item => item.Name.LocalName == "f")
            .ToDictionary(item => (string)item.Parent!.Attribute("r")!);
        Assert.Equal(range, (string?)formulas["A1"].Attribute("ref"));
        Assert.Equal("_xlfn.REDUCE(0,_xlfn.ANCHORARRAY(A1),_xlfn.LAMBDA(_xlpm.total,_xlpm.item,_xlpm.total+_xlpm.item))", formulas["C1"].Value);
        Assert.Equal("_xlfn.LET(_xlpm.func,_xlfn.LAMBDA(_xlpm.value,_xlpm.value+2),_xlpm.func(3))", formulas["G1"].Value);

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
    private static CellRange R(string first, string last) => new(A(first), A(last));

    private static string Display(WorkbookCalculation book, Worksheet sheet, string address) =>
        book.Value(sheet.Id, A(address)).Display(culture: System.Globalization.CultureInfo.InvariantCulture);

    private static void Edit(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests.lambda", [edit]));
}
