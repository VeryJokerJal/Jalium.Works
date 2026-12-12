using System.Collections.Immutable;
using System.IO.Compression;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookInferenceTests
{
    private static FormulaValue Calculate(string formula)
    {
        var sheet = Worksheet.Create("Tests") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new(formula)) };
        return new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet])).Value(sheet.Id, new(0, 0));
    }

    // Published Excel examples, elementary special cases and critical values at the 5% level.
    [Theory]
    [InlineData("=T.DIST(60,1,TRUE)", .99469533, 1e-8)]
    [InlineData("=T.DIST(8,3,FALSE)", .00073691, 1e-8)]
    [InlineData("=T.DIST(0,1,FALSE)", 1 / Math.PI, 1e-13)]
    [InlineData("=T.DIST.RT(-1,1)", .75, 1e-13)]
    [InlineData("=T.DIST(-1,1,TRUE)", .25, 1e-13)]
    [InlineData("=T.DIST.2T(1,1)", .5, 1e-13)]
    [InlineData("=TDIST(1,1,1)", .25, 1e-13)]
    [InlineData("=T.INV.2T(0.05,10)", 2.228138851986275, 1e-11)]
    [InlineData("=TINV(0.05,10.8)", 2.228138851986275, 1e-11)]
    [InlineData("=T.INV(0.025,10)", -2.228138851986275, 1e-11)]
    [InlineData("=T.INV.2T(1,9)", 0, 0)]
    [InlineData("=T.INV(0.5,9)", 0, 0)]
    [InlineData("=F.DIST(15.2069,6,4,FALSE)", .0012238, 1e-7)]
    [InlineData("=F.DIST(1,4,4,TRUE)", .5, 1e-13)]
    [InlineData("=F.DIST(0,2,11,FALSE)", 1, 0)]
    [InlineData("=F.DIST.RT(1,2,2)", .5, 1e-13)]
    [InlineData("=FDIST(3,2,2)", .25, 1e-13)]
    [InlineData("=F.INV(0.01,6,4)", .10930991, 1e-8)]
    [InlineData("=FINV(0.05,2,12)", 3.88529383465239, 1e-11)]
    [InlineData("=F.INV.RT(0.05,2,12)", 3.88529383465239, 1e-11)]
    [InlineData("=T.TEST({3,4,5,8,9,1,2,4,5},{6,19,3,2,14,4,5,17,1},2,1)", .196016, 1e-6)]
    [InlineData("=F.TEST({6,7,9,15,21},{20,28,31,38,40})", .64831785, 1e-8)]
    [InlineData("=FTEST({20,28,31,38,40},{6,7,9,15,21})", .64831785, 1e-8)]
    [InlineData("=TTEST({1,2,3},{1,2,3},1,2)", .5, 1e-14)]
    [InlineData("=T.TEST({1,2,3},{1,2,3},2,3)", 1, 1e-14)]
    public void WorksheetFunctionsEvaluateAgainstKnownValues(string formula, double expected, double tolerance)
    {
        var value = Calculate(formula);
        Assert.Equal(FormulaValueKind.Number, value.Kind);
        Assert.InRange(Math.Abs(value.Number - expected), 0, tolerance);
    }

    [Fact]
    public void TenDegreesCriticalValueIntegratesToNinetyFivePercent()
    {
        // With u = t/sqrt(10+t²), the symmetric central mass integrates (1-u²)^4 exactly.
        double t = Calculate("=T.INV.2T(0.05,10)").Number;
        double u = t / Math.Sqrt(10 + t * t), z = u * u;
        double mass = 315d / 128 * u * (1 + z * (-4d / 3 + z * (6d / 5 + z * (-4d / 7 + z / 9))));
        Assert.Equal(.95, mass, 13);
    }

    [Theory]
    [InlineData("=T.DIST.2T(-1,5)", "#NUM!")]
    [InlineData("=T.DIST.2T(0,0)", "#NUM!")]
    [InlineData("=T.INV.2T(0,8)", "#NUM!")]
    [InlineData("=T.DIST(2,1)", "#VALUE!")]
    [InlineData("=F.DIST.RT(-1,3,3)", "#NUM!")]
    [InlineData("=F.INV(1,3,3)", "#NUM!")]
    [InlineData("=F.INV.RT(0,3,3)", "#NUM!")]
    [InlineData("=F.DIST(1,0,2,TRUE)", "#NUM!")]
    [InlineData("=F.TEST({2,2},{1,3})", "#DIV/0!")]
    [InlineData("=T.TEST({1,2,3},{4,5},2,1)", "#N/A")]
    [InlineData("=T.TEST({1,2},{4,5},2,1)", "#DIV/0!")]
    [InlineData("=TTEST({1,2},{4,6},3,1)", "#NUM!")]
    [InlineData("=T.TEST({1,2},{4,6},2,4)", "#NUM!")]
    [InlineData("=T.TEST({1,2},{4,6},\"x\",1)", "#VALUE!")]
    [InlineData("=F.TEST({1,2},{4,#N/A})", "#N/A")]
    public void DomainAndSampleErrorsAreNotProbabilities(string formula, string error) =>
        Assert.Equal(FormulaValue.Error(error), Calculate(formula));

    [Theory]
    [InlineData("=T.DIST.2T(T.INV.2T(1E-80,6),6)", 1e-80)]
    [InlineData("=F.DIST.RT(F.INV.RT(1E-90,3,10),3,10)", 1e-90)]
    [InlineData("=F.DIST(F.INV(1E-60,3,17),3,17,TRUE)", 1e-60)]
    [InlineData("=T.DIST.RT(1E100,1)", 1e-100 / Math.PI)]
    [InlineData("=T.DIST.2T(T.INV.2T(0.05,100000),100000)", .05)]
    public void SmallProbabilitiesRetainTheirRelativeAccuracy(string formula, double expected)
    {
        var value = Calculate(formula);
        Assert.Equal(FormulaValueKind.Number, value.Kind);
        Assert.InRange(Math.Abs(value.Number / expected - 1), 0, 1e-9);
    }

    [Fact]
    public void PairedWorksheetTestOmitsBothMembersOfIncompletePairs()
    {
        var cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(0, 0), new("1")).Add(new(0, 1), new("2"))
            .Add(new(1, 0), new("42"))
            .Add(new(2, 0), new("NA", CellValueKind.Text)).Add(new(2, 1), new("-100"))
            .Add(new(3, 0), new("4")).Add(new(3, 1), new("3"))
            .Add(new(0, 2), new("=T.TEST(A1:A4,B1:B4,2,1)"));
        var sheet = Worksheet.Create("Tests") with { Cells = cells };
        var calc = new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        Assert.Equal(FormulaValue.Numeric(1), calc.Value(sheet.Id, new(0, 2)));
    }

    [Fact]
    public async Task ModernAndLegacyTestsKeepTheirNativeFormulaNamesThroughXlsx()
    {
        var sheet = Worksheet.Create("Tests") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(0, 0), new("=T.DIST.2T(1,1)")).Add(new(1, 0), new("=TDIST(1,1,2)")) };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, Format.Xlsx);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, true))
        using (var xml = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open()))
        {
            string content = await xml.ReadToEndAsync();
            Assert.Contains("_xlfn.T.DIST.2T(1,1)", content);
            Assert.Contains("TDIST(1,1,2)", content);
            Assert.DoesNotContain("_xlfn.TDIST", content);
        }
        stream.Position = 0;
        await using var copy = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Tests.xlsx"));
        var book = ExcelSdk.GetDocument(copy);
        var calculation = new WorkbookCalculation(book);
        for (int row = 0; row < 2; row++)
            Assert.Equal(.5, calculation.Value(book.Sheets[0].Id, new(row, 0)).Number, 12);
    }
}
