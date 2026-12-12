using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookFormulaDiagnosticTests
{
    private static WorkbookDocument Book(params string[] cells) => new(Guid.NewGuid(),
        [Worksheet.Create("明细") with { Cells = cells.Select((input, row) => (input, row))
            .ToImmutableDictionary(item => new CellAddress(item.row, 0), item => new Cell(item.input)) }]);

    private static FormulaValue Value(string formula)
    {
        var book = Book(formula);
        return new WorkbookCalculation(book).Value(book.Sheets[0].Id, default);
    }

    [Theory]
    [InlineData("||SUM(1)", WorksheetFormulaIssue.MissingEquals)]
    [InlineData("=||", WorksheetFormulaIssue.ExpectedOperand)]
    [InlineData("=1+   ||", WorksheetFormulaIssue.ExpectedOperand)]
    [InlineData("=1+|*|2", WorksheetFormulaIssue.ExpectedOperand)]
    [InlineData("=SUM(1+|)|", WorksheetFormulaIssue.ExpectedOperand)]
    [InlineData("=SUM(1, (2+3) ||", WorksheetFormulaIssue.ExpectedParenthesis)]
    [InlineData("=SUM(1)|)|", WorksheetFormulaIssue.UnexpectedToken)]
    [InlineData("=SUM(1|;|2)", WorksheetFormulaIssue.InvalidSeparator)]
    [InlineData("=2+|>=|3", WorksheetFormulaIssue.ExpectedOperand)]
    [InlineData("=1 + |1.2.3|*5", WorksheetFormulaIssue.InvalidNumber)]
    [InlineData("=SUM(|1e+|)", WorksheetFormulaIssue.InvalidNumber)]
    [InlineData("=1|#|", WorksheetFormulaIssue.InvalidSpill)]
    [InlineData("=1 + |\"姓名\"\"甲|", WorksheetFormulaIssue.UnclosedString)]
    [InlineData("=|'Jan''s data!A1|", WorksheetFormulaIssue.UnclosedSheetName)]
    [InlineData("='Jan''s data'|A1|", WorksheetFormulaIssue.ExpectedSheetSeparator)]
    [InlineData("='Jan''s data'!||", WorksheetFormulaIssue.ExpectedReference)]
    [InlineData("=SUM(Table1|[[#Data],[值]|", WorksheetFormulaIssue.UnclosedBracket)]
    [InlineData("={1,2; |3|}", WorksheetFormulaIssue.UnevenArray)]
    [InlineData("={1,|B1+2|}", WorksheetFormulaIssue.InvalidArrayValue)]
    [InlineData("={1,2||", WorksheetFormulaIssue.ExpectedBrace)]
    [InlineData("=\"北京🧭\" & |👩‍💻|", WorksheetFormulaIssue.ExpectedOperand)]
    [InlineData("=5+|?\u0301|", WorksheetFormulaIssue.ExpectedOperand)]
    [InlineData("=SUM(1+|👨‍👩‍👧|,3)", WorksheetFormulaIssue.ExpectedOperand)]
    [InlineData("=\"保密\" |\"a\"\"b\"|", WorksheetFormulaIssue.UnexpectedToken)]
    public void ReportsOriginalTokenOrInsertionPoint(string marked, WorksheetFormulaIssue code)
    {
        Check(marked, code);
    }

    [Theory]
    [InlineData("=R[-1]C[3]+RC+|*|5", WorksheetFormulaIssue.ExpectedOperand)]
    [InlineData("=SUM(R1C1,C[-1],RC[1]||", WorksheetFormulaIssue.ExpectedParenthesis)]
    [InlineData("=SUM(R[1]:R[4])+|*|25", WorksheetFormulaIssue.ExpectedOperand)]
    [InlineData("=R1C1% |RC[-1]|", WorksheetFormulaIssue.UnexpectedToken)]
    [InlineData("=RC+|A2|", WorksheetFormulaIssue.InvalidReferenceStyle)]
    [InlineData("=R1:|C2|", WorksheetFormulaIssue.InvalidReferenceStyle)]
    [InlineData("=RC+|R[1048576]C|", WorksheetFormulaIssue.InvalidReferenceStyle)]
    [InlineData("=SUMME(Z[-1]S;1,25;|*|3)", WorksheetFormulaIssue.ExpectedOperand, WorksheetFormulaLocale.DeDe)]
    [InlineData("=WENNNV(ZS;|1,2,3|)", WorksheetFormulaIssue.InvalidNumber, WorksheetFormulaLocale.DeDe)]
    public void ReferenceConversionPreservesDisplayedCoordinates(string marked, WorksheetFormulaIssue code,
        WorksheetFormulaLocale locale = WorksheetFormulaLocale.EnUs) =>
        Check(marked, code, locale, WorkbookReferenceStyle.R1C1);

    private static void Check(string marked, WorksheetFormulaIssue code,
        WorksheetFormulaLocale locale = WorksheetFormulaLocale.EnUs, WorkbookReferenceStyle style = WorkbookReferenceStyle.A1)
    {
        var parts = marked.Split('|');
        var formula = string.Concat(parts);
        var diagnostic = Assert.IsType<WorksheetFormulaDiagnostic>(ExcelSdk.DiagnoseFormula(formula, locale, style, new(4, 2)));
        Assert.Equal(code, diagnostic.Code);
        Assert.Equal(parts[0].Length, diagnostic.Start);
        Assert.Equal(parts[1], formula.Substring(diagnostic.Start, diagnostic.Length));
        Assert.DoesNotContain("保密", diagnostic.ToString());
        Assert.NotEmpty(diagnostic.Message);
        if (style == WorkbookReferenceStyle.A1 && formula.Length > 1 && formula.StartsWith('='))
            Assert.Equal(FormulaValue.Error("#PARSE!"), Value(formula));
    }

    [Theory]
    [InlineData("=_xlfn.UNKNOWN_FN(A1,,\"a\"\"b\")")]
    [InlineData("=IFERROR(#N/A,NA())")]
    [InlineData("=SUM((A1:B2,C1:C3))")]
    [InlineData("=LAMBDA(x,x+1)(3)")]
    [InlineData("='Jan''s data'!A1+Sheet1!$B$2")]
    [InlineData("=SUM(Table1[[#Data],[值]])")]
    [InlineData("={-1,2;\"甲🧭\",#N/A}")]
    [InlineData("=A1#")]
    [InlineData("=IFNA(1)")]
    public void SyntaxIsIndependentOfNameResolutionEvaluationAndArity(string input) =>
        Assert.Null(ExcelSdk.DiagnoseFormula(input));

    [Fact]
    public void ParserBudgetsAndArgumentLimitsRetainCoordinates()
    {
        string arguments = "=MAX(" + string.Concat(Enumerable.Repeat("1,", 255));
        Check(arguments + "|23|)", WorksheetFormulaIssue.TooManyArguments);
        Check("=" + new string('(', 128) + "|2|" + new string(')', 128), WorksheetFormulaIssue.ComplexityLimit);
        var longInput = "=" + string.Concat(Enumerable.Repeat("1+", 512)) + "2";
        Assert.Equal(WorksheetFormulaIssue.ComplexityLimit, ExcelSdk.DiagnoseFormula(longInput)!.Code);
        Assert.Throws<ArgumentOutOfRangeException>(() => ExcelSdk.DiagnoseFormula("=1", (WorksheetFormulaLocale)999));
        Assert.Throws<ArgumentOutOfRangeException>(() => ExcelSdk.DiagnoseFormula("=1", address: new(-1, 0)));
    }

    [Theory]
    [InlineData("=IFNA(NA(),27)", 27)]
    [InlineData("=_xlfn.IFNA(#N/A,34)", 34)]
    [InlineData("=IFNA(12,A1)", 12)]
    [InlineData("=IFNA(VLOOKUP(7,{1,2;3,4},2,FALSE),73)", 73)]
    [InlineData("=IFERROR(IFNA(1/0,27),42)", 42)]
    [InlineData("=LET(IFNA,LAMBDA(x,x+1),IFNA(2))", 3)]
    public void IfNaOnlyEvaluatesTheNeededBranch(string input, double expected) =>
        Assert.Equal(FormulaValue.Numeric(expected), Value(input));

    [Theory]
    [InlineData("=IFNA(#REF!,11)", "#REF!")]
    [InlineData("=IFNA(1/0,11)", "#DIV/0!")]
    [InlineData("=IFNA(NA(),1/0)", "#DIV/0!")]
    [InlineData("=IFNA(UnknownName,7)", "#NAME?")]
    [InlineData("=IFNA(A1,7)", "#CYCLE!")]
    [InlineData("=IFNA(NA())", "#VALUE!")]
    public void IfNaPropagatesOtherErrors(string input, string expected) =>
        Assert.Equal(FormulaValue.Error(expected), Value(input));

    [Fact]
    public void IfNaPreservesTextBlanksAndPerCellErrors()
    {
        Assert.Equal(FormulaValue.String("#N/A"), Value("=IFNA(\"#N/A\",2)"));
        Assert.Equal(FormulaValue.String(""), Value("=IFNA(B1,2)"));
        Assert.Equal(FormulaValue.String(""), Value("=IFNA(NA(),B1)"));
        var book = Book("=NA()", "=1/0", "=42", "=IFNA(A1:A3,{7;8;9})");
        var sheet = book.Sheets[0];
        var changed = sheet with { Cells = sheet.Cells
            .Add(new(0, 2), new("=IFNA({#REF!,1},SEQUENCE(4))"))
            .Add(new(0, 4), new("=IFNA(A1:A3,17)"))
            .Add(new(0, 5), new("=IFERROR(A1:A3,27)")) };
        var engine = new WorkbookCalculation(book with { Sheets = [changed] });
        Assert.Equal(FormulaValue.Numeric(7), engine.Value(sheet.Id, new(3, 0)));
        Assert.Equal(FormulaValue.Error("#DIV/0!"), engine.Value(sheet.Id, new(4, 0)));
        Assert.Equal(FormulaValue.Numeric(42), engine.Value(sheet.Id, new(5, 0)));
        Assert.Equal(FormulaValue.Error("#REF!"), engine.Value(sheet.Id, new(0, 2)));
        Assert.Equal(FormulaValue.Numeric(1), engine.Value(sheet.Id, new(0, 3)));
        Assert.Equal(FormulaValue.Blank, engine.Value(sheet.Id, new(1, 2)));
        Assert.Equal(FormulaValue.Numeric(17), engine.Value(sheet.Id, new(0, 4)));
        Assert.Equal(FormulaValue.Error("#DIV/0!"), engine.Value(sheet.Id, new(1, 4)));
        Assert.Equal(FormulaValue.Numeric(27), engine.Value(sheet.Id, new(1, 5)));
        Assert.Equal(FormulaValue.Numeric(42), engine.Value(sheet.Id, new(2, 5)));
    }

    [Fact]
    public async Task AuditOnlyReportsTokenRangesInTheVisibleTarget()
    {
        var book = Book("=1+*2", "=A1", "=\"隐私");
        var sheet = book.Sheets[0];
        var confidential = new CellAddress(2, 0);
        sheet = sheet with
        {
            Protection = new(),
            Cells = sheet.Cells.SetItem(confidential, sheet.Cells[confidential] with { Style = new() { HiddenFormula = true } })
        };
        await using var session = ExcelSdk.FromDocument(book with { Sheets = [sheet] });
        var invalid = await ExcelSdk.AuditFormulaAsync(session, sheet.Id, default);
        Assert.Equal(new WorksheetFormulaDiagnostic(WorksheetFormulaIssue.ExpectedOperand, 3, 1), invalid.SyntaxDiagnostic);
        var dependent = await ExcelSdk.AuditFormulaAsync(session, sheet.Id, new(1, 0));
        Assert.Equal(FormulaValue.Error("#PARSE!"), dependent.Value);
        Assert.Null(dependent.SyntaxDiagnostic);
        Assert.Equal(invalid.Target, Assert.Single(dependent.ErrorSources).Cell);
        var hidden = await ExcelSdk.AuditFormulaAsync(session, sheet.Id, confidential);
        Assert.True(hidden.FormulaHidden);
        Assert.Null(hidden.Formula);
        Assert.Null(hidden.SyntaxDiagnostic);
        Assert.Null(ExcelSdk.GetCellFormula(session, sheet.Id, confidential));
    }

    [Fact]
    public async Task DiagnosticsDoNotEditAndIfNaIsVersionedLocalizedAndRoundTrips()
    {
        const string valid = "=IFNA(NA(),3.5)";
        const string malformed = "=SUM(1+*2)";
        const string unknown = "=_xlfn.CUSTOM_UNKNOWN(12)";
        const string german = "=WENNNV(NV();3,5)";
        Assert.Equal(german, ExcelSdk.LocalizeFormula(valid, WorksheetFormulaLocale.DeDe));
        Assert.Null(ExcelSdk.DiagnoseFormula(german, WorksheetFormulaLocale.DeDe));
        Assert.True(ExcelSdk.TryCanonicalFormula(german, WorksheetFormulaLocale.DeDe, out var canonical));
        Assert.Equal(valid, canonical);
        var book = Book(valid, malformed, unknown);
        var sheet = book.Sheets[0];
        await using var author = ExcelSdk.FromDocument(book);
        long revision = author.GetSnapshot().Revision;
        var input = ExcelSdk.GetCellFormula(author, sheet.Id, new(1, 0));
        Assert.Equal(malformed, input);
        Assert.Equal(7, ExcelSdk.DiagnoseFormula(input!)!.Start);
        Assert.Equal(revision, author.GetSnapshot().Revision);
        var old = ExcelSdk.InspectFunctionCompatibility(author, ExcelFunctionVersion.Excel2010);
        Assert.True(Assert.Single(old.Functions, item => item.Name == "IFNA").RequiresNewerVersion);
        foreach (var format in new[] { WorksFormat.Works, WorksFormat.Xlsx })
        {
            using var copy = new MemoryStream();
            await author.SaveCopyAsync(copy, format, allowLoss: true);
            if (format == WorksFormat.Xlsx)
            {
                using var zip = new ZipArchive(copy, ZipArchiveMode.Read, true);
                using var stream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
                var formulas = XElement.Load(stream).Descendants().Where(x => x.Name.LocalName == "f").Select(x => x.Value);
                Assert.Contains("_xlfn.IFNA(NA(),3.5)", formulas);
            }
            copy.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(copy, new("明细" + DocumentStore.Extension(format)));
            var document = ExcelSdk.GetDocument(reopened);
            var restored = document.Sheets[0];
            Assert.Equal(malformed, restored.Cells[new(1, 0)].Input);
            Assert.Equal(unknown, restored.Cells[new(2, 0)].Input);
            Assert.Equal(FormulaValue.Numeric(3.5), new WorkbookCalculation(document).Value(restored.Id, default));
        }
    }
}
