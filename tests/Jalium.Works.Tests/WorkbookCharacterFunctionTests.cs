using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookCharacterFunctionTests
{
    private static WorkbookDocument Book(params (int Row, int Column, string Input)[] cells)
    {
        var sheet = Worksheet.Create("明细") with
        {
            Cells = cells.ToImmutableDictionary(item => new CellAddress(item.Row, item.Column), item => new Cell(item.Input))
        };
        return new(Guid.NewGuid(), [sheet]);
    }

    private static FormulaValue Value(string formula, WorkbookDateSystem system = WorkbookDateSystem.Excel1900)
    {
        var book = Book((0, 0, formula)) with { DateSystem = system };
        return new WorkbookCalculation(book).Value(book.Sheets[0].Id, default);
    }

    [Theory]
    [InlineData("""=LEFT("🧭京A")""", "🧭")]
    [InlineData("""=RIGHT("京A🧭",2)""", "A🧭")]
    [InlineData("""=MID("甲🧭乙",2,1)""", "🧭")]
    [InlineData("""=MID("甲🧭乙",3,99)""", "乙")]
    [InlineData("""=MID("甲🧭乙",4,99)""", "")]
    [InlineData("""=LEFT("甲🧭乙",2.9)""", "甲🧭")]
    [InlineData("""=RIGHT("甲乙",0)""", "")]
    [InlineData("""=LEFT("甲乙",1E30)""", "甲乙")]
    [InlineData("""=REPLACE("M🧭A",2,1,"😀")""", "M😀A")]
    [InlineData("""=REPLACE("M🧭A",2,0,"x")""", "Mx🧭A")]
    [InlineData("""=REPLACE("M🧭A",10,8,"x")""", "M🧭Ax")]
    [InlineData("""=SUBSTITUTE("abaaba","ab","AB",2)""", "abaABa")]
    [InlineData("""=SUBSTITUTE("abaaba","ab","AB",3)""", "abaaba")]
    [InlineData("""=SUBSTITUTE("甲甲甲","甲甲","乙")""", "乙甲")]
    [InlineData("""=SUBSTITUTE("aa","","b")""", "aa")]
    [InlineData("""=PROPER("hELLO.woRLD 7teST")""", "Hello.World 7Test")]
    [InlineData("""=REPT("👍",3.8)""", "👍👍👍")]
    [InlineData("""=REPT("",1E99)""", "")]
    [InlineData("""=CLEAN(CHAR(9)&"甲"&CHAR(10)&"乙"&CHAR(13))""", "甲乙")]
    [InlineData("""=T(12)""", "")]
    [InlineData("""=T("0012")""", "0012")]
    [InlineData("""=UNICHAR(UNICODE("🧭北"))""", "🧭")]
    [InlineData("""=CHAR(CODE("中"))""", "中")]
    [InlineData("""=CHAR(65)""", "A")]
    public void TextResultsAreTypedAndPreserveUnicode(string formula, string expected) =>
        Assert.Equal(FormulaValue.String(expected), Value(formula));

    [Theory]
    [InlineData("""=LEN("é🧭")""", 3)]
    [InlineData("""=LEN("✈️")""", 2)]
    [InlineData("""=UNICODE("🧭")""", 0x1f9ed)]
    [InlineData("""=CODE("中国")""", 0xd6d0)]
    [InlineData("""=FIND("a","🧭Aa")""", 3)]
    [InlineData("""=FIND("*","x?*")""", 3)]
    [InlineData("""=FIND("","abc",2)""", 2)]
    [InlineData("""=SEARCH("a","🧭Aa")""", 2)]
    [InlineData("""=SEARCH("A?B","xxa🧭b!!")""", 3)]
    [InlineData("""=SEARCH("~*~?~~","xx*?~")""", 3)]
    [InlineData("""=SEARCH("甲*乙?丙","😀甲甲乙1丙")""", 2)]
    [InlineData("""=SEARCH("*?b","🚀acb",2)""", 2)]
    [InlineData("""=SEARCH("a","AaA",3)""", 3)]
    [InlineData("""=LENB("A中1文")""", 6)]
    [InlineData("""=FINDB("B","甲AB")""", 4)]
    [InlineData("""=SEARCHB("a?","甲A乙")""", 3)]
    [InlineData("""=NUMBERVALUE("2.500,27",",",".")""", 2500.27)]
    [InlineData("""=NUMBERVALUE(" 3 5%% ")""", 0.0035)]
    [InlineData("""=NUMBERVALUE("12 000.50","."," ")""", 12000.5)]
    [InlineData("""=NUMBERVALUE("")""", 0)]
    public void SearchAndCodePositionsAreIndependentOfTheUiCulture(string formula, double expected)
    {
        var actual = Value(formula);
        Assert.Equal(FormulaValueKind.Number, actual.Kind);
        Assert.Equal(expected, actual.Number, 10);
    }

    [Theory]
    [InlineData("""=LEFTB("A文B",2)""", "A ")]
    [InlineData("""=RIGHTB("A文B",2)""", " B")]
    [InlineData("""=MIDB("甲乙丙",2,4)""", " 乙 ")]
    [InlineData("""=MIDB("甲乙丙",3,2)""", "乙")]
    [InlineData("""=MIDB("甲乙",2,1)""", " ")]
    [InlineData("""=REPLACEB("A文B",2,2,"x")""", "AxB")]
    [InlineData("""=REPLACEB("A文B",3,1,"x")""", "A xB")]
    public void ByteSlicesFillIncompleteCharacters(string formula, string expected) =>
        Assert.Equal(FormulaValue.String(expected), Value(formula));

    [Theory]
    [InlineData("""=FIND("ab","AB")""", "#VALUE!")]
    [InlineData("""=FIND("a","a",0)""", "#VALUE!")]
    [InlineData("""=SEARCH("ab*cd","AB")""", "#VALUE!")]
    [InlineData("""=MID("x",0,1)""", "#VALUE!")]
    [InlineData("""=MID("x",1,-1)""", "#VALUE!")]
    [InlineData("""=RIGHT("x",-1)""", "#VALUE!")]
    [InlineData("""=LEFT("x",1,2)""", "#VALUE!")]
    [InlineData("""=REPLACE("x",0,1,"z")""", "#VALUE!")]
    [InlineData("""=SUBSTITUTE("x","x","y",0)""", "#VALUE!")]
    [InlineData("""=REPT("ab",16384)""", "#VALUE!")]
    [InlineData("""=REPT("x",-2)""", "#VALUE!")]
    [InlineData("""=UNICHAR(0)""", "#VALUE!")]
    [InlineData("""=UNICHAR(55296)""", "#N/A")]
    [InlineData("""=UNICHAR(1114112)""", "#VALUE!")]
    [InlineData("""=UNICODE("")""", "#VALUE!")]
    [InlineData("""=CODE("")""", "#VALUE!")]
    [InlineData("""=CODE("🧭")""", "#VALUE!")]
    [InlineData("""=CHAR(0)""", "#VALUE!")]
    [InlineData("""=CHAR(99999)""", "#VALUE!")]
    [InlineData("""=LENB("🧭")""", "#VALUE!")]
    [InlineData("""=NUMBERVALUE("1.2.3")""", "#VALUE!")]
    [InlineData("""=NUMBERVALUE("1.2,3")""", "#VALUE!")]
    [InlineData("""=NUMBERVALUE("1",",",",")""", "#VALUE!")]
    [InlineData("""=TEXT(12,"0.0.0")""", "#VALUE!")]
    [InlineData("""=RIGHT(1/0,1)""", "#DIV/0!")]
    [InlineData("""=SUBSTITUTE("ab","a",NA())""", "#N/A")]
    [InlineData("""=T(NA())""", "#N/A")]
    public void ErrorsStayDistinctFromTextAndDoNotEscapeTheEngine(string formula, string expected) =>
        Assert.Equal(FormulaValue.Error(expected), Value(formula));

    [Fact]
    public void TypedTextUsesWorkbookDatesAndInvariantFormatCodes()
    {
        Assert.Equal(FormulaValue.Boolean(false), Value("""=EXACT("A","a")"""));
        Assert.Equal(FormulaValue.Boolean(true), Value("""=EXACT("甲","甲")"""));
        Assert.Equal(FormulaValue.String("0012"), Value("""=TEXT(12,"0000")"""));
        Assert.Equal(FormulaValue.String("12.50%"), Value("""=TEXT(0.125,"0.00%")"""));
        Assert.Equal(FormulaValue.String("1900-02-29"), Value("""=TEXT(60,"yyyy-mm-dd")"""));
        Assert.Equal(FormulaValue.String("1904-01-01"), Value("""=TEXT(0,"yyyy-mm-dd")""", WorkbookDateSystem.Excel1904));
        Assert.Equal(32767, Value("""=REPT("x",32767)""").Text!.Length);
    }

    [Fact]
    public void TextFunctionsBroadcastAndRespectSpillObstructionsAndRecalculation()
    {
        var book = Book((0, 0, "甲🧭A"), (1, 0, "乙🧭B"), (0, 1, "=MID(A1:A2,{1,2,3},1)"),
            (0, 5, "=LEN(A1:A2)"), (0, 6, "=LOWER(D1:D2)"));
        var sheet = book.Sheets[0];
        var engine = new WorkbookCalculation(book);
        Assert.Equal(FormulaValue.String("甲"), engine.Value(sheet.Id, new(0, 1)));
        Assert.Equal(FormulaValue.String("🧭"), engine.Value(sheet.Id, new(1, 2)));
        Assert.Equal(FormulaValue.String("B"), engine.Value(sheet.Id, new(1, 3)));
        Assert.Equal(FormulaValue.Numeric(3), engine.Value(sheet.Id, new(1, 5)));
        Assert.Equal(FormulaValue.String("b"), engine.Value(sheet.Id, new(1, 6)));
        var changed = sheet with { Cells = sheet.Cells.SetItem(new(1, 0), new("乙🧭C")) };
        var updated = engine.WithDocument(book with { Sheets = [changed] });
        Assert.Equal(FormulaValue.String("c"), updated.Value(sheet.Id, new(1, 6)));
        var blocked = sheet with { Cells = sheet.Cells.Add(new(1, 2), new("占用")) };
        Assert.Equal(FormulaValue.Error("#SPILL!"), new WorkbookCalculation(book with { Sheets = [blocked] }).Value(sheet.Id, new(0, 1)));
    }

    [Fact]
    public void TextFunctionsParticipateInLocalizedAndNamedFormulas()
    {
        const string canonical = """=SUBSTITUTE(MID("甲.乙",2,2),".",UNICHAR(65))""";
        const string german = """=WECHSELN(TEIL("甲.乙";2;2);".";UNIZEICHEN(65))""";
        Assert.Equal(german, WorkbookCalculation.LocalizeFormula(canonical, WorksheetFormulaLocale.DeDe));
        Assert.True(WorkbookCalculation.TryCanonicalFormula(german, WorksheetFormulaLocale.DeDe, out var result));
        Assert.Equal(canonical, result);
        Assert.Equal(FormulaValue.String("A乙"), Value(result));
        Assert.Equal(FormulaValue.Numeric(3), Value("=LET(MID,LAMBDA(x,x+1),MID(2))"));
    }

    [Theory]
    [InlineData(WorksFormat.Xls)]
    [InlineData(WorksFormat.Xlt)]
    [InlineData(WorksFormat.Ods)]
    public async Task FormatSpecificFunctionsRemainEditableAcrossExports(WorksFormat format)
    {
        string[] formulas = format == WorksFormat.Ods
            ? ["=UNICHAR(UNICODE(A1))", """=NUMBERVALUE("1.234,56",",",".")""", "=MID(A1,2,1)"]
            : ["""=FINDB("A",A1)""", """=SEARCHB("a",A1)""", """=REPLACEB(A1,3,1,"B")""",
                "=LEFTB(A1,2)", "=RIGHTB(A1,1)", "=MIDB(A1,3,1)", "=LENB(A1)"];
        var book = Book((0, 0, "中A"));
        var sheet = book.Sheets[0];
        var cells = sheet.Cells.ToBuilder();
        for (int i = 0; i < formulas.Length; i++) cells[new(i, 1)] = new(formulas[i]);
        book = book with { Sheets = [sheet with { Cells = cells.ToImmutable() }] };
        await using var session = ExcelSdk.FromDocument(book);
        Assert.DoesNotContain(session.PreviewSave(format).Notices, item =>
            item.Code is "XLS-BIFF-EXPORT-FUNCTION" or "XLS-BIFF-EXPORT-FORMULA" or "EXPORT-ODS-FORMULA");
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, format, allowLoss: true);
        output.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(output, new("明细" + DocumentStore.Extension(format)));
        var reopened = ExcelSdk.GetDocument(restored);
        var stored = reopened.Sheets.Single();
        var before = new WorkbookCalculation(book);
        var after = new WorkbookCalculation(reopened);
        for (int i = 0; i < formulas.Length; i++)
        {
            var address = new CellAddress(i, 1);
            Assert.True(stored.Cells[address].IsFormula);
            Assert.Contains(formulas[i].Split('(')[0].TrimStart('='), stored.Cells[address].Input);
            var value = before.Value(sheet.Id, address);
            Assert.NotEqual(FormulaValueKind.Error, value.Kind);
            Assert.Equal(value, after.Value(stored.Id, address));
        }
    }

    [Fact]
    public async Task ReopensNativeAndPackageFormulasWithCorrectPrefixesAndResults()
    {
        var book = Book((0, 0, "粤🧭0012"), (0, 1, "=RIGHT(A1,4)"), (1, 1, """=TEXT(NUMBERVALUE(B1),"00000")"""),
            (2, 1, "=UNICHAR(UNICODE(MID(A1,2,1)))"), (3, 1, """=MIDB("京A",3,1)"""));
        await using var author = ExcelSdk.FromDocument(book);
        foreach (var format in new[] { WorksFormat.Xlsx, WorksFormat.Works })
        {
            using var copy = new MemoryStream();
            await author.SaveCopyAsync(copy, format, allowLoss: true);
            if (format == WorksFormat.Xlsx)
            {
                using var zip = new ZipArchive(copy, ZipArchiveMode.Read, true);
                using var xml = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
                var formulas = XElement.Load(xml).Descendants().Where(element => element.Name.LocalName == "f")
                    .Select(element => element.Value).ToArray();
                Assert.Contains("RIGHT(A1,4)", formulas);
                Assert.Contains("_xlfn.UNICHAR(_xlfn.UNICODE(MID(A1,2,1)))", formulas);
                Assert.Contains("""TEXT(_xlfn.NUMBERVALUE(B1),"00000")""", formulas);
            }
            copy.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(copy, new("明细" + DocumentStore.Extension(format)));
            var document = ExcelSdk.GetDocument(reopened);
            var sheetId = document.Sheets[0].Id;
            var engine = new WorkbookCalculation(document);
            Assert.Equal(FormulaValue.String("0012"), engine.Value(sheetId, new(0, 1)));
            Assert.Equal(FormulaValue.String("00012"), engine.Value(sheetId, new(1, 1)));
            Assert.Equal(FormulaValue.String("🧭"), engine.Value(sheetId, new(2, 1)));
            Assert.Equal(FormulaValue.String("A"), engine.Value(sheetId, new(3, 1)));
            Assert.DoesNotContain(ExcelSdk.InspectFunctionCompatibility(reopened).Functions,
                item => item.Support is WorkbookFunctionSupport.PreserveOnly or WorkbookFunctionSupport.Unknown);
        }
    }
}
