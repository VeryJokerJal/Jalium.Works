using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Tests;

public sealed class WorkbookFinancialFunctionTests
{
    // Excel 16.0 build 20625 uses the same scenarios, including a cash flow with two possible rates.
    [Theory]
    [InlineData("=IRR(A1:A3,0.08)", .1)]
    [InlineData("=IRR(A1:A3,0.3)", .2)]
    [InlineData("=IRR(B1:B3)", .21)]
    [InlineData("=MIRR(A1:A3,0.06,0.08)", .06872656042564995)]
    [InlineData("=NPV(0.15,100,TRUE,\"10\")", 94.28782773074711)]
    [InlineData("=NPV(0.1,B1:B3)", 9.090909090909078)]
    [InlineData("=NPV(-2,20,30)", 10)]
    [InlineData("=XNPV(0.05,D1:D3,C1:C3)", 165.75084757432916)]
    [InlineData("=PV(0.05,8,-100,0,2)", 678.637339739757)]
    [InlineData("=FV(-1,4,-100,300)", 100)]
    [InlineData("=PMT(0,10,1000)", -100)]
    [InlineData("=NPER(0,-100,1000)", 10)]
    [InlineData("=NPER(0.07,-100,1000,500)", 22.230378978947233)]
    [InlineData("=IPMT(0.06/12,1,24,3000,,1)", 0)]
    [InlineData("=IPMT(0.06/12,1.5,24,3000,,1)", -14.632301626983605)]
    [InlineData("=PPMT(0.06/12,1,24,3000,,1)", -132.30032911270715)]
    [InlineData("=RATE(24,PMT(0.05/12,24,5000),5000)", 0.0041666666666657125)]
    [InlineData("=RATE(24,0,100,-200)", 0.029302236643495627)]
    [InlineData("=XIRR(F1:F5,G1:G5,0.1)", .373362535)]
    [InlineData("=XNPV(XIRR(F1:F5,G1:G5),F1:F5,G1:G5)", 0)]
    [InlineData("=SUM(NPV(0.1,B1:B3),7)", 16.09090909090908)]
    [InlineData("=RATE(12,-100,1200)", 0)]
    public void FinanceFormulasReturnStableValues(string formula, double expected)
    {
        var value = Evaluate(formula);
        Assert.Equal(FormulaValueKind.Number, value.Kind);
        Assert.InRange(Math.Abs(expected - value.Number), 0, Math.Max(2e-9, Math.Abs(expected) * 1e-10));
    }

    [Theory]
    [InlineData("=IRR(D1:D3)", "#NUM!")]
    [InlineData("=IRR(A1:A3,-1)", "#VALUE!")]
    [InlineData("=IRR(H1:H2)", "#DIV/0!")]
    [InlineData("=MIRR(D1:D3,0.06,0.08)", "#DIV/0!")]
    [InlineData("=NPV(-1,2)", "#DIV/0!")]
    [InlineData("=XNPV(0.05,B1:B3,C1:C3)", "#NUM!")]
    [InlineData("=XNPV(0.05,D1:D3,C1:C2)", "#NUM!")]
    [InlineData("=XIRR(D1:D3,C1:C3)", "#NUM!")]
    [InlineData("=XIRR(A1:A3,C2:C4)", "#NUM!")]
    [InlineData("=PV(-1,4,-100,300)", "#DIV/0!")]
    [InlineData("=PMT(0,0,1000)", "#NUM!")]
    [InlineData("=RATE(-1,-100,5000)", "#NUM!")]
    [InlineData("=PPMT(0.05,0,12,1500)", "#NUM!")]
    [InlineData("=RATE(24,0,100,200)", "#NUM!")]
    [InlineData("=FV(0.01,12)", "#VALUE!")]
    public void InvalidSchedulesAndIterationFailuresHaveSpreadsheetErrors(string formula, string error) =>
        Assert.Equal(FormulaValue.Error(error), Evaluate(formula));

    [Fact]
    public void SmallRatesDoNotLoseThePaymentTermsAndCalendarUsesSerialDays()
    {
        var value = Evaluate("=PMT(0.000000000000001,1200,120000)");
        Assert.Equal(FormulaValueKind.Number, value.Kind);
        Assert.InRange(value.Number, -100.000000001, -100);
        Assert.InRange(Evaluate("=XIRR(F1:F5,G1:G5,0.1)", WorkbookDateSystem.Excel1904).Number, .37336253, .37336254);
    }

    [Theory]
    [InlineData("=NORM.DIST(42,40,1.5,TRUE)", .9087887802741321)]
    [InlineData("=NORM.DIST(42,40,1.5,FALSE)", .10934004978399577)]
    [InlineData("=NORM.INV(0.9087887802741321,40,1.5)", 42)]
    [InlineData("=NORMSDIST(-8)", 6.22096057427178e-16)]
    [InlineData("=NORM.S.DIST(-20,TRUE)", 2.75362411860623e-89)]
    [InlineData("=NORM.S.INV(1e-250)", -33.79958617269484)]
    [InlineData("=NORMSINV(0.5)", 0)]
    [InlineData("=NORMINV(0.025,4,2)", .080072030919892)]
    public void NormalDistributionRetainsSmallTailsAndLegacyAliases(string formula, double expected)
    {
        var value = Evaluate(formula);
        Assert.Equal(FormulaValueKind.Number, value.Kind);
        Assert.InRange(Math.Abs(value.Number - expected), 0, expected == 0 ? 1e-14 : Math.Abs(expected) * 3e-12);
    }

    [Theory]
    [InlineData("=NORM.DIST(42,40,0,TRUE)", "#NUM!")]
    [InlineData("=NORM.S.INV(1)", "#NUM!")]
    [InlineData("=NORM.S.INV(0)", "#NUM!")]
    [InlineData("=NORM.S.DIST(1)", "#VALUE!")]
    public void NormalDistributionRejectsInvalidArguments(string formula, string error) =>
        Assert.Equal(FormulaValue.Error(error), Evaluate(formula));

    private static FormulaValue Evaluate(string formula, WorkbookDateSystem epoch = WorkbookDateSystem.Excel1900)
    {
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        AddColumn(0, "-100", "230", "-132");
        AddColumn(1, "-100", null, "121");
        AddColumn(2, "45292.9", "45658.3", "46023.4", "45000");
        AddColumn(3, "100", "50", "20");
        AddColumn(5, "-10000", "2750", "4250", "3250", "2750");
        AddColumn(6, "=DATE(2008,1,1)", "=DATE(2008,3,1)", "=DATE(2008,10,30)", "=DATE(2009,2,15)", "=DATE(2009,4,1)");
        AddColumn(7, "-10", "=1/0");
        var target = new CellAddress(0, 8);
        cells.Add(target, new Cell(formula));
        var sheet = Worksheet.Create("Cash flows") with { Cells = cells.ToImmutable() };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]) { DateSystem = epoch };
        return new WorkbookCalculation(workbook).Value(sheet.Id, target);

        void AddColumn(int column, params string?[] values)
        {
            for (int index = 0; index < values.Length; index++)
                if (values[index] is { } value) cells.Add(new(index, column), new Cell(value));
        }
    }
}
