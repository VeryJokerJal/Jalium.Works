using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookFunctionTests
{
    private static WorkbookDocument Book(params string[] formulas) => new(Guid.NewGuid(),
        [Worksheet.Create("报表") with { Cells = formulas.Select((formula, row) => (formula, row))
            .ToImmutableDictionary(item => new CellAddress(item.row, 0), item => new Cell(item.formula)) }]);

    private static FormulaValue Evaluate(string formula)
    {
        var book = Book(formula);
        return new WorkbookCalculation(book).Value(book.Sheets[0].Id, default);
    }

    [Fact]
    public void CatalogHasStableSignaturesAndIndependentVersionServiceAndCalculationStatus()
    {
        var functions = ExcelSdk.GetFunctionCatalog();
        Assert.Equal(functions.Length, functions.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(functions, item =>
        {
            Assert.Same(item, WorkbookFunctionCatalog.Find(item.Name.ToLowerInvariant()));
            Assert.StartsWith(item.Name + "(", item.Signature);
            Assert.Equal(item.Support == WorkbookFunctionSupport.ServiceUnavailable, item.Service != WorkbookFunctionService.None);
        });
        Assert.Equal(ExcelFunctionVersion.Excel2021, WorkbookFunctionCatalog.Find("_xlfn._xlws.Filter")!.MinimumVersion);
        Assert.Equal(ExcelFunctionVersion.Excel2024, WorkbookFunctionCatalog.Find("IMAGE")!.MinimumVersion);
        Assert.Equal(WorkbookFunctionSupport.Subset, WorkbookFunctionCatalog.Find("_xlfn.REGEXTEST")!.Support);
        Assert.Equal(WorkbookFunctionSupport.PreserveOnly, WorkbookFunctionCatalog.Find("PIVOTBY")!.Support);
        Assert.Contains("field_relationship", WorkbookFunctionCatalog.Find("GROUPBY")!.Signature);
        Assert.Equal(WorkbookFunctionService.Translation, WorkbookFunctionCatalog.Find("DETECTLANGUAGE")!.Service);
        Assert.Equal(WorkbookFunctionService.Cube, WorkbookFunctionCatalog.Find("CUBEVALUE")!.Service);
        Assert.False(WorkbookFunctionCatalog.Find("IFERROR")!.UsesFuturePrefix);
        Assert.Null(WorkbookFunctionCatalog.Find("USER_xlfn.IMAGE"));
    }

    [Fact]
    public async Task InspectionGroupsCallsByVersionWithoutExecutingThemOrIncludingArguments()
    {
        var book = Book("""=IFERROR(IMAGE("https://example.invalid/private"),"TRANSLATE(")""",
            """=_xlfn.IMAGE("private")""", "=SUM(1,2)", "=SEQUENCE(3)", "=PIVOTBY(A1,A2,A3,SUM)");
        await using var session = ExcelSdk.FromDocument(book);
        var revision = session.GetSnapshot().Revision;
        var report = ExcelSdk.InspectFunctionCompatibility(session, ExcelFunctionVersion.Excel2021, revision);
        Assert.Equal(5, report.FormulasChecked);
        Assert.Equal(0, report.FormulasSkipped);
        Assert.Equal(["IMAGE", "PIVOTBY"], report.Functions.Where(item => item.RequiresNewerVersion).Select(item => item.Name));
        var image = Assert.Single(report.Functions, item => item.Name == "IMAGE");
        Assert.Equal(2, image.Calls);
        Assert.Equal("报表!A1", image.Location);
        Assert.Equal(new WorksheetFormulaCell(book.Sheets[0].Id, default), image.FirstCell);
        Assert.DoesNotContain("private", image.ToString());
        Assert.DoesNotContain(report.Functions, item => item.Name == "TRANSLATE");
        var latest = report.ForTarget(ExcelFunctionVersion.Microsoft365);
        Assert.DoesNotContain(latest.Functions, item => item.RequiresNewerVersion);
        Assert.Equal(ExcelSdk.InspectFunctionCompatibility(session).Functions.ToArray(), latest.Functions.ToArray());
        Assert.Same(report, report.ForTarget(report.Target));
        Assert.Throws<ArgumentOutOfRangeException>(() => report.ForTarget((ExcelFunctionVersion)1234));
        Assert.Equal(revision, session.GetSnapshot().Revision);
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkbookFunctionCompatibility.Inspect(book, (ExcelFunctionVersion)1234));
        Assert.Throws<OperationCanceledException>(() => WorkbookFunctionCompatibility.Inspect(book, cancellationToken: new(true)));
    }

    [Fact]
    public void IgnoreQuotedNamesTableHeadersAndLambdaShadowingButKeepUnregisteredFutureCalls()
    {
        var book = Book("""=LET(IMAGE,LAMBDA(x,x+1),IMAGE(2))""", "=Table1[TRANSLATE(]", "='GROUPBY('!A1",
            "=myFunction(2)", "=_xlfn.UNKNOWNFN(B1)", "='Quoted sheet'!IMAGE(3)", "=REGEXTEST(A1,B1)");
        book = book with { DefinedNames = [new(Guid.NewGuid(), "myFunction", null, "=LAMBDA(x,x*2)")] };
        var report = WorkbookFunctionCompatibility.Inspect(book);
        Assert.DoesNotContain(report.Functions, item => item.Name is "IMAGE" or "GROUPBY" or "TRANSLATE" or "MYFUNCTION");
        Assert.Equal(WorkbookFunctionSupport.Unknown, Assert.Single(report.Functions, item => item.Name == "UNKNOWNFN").Support);
        Assert.Null(WorkbookFunctionCompatibility.InspectCell(book, book.Sheets[0].Id, new(3, 0)));
        Assert.Equal("UNKNOWNFN", WorkbookFunctionCompatibility.InspectCell(book, book.Sheets[0].Id, new(4, 0))!.Name);
    }

    [Fact]
    public void ProtectedFormulasAndHiddenSheetsAndNamesDoNotLeak()
    {
        var book = Book("=IMAGE(B1)", "=SUM(1)");
        var sheet = book.Sheets[0];
        sheet = sheet with { Protection = new(), Cells = sheet.Cells.SetItem(default,
            sheet.Cells[default] with { Style = new() { HiddenFormula = true } }) };
        var hidden = Book("=GROUPBY(A1,B1,SUM)").Sheets[0] with { Name = "隐藏", Visibility = WorksheetVisibility.VeryHidden };
        book = book with { Sheets = [sheet, hidden], DefinedNames = [new(Guid.NewGuid(), "internalName", null, "=TRANSLATE(A1)", true)] };
        var report = WorkbookFunctionCompatibility.Inspect(book);
        Assert.Equal(3, report.FormulasSkipped);
        Assert.Equal("SUM", Assert.Single(report.Functions).Name);
        Assert.Null(WorkbookFunctionCompatibility.InspectCell(book, sheet.Id, default));
    }

    [Fact]
    public void IncludesNamesValidationsAndConditionalFormulaLocations()
    {
        var book = Book("123");
        var range = new CellRange(new(2, 0), new(7, 0));
        var sheet = book.Sheets[0] with
        {
            Validations = [new(Guid.NewGuid(), range, WorksheetValidationKind.Custom) { FirstFormula = "=REGEXTEST(A3,B3)" }],
            ConditionalFormats = [new(Guid.NewGuid(), [range], new FormulaCondition("=ISFORMULA(A3)"), new(Bold: true))]
        };
        book = book with { Sheets = [sheet], DefinedNames = [new(Guid.NewGuid(), "summary", null, "=GROUPBY(A1,B1,SUM)")] };
        var report = WorkbookFunctionCompatibility.Inspect(book);
        Assert.Equal(3, report.FormulasChecked);
        Assert.Equal("名称 · summary", Assert.Single(report.Functions, item => item.Name == "GROUPBY").Location);
        Assert.Equal(new WorksheetFormulaCell(sheet.Id, new(2, 0)), Assert.Single(report.Functions, item => item.Name == "REGEXTEST").FirstCell);
        Assert.Contains(report.Functions, item => item.Name == "ISFORMULA");
    }

    [Theory]
    [InlineData(WorksFormat.Xls)]
    [InlineData(WorksFormat.Xlt)]
    public async Task LegacyExportIdentifiesEachIncompatibleFunctionAndStillRefusesLoss(WorksFormat format)
    {
        await using var session = ExcelSdk.FromDocument(Book("=SUM(1,2)", "=SEQUENCE(2)", "=GROUPBY(A1,B1,SUM)",
            """=TRANSLATE("private")""", "=SEQUENCE(1)"));
        var preview = session.PreviewSave(format);
        Assert.True(preview.RequiresNewDestination);
        var issues = preview.Notices.Where(item => item.Code == "XLS-BIFF-EXPORT-FUNCTION").ToArray();
        Assert.Equal(3, issues.Length);
        Assert.Contains(issues, item => item.Message.Contains("SEQUENCE") && item.Message.Contains("2 次") && item.Location == "报表!A2");
        Assert.Contains(issues, item => item.Message.Contains("GROUPBY"));
        Assert.Contains(issues, item => item.Message.Contains("TRANSLATE") && !item.Message.Contains("private"));
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveCopyAsync(output, format, allowLoss: true));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task DistinguishesWriterLimitationsFromVersionAndLocalCalculation()
    {
        await using var session = ExcelSdk.FromDocument(Book("=SIN(0)", "=CONVERT(1,\"m\",\"cm\")"));
        var report = ExcelSdk.InspectFunctionCompatibility(session, ExcelFunctionVersion.Excel97To2003);
        Assert.All(report.Functions, item =>
        {
            Assert.False(item.RequiresNewerVersion);
            Assert.Equal(WorkbookFunctionSupport.PreserveOnly, item.Support);
        });
        var issue = Assert.Single(session.PreviewSave(WorksFormat.Xls).Notices, item => item.Code == "XLS-BIFF-EXPORT-FUNCTION");
        Assert.Contains("CONVERT", issue.Message);
        Assert.Contains("写入器", issue.Message);
    }

    [Fact]
    public async Task PackagePreservesUnsupportedPrefixedAndUnknownFormulasAndRecalculatesRegex()
    {
        var book = Book("""=_xlfn.TRANSLATE("保留原式","zh","en")""", "=_xlfn.UNKNOWNFN(B1)",
            """=REGEXEXTRACT("单号0012","\d+")""", "=GROUPBY(B1:B3,C1:C3,SUM)", "=\"IMAGE(\"&\"abc\"",
            "=LET(IMAGE,LAMBDA(x,x+1),IMAGE(2))");
        await using var session = ExcelSdk.FromDocument(book);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, WorksFormat.Xlsx, allowLoss: true);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, true))
        using (var xml = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open())
        {
            var text = XElement.Load(xml).Descendants().Where(node => node.Name.LocalName == "f").Select(node => node.Value).ToArray();
            Assert.Contains("_xlfn.GROUPBY(B1:B3,C1:C3,SUM)", text);
            Assert.Contains("""_xlfn.REGEXEXTRACT("单号0012","\d+")""", text);
            Assert.Contains("""_xlfn.TRANSLATE("保留原式","zh","en")""", text);
            Assert.Contains("\"IMAGE(\"&\"abc\"", text);
            Assert.Contains("_xlfn.LET(_xlpm.IMAGE,_xlfn.LAMBDA(_xlpm.x,_xlpm.x+1),_xlpm.IMAGE(2))", text);
        }
        stream.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(stream, new("版本.xlsx"));
        var restored = ExcelSdk.GetDocument(reopened);
        var sheet = restored.Sheets[0];
        Assert.Equal(book.Sheets[0].Cells[default].Input, sheet.Cells[default].Input);
        Assert.Equal("=_xlfn.UNKNOWNFN(B1)", sheet.Cells[new(1, 0)].Input);
        var engine = new WorkbookCalculation(restored);
        Assert.Equal(FormulaValue.String("0012"), engine.Value(sheet.Id, new(2, 0)));
        Assert.Equal(FormulaValue.Numeric(3), engine.Value(sheet.Id, new(5, 0)));
        Assert.Equal(WorkbookFunctionSupport.ServiceUnavailable, WorkbookFunctionCompatibility.InspectCell(restored, sheet.Id, default)!.Support);
    }

    [Fact]
    public void ExternalFunctionsPreserveUnverifiedImportState()
    {
        var book = Book("=TRANSLATE(B1)");
        var sheet = book.Sheets[0];
        sheet = sheet with { Cells = sheet.Cells.SetItem(default, sheet.Cells[default] with { ImportedCache = "旧译文" }) };
        book = book with { Sheets = [sheet] };
        var reading = new WorkbookCalculation(book).Inspect(sheet.Id, default);
        Assert.Equal(FormulaValue.Error("#NAME?"), reading.Value);
        Assert.Equal(FormulaValue.String("旧译文"), reading.ImportedStaleValue);
        Assert.True(reading.NeedsRecalculation);
    }

    [Theory]
    [InlineData("""=REGEXTEST("AB-321","^ab-\d+$",1)""", "TRUE")]
    [InlineData("""=REGEXTEST("AB-321","^ab-\d+$")""", "FALSE")]
    [InlineData("""=REGEXEXTRACT("A-0012 B-7","\d+")""", "0012")]
    [InlineData("""=REGEXREPLACE("A-12 B-23","([A-Z])-(\d+)","$2/$1")""", "12/A 23/B")]
    [InlineData("""=REGEXREPLACE("甲3乙4丙5","\d","·",-2)""", "甲3乙·丙5")]
    [InlineData("""=REGEXREPLACE("AaA","a","x",2,1)""", "AxA")]
    [InlineData("""=REGEXREPLACE("abc","z","x")""", "abc")]
    [InlineData("""=REGEXEXTRACT("abc","\d+")""", "#N/A")]
    [InlineData("""=REGEXEXTRACT("abc","(",0)""", "#VALUE!")]
    [InlineData("""=REGEXTEST("abc","(?=a)")""", "#VALUE!")]
    [InlineData("""=REGEXREPLACE("abc","a","b",0,2)""", "#VALUE!")]
    [InlineData("""=REGEXTEST(1/0,"a")""", "#DIV/0!")]
    public void RegexScalars(string formula, string expected) => Assert.Equal(expected, Evaluate(formula).Display());

    [Theory]
    [InlineData("""=REGEXEXTRACT("甲23乙045","\d+",1)""")]
    [InlineData("""=REGEXEXTRACT("甲23乙045","甲(\d+)乙(\d+)",2)""")]
    public void RegexExtractSpillsHorizontallyAndRespectsObstructions(string formula)
    {
        var book = Book(formula);
        var sheet = book.Sheets[0];
        var engine = new WorkbookCalculation(book);
        Assert.Equal(FormulaValue.String("23"), engine.Value(sheet.Id, default));
        Assert.Equal(FormulaValue.String("045"), engine.Value(sheet.Id, new(0, 1)));
        var blocked = book with { Sheets = [sheet with { Cells = sheet.Cells.Add(new(0, 1), new("occupant")) }] };
        Assert.Equal(FormulaValue.Error("#SPILL!"), new WorkbookCalculation(blocked).Value(sheet.Id, default));
    }

    [Fact]
    public void RegexOperationsBoundExpansionAndRespectColumnInput()
    {
        var book = Book("""=REGEXEXTRACT(A2:A3,"\d+")""", "a007", "b12");
        var sheet = book.Sheets[0];
        sheet = sheet with { Cells = sheet.Cells.Remove(default).Add(new(0, 1), sheet.Cells[default]) };
        var calculation = new WorkbookCalculation(book with { Sheets = [sheet] });
        Assert.Equal(FormulaValue.String("007"), calculation.Value(sheet.Id, new(0, 1)));
        Assert.Equal(FormulaValue.String("12"), calculation.Value(sheet.Id, new(1, 1)));
        Assert.Equal(FormulaValue.Error("#LIMIT!"), Evaluate($"=REGEXTEST(\"x\",\"{new string('x', 1025)}\")"));
        Assert.Equal(FormulaValue.Error("#LIMIT!"), Evaluate($"=REGEXREPLACE(\"{new string('a', 450)}\",\"a\",\"{new string('b', 80)}\")"));
    }
}
