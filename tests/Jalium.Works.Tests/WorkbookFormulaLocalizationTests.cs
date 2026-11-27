using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookFormulaLocalizationTests
{
    private const string Canonical = "=IF(SUM('Q,1''Mix'!$A$1,1.25)>4,SUM('Q,1''Mix'!$A$1,1.25),\"SUMME(1,2); \"\"Grüße\"\"\")";
    private const string German = "=WENN(SUMME('Q,1''Mix'!$A$1;1,25)>4;SUMME('Q,1''Mix'!$A$1;1,25);\"SUMME(1,2); \"\"Grüße\"\"\")";
    private const string CanonicalArray = "={1.25,2;3,4.5}";
    private const string GermanArray = "={1,25.2;3.4,5}";

    [Theory]
    [InlineData(WorksheetFormulaLocale.EnUs, Canonical, CanonicalArray)]
    [InlineData(WorksheetFormulaLocale.ZhCn, Canonical, CanonicalArray)]
    [InlineData(WorksheetFormulaLocale.DeDe, German, GermanArray)]
    public async Task LocalizedEditsUseIdenticalCanonicalXlsxAndCalculation(WorksheetFormulaLocale locale,
        string expression, string arrayExpression)
    {
        var inputs = Sheet("Q,1'Mix", ("A1", "3"));
        var report = Sheet("结果", ("C1", "prior"));
        var style = new CellStyle(Bold: true);
        report = report with { Cells = report.Cells.SetItem(A("C1"), new("prior", Style: style)) };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [inputs, report]));
        long revision = session.GetSnapshot().Revision;

        ExcelSdk.SetLocalizedFormula(session, report.Id, A("C1"), expression, locale, revision);
        Assert.Null(ExcelSdk.GetLocalizedFormula(session, report.Id, A("C1"), locale, revision));
        Assert.Equal(expression, ExcelSdk.GetLocalizedFormula(session, report.Id, A("C1"), locale));
        Assert.Equal(Canonical, ExcelSdk.GetDocument(session).Sheets[1].Cells[A("C1")].Input);
        Assert.Equal(style, ExcelSdk.GetDocument(session).Sheets[1].Cells[A("C1")].Style);
        ExcelSdk.SetLocalizedFormula(session, report.Id, A("E1"), arrayExpression, locale);
        Assert.Equal(arrayExpression, ExcelSdk.GetLocalizedFormula(session, report.Id, A("E1"), locale));
        Assert.Equal(4.25, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(report.Id, A("C1")).Number);

        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format);
            output.Position = 0;
            if (format == Format.Xlsx)
            {
                using var zip = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
                using var sheetXml = zip.GetEntry("xl/worksheets/sheet2.xml")!.Open();
                var data = XDocument.Load(sheetXml);
                Assert.Equal(new[] { Canonical[1..], CanonicalArray[1..] },
                    data.Descendants().Where(element => element.Name.LocalName == "f").Select(element => element.Value));
            }
            output.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(output, new WorksOpenOptions("跨语言" + DocumentStore.Extension(format)));
            var restored = ExcelSdk.GetDocument(reopened);
            var restoredReport = restored.Sheets[1];
            var calculation = new WorkbookCalculation(restored);
            Assert.Equal(Canonical, restoredReport.Cells[A("C1")].Input);
            Assert.Equal(CanonicalArray, restoredReport.Cells[A("E1")].Input);
            Assert.Equal(4.25, calculation.Value(restoredReport.Id, A("C1")).Number);
            Assert.Equal(4.5, calculation.Value(restoredReport.Id, A("F2")).Number);
            Assert.Equal(German, ExcelSdk.GetLocalizedFormula(reopened, restoredReport.Id, A("C1"), WorksheetFormulaLocale.DeDe));
        }

        Assert.True(session.Undo());
        Assert.Null(ExcelSdk.GetLocalizedFormula(session, report.Id, A("E1"), locale));
    }

    [Fact]
    public void PreservesStructuredReferenceHeadersAndBindingScopes()
    {
        var namedSheet = Sheet("Named");
        var otherSheet = Sheet("Other");
        var workbook = new WorkbookDocument(Guid.NewGuid(), [namedSheet, otherSheet])
        {
            DefinedNames = [new(Guid.NewGuid(), "SUMME", namedSheet.Id, "=LAMBDA(value,value*10)")]
        };
        const string canonical = "=SUMME(2)+SUM(1.5,2)+LET(SUMME,LAMBDA(item,item*2),SUMME(4))+SUM(Tariffs[SUMME, ;])";
        const string localizedProtected = "=SUMME(2)+SUM(1,5;2)+LET(SUMME;LAMBDA(item;item*2);SUMME(4))+SUM(Tariffs[SUMME, ;])";
        Assert.Equal(localizedProtected, ExcelSdk.LocalizeFormula(canonical, WorksheetFormulaLocale.DeDe, workbook, namedSheet.Id));
        Assert.True(ExcelSdk.TryCanonicalFormula(localizedProtected, WorksheetFormulaLocale.DeDe, out var restored, workbook, namedSheet.Id));
        Assert.Equal(canonical, restored);
        RoundTrip("=LET(SUMME,LAMBDA(item,item+1),SUMME(2)+SUM(3,4))",
            "=LET(SUMME;LAMBDA(item;item+1);SUMME(2)+SUM(3;4))", workbook, otherSheet.Id);
        RoundTrip("=LET(SUMME,SUM(1,2),SUMME+SUM(3,4))",
            "=LET(SUMME;SUMME(1;2);SUMME+SUM(3;4))", workbook, otherSheet.Id);
        RoundTrip("='Named'!SUMME(2)+SUM(1,2)+\u005ccanary",
            "='Named'!SUMME(2)+SUMME(1;2)+\u005ccanary", workbook, otherSheet.Id);
    }

    [Theory]
    [InlineData("=IF(TRUE,MAX(1.5E+1,.5),IFERROR(#N/A,#SPILL!))",
        "=WENN(WAHR;MAX(1,5E+1;,5);WENNFEHLER(#NV;#ÜBERLAUF!))")]
    [InlineData("={TRUE,FALSE;#REF!,#VALUE!}", "={WAHR.FALSCH;#BEZUG!.#WERT!}")]
    [InlineData("=MAP(SEQUENCE(2,2),LAMBDA(item,item+0.5))", "=KARTE(SEQUENZ(2;2);LAMBDA(item;item+0,5))")]
    [InlineData("=IF ( TRUE , \"unverändert: 1.0\\2;3,4\" , 0 ) ", "=WENN ( WAHR ; \"unverändert: 1.0\\2;3,4\" ; 0 ) ")]
    [InlineData("=IF('WAHR'!TRUE,TRUE,Table1[WAHR])", "=WENN('WAHR'!TRUE;WAHR;Table1[WAHR])")]
    public void ConvertsOnlyFormulaTokens(string canonical, string localized) => RoundTrip(canonical, localized);

    [Theory]
    [InlineData("=WENN(\"nicht abgeschlossen;1)")]
    [InlineData("=SUMME(A1,A2)")]
    [InlineData("={1\\2;3}")]
    public void LeavesMalformedLocalizedInputUnchanged(string formula)
    {
        Assert.False(ExcelSdk.TryCanonicalFormula(formula, WorksheetFormulaLocale.DeDe, out var unchanged));
        Assert.Equal(formula, unchanged);
    }

    [Fact]
    public void AcceptsAlternateGermanArraySeparator()
    {
        Assert.True(ExcelSdk.TryCanonicalFormula("={1,25\\2;3\\4,5}", WorksheetFormulaLocale.DeDe, out var canonical));
        Assert.Equal(CanonicalArray, canonical);
        Assert.Equal(GermanArray, ExcelSdk.LocalizeFormula(canonical, WorksheetFormulaLocale.DeDe));
    }

    private static void RoundTrip(string canonical, string localized, WorkbookDocument? workbook = null, Guid? sheetId = null)
    {
        Assert.Equal(localized, ExcelSdk.LocalizeFormula(canonical, WorksheetFormulaLocale.DeDe, workbook, sheetId));
        Assert.True(ExcelSdk.TryCanonicalFormula(localized, WorksheetFormulaLocale.DeDe, out var restored, workbook, sheetId));
        Assert.Equal(canonical, restored);
    }

    private static CellAddress A(string address) => CellAddress.TryParse(address, out var parsed) ? parsed : throw new ArgumentException(address);

    private static Worksheet Sheet(string name, params (string Address, string Input)[] values) =>
        new(Guid.NewGuid(), name, values.ToImmutableDictionary(value => A(value.Address), value => new Cell(value.Input)));
}
