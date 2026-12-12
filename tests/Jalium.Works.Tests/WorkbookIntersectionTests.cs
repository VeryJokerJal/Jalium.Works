using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookIntersectionTests
{
    private static CellAddress A(string address) => CellAddress.TryParse(address, out var cell)
        ? cell : throw new ArgumentException(address);

    private static Worksheet Data(string formula, string name = "Data") => Worksheet.Create(name) with
    {
        Cells = Enumerable.Range(0, 9).ToImmutableDictionary(index => new CellAddress(index / 3, index % 3),
            index => new Cell((index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .Add(A("E5"), new(formula))
    };

    private static FormulaValue Value(Worksheet sheet, params Worksheet[] other) =>
        new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet, .. other])).Value(sheet.Id, A("E5"));

    [Theory]
    [InlineData("=SUM(B:B 2:3)", 13)]
    [InlineData("=SUM( B1 : B3    A2:C3 )", 13)]
    [InlineData("=SUM($C$3:$A$1 B2:C3)", 28)]
    [InlineData("=SUM(B:B A1:C3 2:3)", 13)]
    [InlineData("=SUM(A1:C3 (A1:A3,C1:C3))", 30)]
    [InlineData("=SUM((B1:B3,C1:C3) (A1:C1,A3:C3))", 22)]
    [InlineData("=SUM((B1:B3,B2:B3) 2:3)", 26)]
    [InlineData("=AREAS((A1:A3,C1:C3) A2:C3)", 2)]
    [InlineData("=AREAS((A1:A3,C1:C3) A2:B3)", 1)]
    [InlineData("=INDEX((A1:A3,C1:C3) A2:C3,2,1,2)", 9)]
    [InlineData("=SUBTOTAL(9,B:B 2:3)", 13)]
    [InlineData("=ROW(A1:C3 B2:B3)", 2)]
    [InlineData("=COLUMNS(A1:C3 B2:D3)", 2)]
    [InlineData("=ROWS(A:A 2:1048576)", 1048575)]
    [InlineData("=SUMIF(B:B 2:3,\">5\")", 8)]
    [InlineData("=SUM(B:B OFFSET(A1,1,0,2,3))", 13)]
    [InlineData("=SUM(INDIRECT(\"A2:C2\") B:B)", 5)]
    [InlineData("=SUM(A1:INDEX(A1:C3,3,2) 2:2)", 9)]
    [InlineData("=B:B 2:2+3*2", 11)]
    [InlineData("=-B:B 2:2", -5)]
    [InlineData("=B2 (A1:C3)", 5)]
    [InlineData("=SUM(A:A 2:2, B:B 3:3, 10)", 22)]
    [InlineData("=IFERROR(SUM(A:A C:C),42)", 42)]
    [InlineData("=SUM ( A1 , B2 , C3 )", 15)]
    [InlineData("=SUM(A1 + B1, - C1, 1)", 1)]
    public void RangeOperatorsRetainReferenceSemanticsAndPrecedence(string formula, double expected)
    {
        Assert.Null(ExcelSdk.DiagnoseFormula(formula));
        Assert.Equal(FormulaValue.Numeric(expected), Value(Data(formula)));
    }

    [Theory]
    [InlineData("=A1 B1", "#NULL!")]
    [InlineData("=SUM(A:A B:B)", "#NULL!")]
    [InlineData("=SUM(A1:B2 C1:C3)", "#NULL!")]
    [InlineData("=SUM((A1:A2,B1:B2) C:C)", "#NULL!")]
    [InlineData("=SUM(NoSuchName B:B)", "#NAME?")]
    [InlineData("=SUM(Missing!B:B 1:1)", "#REF!")]
    [InlineData("=SUM(#REF! B:B)", "#REF!")]
    [InlineData("=SUM(Data!B:B Other!2:3)", "#NULL!")]
    [InlineData("=SUM(1 2)", "#PARSE!")]
    [InlineData("=SUM(A1 2)", "#PARSE!")]
    [InlineData("=SUM(A1\tB1)", "#PARSE!")]
    [InlineData("=SUM(A1\nB2)", "#PARSE!")]
    public void EmptyInvalidAndMissingReferencesRemainDistinct(string formula, string expected) =>
        Assert.Equal(FormulaValue.Error(expected), Value(Data(formula), Worksheet.Create("Other")));

    [Fact]
    public void LocalizedFormulasKeepReferencesSpacingAndStringLiterals()
    {
        const string canonical = "=SUM(B:B   OFFSET(A1,1,0,2,3),1.5)";
        const string german = "=SUMME(B:B   BEREICH.VERSCHIEBEN(A1;1;0;2;3);1,5)";
        Assert.Equal(german, ExcelSdk.LocalizeFormula(canonical, WorksheetFormulaLocale.DeDe));
        Assert.True(ExcelSdk.TryCanonicalFormula(german, WorksheetFormulaLocale.DeDe, out string restored));
        Assert.Equal(canonical, restored);
        Assert.Equal(FormulaValue.Numeric(14.5), Value(Data(restored)));
        Assert.Equal(FormulaValue.String("A1 B2"), Value(Data("=\"A1 B2\"")));
        Assert.Equal(FormulaValue.Boolean(true), Value(Data("=ISREF(B:B 2:3)")));
        Assert.Null(ExcelSdk.DiagnoseFormula("=R1C1 RC[-1]", referenceStyle: WorkbookReferenceStyle.R1C1, address: A("E5")));
        const string original = "=SUM(B1:B3 A$2:C$3)";
        var displayed = ExcelSdk.LocalizeFormula(original, WorksheetFormulaLocale.DeDe, WorkbookReferenceStyle.R1C1, A("E5"));
        Assert.True(ExcelSdk.TryCanonicalFormula(displayed, WorksheetFormulaLocale.DeDe, WorkbookReferenceStyle.R1C1, A("E5"), out var roundTrip));
        Assert.Equal(original, roundTrip);
        Assert.Equal("=SUM(C2:C4 B$2:D$3)", WorkbookReferences.Relocate(original, 1, 1));
    }

    [Fact]
    public void AddressRewritesRespectParenthesizedAndStructuredIntersectionOperands()
    {
        const string grouped = "=SUM(B2 (A1:C3))";
        Assert.Equal("=SUM(C3 (B2:D4))", WorkbookReferences.Relocate(grouped, 1, 1));
        Assert.Equal("=SUM(Orders[Amount] C3:D4)", WorkbookReferences.Relocate("=SUM(Orders[Amount] B2:C3)", 1, 1));
        Assert.Equal("=LOG10 (B2)", WorkbookReferences.Relocate("=LOG10 (A1)", 1, 1));
        Assert.Equal(new[] { "SUM" }, WorkbookReferences.FunctionNames(grouped));
        var display = WorkbookReferences.ToR1C1(grouped, A("B2"));
        Assert.Equal("=SUM(RC (R[-1]C[-1]:R[1]C[1]))", display);
        Assert.True(WorkbookReferences.TryFromR1C1(display, A("B2"), out var restored));
        Assert.Equal(grouped, restored);
        Assert.Equal("=SUM(B3 (A2:C4))", WorkbookReferences.RewriteStructure(grouped, "Data", "Data",
            new WorksheetStructureChange(WorksheetAxis.Row, 0, 1, Insert: true)));
        var id = Guid.NewGuid();
        var move = new WorksheetRangeTranslation(id, "Data", new(A("A1"), A("C3")), id, "Data", new(A("D2"), A("F4")));
        Assert.Equal("=SUM(E3 (D2:F4))", WorkbookReferences.RewriteMove(grouped, move, "Data", "Data"));
        Assert.Equal("=SUM(#REF! (A1:C3))", WorkbookReferences.Rename("=SUM(Source!B2 (A1:C3))", "Source", null));
        Assert.Equal("=SUM(Orders[Amount] 'New Data'!B2:B4)",
            WorkbookReferences.Rename("=SUM(Orders[Amount] Data!B2:B4)", "Data", "New Data"));
    }

    [Fact]
    public void TableColumnsSheetScopesAndDisjointNamesSupportIntersections()
    {
        var table = new WorkbookTable(Guid.NewGuid(), "Orders", new(A("A1"), A("C3")), [new("Id"), new("Amount"), new("Qty")]);
        var data = Data("=SUM(Orders[Amount] 2:3)", "My Data") with { Tables = [table] };
        Assert.Equal(FormulaValue.Numeric(13), Value(data));
        var report = Worksheet.Create("Report") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(A("A1"), new("=SUM(Band 'My Data'!2:3)"))
                .Add(A("A2"), new("=SUM('My Data'!B:B 'My Data'!2:3)"))
                .Add(A("A3"), new("=SUM(Common)"))
        };
        var common = new WorkbookDefinedName(Guid.NewGuid(), "Common", null, "=Band 'My Data'!$2:$3");
        var book = new WorkbookDocument(Guid.NewGuid(), [data, report])
        {
            DefinedNames = [new(Guid.NewGuid(), "Band", null, "='My Data'!$A$1:$A$3,'My Data'!$C$1:$C$3"), common]
        };
        var calculation = new WorkbookCalculation(book);
        Assert.Equal(FormulaValue.Numeric(26), calculation.Value(report.Id, A("A1")));
        Assert.Equal(FormulaValue.Numeric(13), calculation.Value(report.Id, A("A2")));
        Assert.Equal(FormulaValue.Numeric(26), calculation.Value(report.Id, A("A3")));
        var inspection = calculation.InspectDefinedName(common.Id, report.Id, A("B4"));
        Assert.Equal(2, inspection.Areas.Length);
        var selection = calculation.LocateWorksheetSelection(report.Id, "Common");
        Assert.Equal(data.Id, selection.SheetId);
        Assert.Equal(new[] { "A2:A3", "C2:C3" }, selection.Selection.Areas.Select(range => range.ToString()));
    }

    [Fact]
    public void AddressBoxResolvesTheWholeReferenceExpressionBeforeSplittingEntries()
    {
        var sheet = Data("=SUM(B:B 2:3)", "My Data");
        var report = Worksheet.Create("Report");
        var calc = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet, report]));
        var match = calc.LocateWorksheetSelection(report.Id, "'My Data'!B:B 'My Data'!2:3");
        Assert.Equal(sheet.Id, match.SheetId);
        Assert.Equal("B2:B3", Assert.Single(match.Selection.Areas).ToString());
        Assert.Equal("B2:B3", Assert.Single(calc.LocateWorksheetSelection(sheet.Id, "OFFSET(A1,1,0,2,3) B:B").Selection.Areas).ToString());
        Assert.Equal(2, calc.LocateWorksheetSelection(sheet.Id, "(A1:A3,C1:C3) 2:3").Selection.Areas.Length);
        var empty = Assert.Throws<ArgumentException>(() => calc.LocateWorksheetSelection(sheet.Id, "A:A C:C"));
        Assert.Contains("没有交集", empty.Message);
    }

    [Fact]
    public void OverlapOnlyInvalidatesCellsActuallyReadAndAuditsOneCompactRange()
    {
        var sheet = Data("=SUM(B:B 2:3)");
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var calc = new WorkbookCalculation(book);
        Assert.Equal(FormulaValue.Numeric(13), calc.Value(sheet.Id, A("E5")));
        Assert.Equal(1, calc.DependencyStatistics.RangeDependencies);
        var target = new WorksheetFormulaCell(sheet.Id, A("E5"));
        var audit = calc.Audit(target);
        Assert.Equal(new WorksheetRangeAddress(sheet.Id, new(A("B2"), A("B3"))), Assert.Single(audit.Intersections));
        Assert.Equal("B2:B3", Assert.Single(audit.Precedents).Range.ToString());
        Assert.Contains(audit.Steps, step => step.Expression == "B:B 2:3" && step.Value.Text?.EndsWith("B2:B3", StringComparison.Ordinal) == true);
        Assert.Empty(calc.Audit(new(sheet.Id, A("B1"))).Dependents);
        Assert.Equal("E5", Assert.Single(calc.Audit(new(sheet.Id, A("B3"))).Dependents).Range.ToString());
        sheet = sheet with { Cells = sheet.Cells.SetItem(A("B1"), new("100")) };
        calc = calc.WithDocument(book with { Sheets = [sheet] });
        Assert.Equal(FormulaValue.Numeric(13), calc.Value(sheet.Id, A("E5")));
        Assert.Equal(1, calc.DependencyStatistics.ReusedFormulas);
        sheet = sheet with { Cells = sheet.Cells.SetItem(A("B3"), new("100")) };
        book = book with { Sheets = [sheet] };
        calc = calc.WithDocument(book);
        Assert.Equal(FormulaValue.Numeric(105), calc.Value(sheet.Id, A("E5")));
        Assert.Equal(new WorkbookCalculation(book).Value(sheet.Id, A("E5")), calc.Value(sheet.Id, A("E5")));
        Assert.Equal(1, calc.DependencyStatistics.EvaluatedFormulas);
    }

    [Fact]
    public async Task AuditReportsOnlyExecutedVisibleOverlapsAndKeepsProtectedInputsPrivate()
    {
        const string formula = "=SUM((A1:A3,C1:C3) 2:3)";
        var data = Data(formula);
        var sheet = data with
        {
            Protection = new(),
            Cells = data.Cells.Add(A("F5"), new(formula, Style: new() { HiddenFormula = true }))
                .Add(A("G5"), new("=IF(TRUE,1,SUM(A:A 2:3))"))
                .Add(A("H5"), new("=SUM(A:A B:B)"))
                .Add(A("I5"), new("=E5"))
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var audit = await ExcelSdk.AuditFormulaAsync(session, sheet.Id, A("E5"));
        Assert.Equal(new[] { "A2:A3", "C2:C3" }, audit.Intersections.Select(item => item.Range.ToString()));
        foreach (string address in new[] { "F5", "G5", "I5" })
            Assert.Empty((await ExcelSdk.AuditFormulaAsync(session, sheet.Id, A(address))).Intersections);
        var empty = await ExcelSdk.AuditFormulaAsync(session, sheet.Id, A("H5"));
        Assert.True(empty.HasEmptyIntersection);
        Assert.Empty(empty.Intersections);
    }

    [Fact]
    public void SingleCellsAndLegacyImplicitIntersectionsDoNotCreateSpillDestinations()
    {
        var data = Data("=B:B 2:2");
        var sheet = data with { Cells = data.Cells.Add(A("E2"), new("=B:B 2:3"))
            .Add(A("F3"), new("=B:B 2:3+1")).Add(A("G3"), new("=@(B:B 2:3)")) };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var modern = new WorkbookCalculation(book);
        Assert.Equal(FormulaValue.Numeric(5), modern.Value(sheet.Id, A("E5")));
        Assert.Null(modern.SpillAt(sheet.Id, A("E5")));
        Assert.Equal(FormulaValue.Numeric(8), modern.Value(sheet.Id, A("E3")));
        Assert.Equal(FormulaValue.Numeric(8), modern.Value(sheet.Id, A("G3")));
        var legacy = new WorkbookCalculation(book with { LegacyImplicitIntersection = true });
        Assert.Equal(FormulaValue.Numeric(5), legacy.Value(sheet.Id, A("E2")));
        Assert.Equal(FormulaValue.Numeric(9), legacy.Value(sheet.Id, A("F3")));
        Assert.Equal(FormulaValue.Blank, legacy.Value(sheet.Id, A("E3")));
        Assert.Empty(legacy.Spills(sheet.Id));
    }

    [Fact]
    public void IntersectionSpillsAndReactsToObstructionsWithoutTouchingTheSource()
    {
        var sheet = Data("=A1:C3 B2:B3");
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var calc = new WorkbookCalculation(book);
        Assert.Equal(FormulaValue.Numeric(5), calc.Value(sheet.Id, A("E5")));
        Assert.Equal(FormulaValue.Numeric(8), calc.Value(sheet.Id, A("E6")));
        Assert.Equal("E5:E6", calc.SpillAt(sheet.Id, A("E5"))?.Range?.ToString());
        var blocked = sheet with { Cells = sheet.Cells.Add(A("E6"), new("手动填写")) };
        Assert.Equal(FormulaValue.Error("#SPILL!"), calc.WithDocument(book with { Sheets = [blocked] }).Value(sheet.Id, A("E5")));
        var spill = sheet with { Cells = sheet.Cells.Add(A("G1"), new("=SUM(E5# 6:6)")) };
        Assert.Equal(FormulaValue.Numeric(8), new WorkbookCalculation(book with { Sheets = [spill] }).Value(sheet.Id, A("G1")));
    }

    [Theory]
    [InlineData("=SUM([.A1:.B3]![.B2:.C3])", "=SUM(A1:B3 B2:C3)")]
    [InlineData("=SUM([.A1]~[.B1];[.C1])", "=SUM((A1,B1),C1)")]
    [InlineData("=SUM(([.A1]~[.B1])![.A1:.C1])", "=SUM((A1,B1) A1:C1)")]
    [InlineData("=SUM([.A1]~[.B1]![.A1:.C1])", "=SUM((A1,B1 A1:C1))")]
    [InlineData("=IF(TRUE();\"~!\";SUM([.A1]~[.B1]))", "=IF(TRUE(),\"~!\",SUM((A1,B1)))")]
    public void OpenFormulaKeepsReferenceOperatorsSeparateFromArguments(string input, string expected)
    {
        string? converted = WorkbookReferences.FromOpenFormula(input, value => value);
        Assert.Equal(expected, converted);
        string? saved = WorkbookReferences.ToOpenFormula(expected);
        Assert.NotNull(saved);
        Assert.Equal(expected, WorkbookReferences.FromOpenFormula(saved, value => value));
    }

    [Theory]
    [InlineData(Format.Works)]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Ods)]
    [InlineData(Format.Xls)]
    [InlineData(Format.Xlt)]
    public async Task NativeAndSpreadsheetFormatsKeepTheEditableExpression(Format format)
    {
        var data = Data("=SUM(B1:B3 A2:C3)");
        var sheet = data with { Cells = data.Cells
            .Add(A("F5"), new("=SUM((A1:A3,C1:C3) A2:C3)"))
            .Add(A("G5"), new("=SUM(B:B 2:3)")) };
        await using var source = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        using var stream = new MemoryStream();
        await source.SaveCopyAsync(stream, format, allowLoss: true);
        if (format == Format.Ods)
        {
            using var package = new ZipArchive(stream, ZipArchiveMode.Read, true);
            using var content = package.GetEntry("content.xml")!.Open();
            var formulas = XElement.Load(content).Descendants().Attributes().Where(x => x.Name.LocalName == "formula").Select(x => x.Value).ToArray();
            Assert.Contains("of:=SUM([.B1:.B3]![.A2:.C3])", formulas);
            Assert.Contains("of:=SUM(([.A1:.A3]~[.C1:.C3])![.A2:.C3])", formulas);
        }
        stream.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Common" + DocumentStore.Extension(format)));
        var document = ExcelSdk.GetDocument(reopened);
        var restored = document.Sheets.Single();
        var engine = new WorkbookCalculation(document);
        foreach (var (address, expected) in new[] { ("E5", 13), ("F5", 26), ("G5", 13) })
        {
            Assert.True(restored.Cells[A(address)].IsFormula, restored.Cells[A(address)].Input);
            Assert.Equal(FormulaValue.Numeric(expected), engine.Value(restored.Id, A(address)));
        }
    }
}
