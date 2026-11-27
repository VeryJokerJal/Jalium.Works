using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Tests;

public sealed class WorkbookStatisticsTests
{
    [Theory]
    [InlineData("=CORREL({1;2;3;4},{-3;-5;-7;-9})", -1)]
    [InlineData("=PEARSON({1;2;3;4},{3;5;7;9})", 1)]
    [InlineData("=RSQ({1;2;3;4},{-3;-5;-7;-9})", 1)]
    [InlineData("=SLOPE({3;5;7;9},{1;2;3;4})", 2)]
    [InlineData("=INTERCEPT({3;5;7;9},{1;2;3;4})", 1)]
    [InlineData("=FORECAST.LINEAR(5,{3;5;7;9},{1;2;3;4})", 11)]
    [InlineData("=FORECAST(30,{6;7;9;15;21},{20;28;31;38;40})", 10.607253086419753)]
    [InlineData("=COVARIANCE.P({3;5;7;9},{1;2;3;4})", 2.5)]
    [InlineData("=COVAR({3;5;7;9},{1;2;3;4})", 2.5)]
    [InlineData("=COVARIANCE.S({3;5;7;9},{1;2;3;4})", 3.333333333333333)]
    [InlineData("=VAR.S({1;2;3;4})", 1.6666666666666667)]
    [InlineData("=VAR({1;2;3;4})", 1.6666666666666667)]
    [InlineData("=VAR.P({1;2;3;4})", 1.25)]
    [InlineData("=VARP({1;2;3;4})", 1.25)]
    [InlineData("=STDEV.S({1;2;3;4})", 1.2909944487358056)]
    [InlineData("=STDEV({1;2;3;4})", 1.2909944487358056)]
    [InlineData("=STDEV.P({1;2;3;4})", 1.118033988749895)]
    [InlineData("=STDEVP({1;2;3;4})", 1.118033988749895)]
    [InlineData("=VAR.P(1,TRUE,\"3\")", .8888888888888888)]
    [InlineData("=SLOPE(SEQUENCE(4,1,3,2),SEQUENCE(4))", 2)]
    [InlineData("=LAMBDA(inputs,VAR.S(inputs))({1;2;3;4})", 1.6666666666666667)]
    public void ComputesKnownExamplesAcrossAliasesAndCalculatedArrays(string formula, double expected)
    {
        var result = Evaluate(formula);
        Assert.Equal(FormulaValueKind.Number, result.Kind);
        Assert.Equal(expected, result.Number, precision: 12);
    }

    [Fact]
    public void SkipsNonNumericInputByPositionAndUpdatesDependentCells()
    {
        var source = Sheet("Observed", ("A1", "1"), ("B1", "5"), ("B2", "500"), ("A3", "3"), ("A4", "'4"),
            ("B4", "400"), ("A5", "5"), ("B5", "13"), ("A6", "TRUE"), ("B6", "600"), ("A7", "0"), ("B7", "3"));
        var report = Sheet("Report", ("A1", "=SLOPE(Observed!B1:B7,Observed!A1:A7)"),
            ("B1", "=COVARIANCE.P(Observed!B1:B7,Observed!A1:A7)"), ("C1", "=VAR.P(Observed!A1:A7)"));
        var workbook = new WorkbookDocument(Guid.NewGuid(), [source, report]);
        var calculation = new WorkbookCalculation(workbook);
        Assert.Equal(2d, calculation.Value(report.Id, Address("A1")).Number, 12);
        Assert.Equal(28d / 3, calculation.Value(report.Id, Address("B1")).Number, 12);
        Assert.Equal(3.6875, calculation.Value(report.Id, Address("C1")).Number, 12);

        var edited = source with { Cells = source.Cells.SetItem(Address("B5"), new("23")) };
        var updated = calculation.WithDocument(workbook with { Sheets = [edited, report] });
        Assert.Equal(29d / 7, updated.Value(report.Id, Address("A1")).Number, 12);
        Assert.Equal(2d, calculation.Value(report.Id, Address("A1")).Number, 12);
    }

    [Theory]
    [InlineData("=CORREL({1;2},{4;5;6})", "#N/A")]
    [InlineData("=COVARIANCE.P({1;2},{4;5;6})", "#N/A")]
    [InlineData("=FORECAST.LINEAR(1,{1;2},{4;5;6})", "#N/A")]
    [InlineData("=COVARIANCE.S(1,2)", "#DIV/0!")]
    [InlineData("=CORREL({1;1},{4;5})", "#DIV/0!")]
    [InlineData("=SLOPE({4;5},{1;1})", "#DIV/0!")]
    [InlineData("=SLOPE(A1:A3,B1:B3)", "#N/A")]
    [InlineData("=CORREL(A1:A3,B1:B3)", "#DIV/0!")]
    [InlineData("=FORECAST.LINEAR(\"text\",{1;2},{4;5})", "#VALUE!")]
    [InlineData("=VAR.S(2)", "#DIV/0!")]
    [InlineData("=STDEVP(A1:A3)", "#DIV/0!")]
    [InlineData("=VAR.P(1E300,-1E300)", "#NUM!")]
    [InlineData("=PEARSON(A:A,B:B)", "#LIMIT!")]
    [InlineData("=CORREL({1;2},1/0)", "#DIV/0!")]
    [InlineData("=VAR.S(2,1/0)", "#DIV/0!")]
    public void SignalsInvalidShapesAndUnderdeterminedResults(string formula, string error)
    {
        var result = Evaluate(formula);
        Assert.Equal(FormulaValueKind.Error, result.Kind);
        Assert.Equal(error, result.Text);
    }

    [Fact]
    public void CentersLargeOffsetsAndScalesExtremeInputsBeforeTakingProducts()
    {
        Assert.Equal(1d, Evaluate("=VAR.S({1000000000000;1000000000001;1000000000002})").Number, 13);
        Assert.Equal(2d, Evaluate("=SLOPE({2000000000003;2000000000005;2000000000007},{1000000000000;1000000000001;1000000000002})").Number, 13);
        Assert.Equal(3d, Evaluate("=INTERCEPT({2000000000003;2000000000005;2000000000007},{1000000000000;1000000000001;1000000000002})").Number, 10);
        Assert.Equal(2000000000009d, Evaluate("=FORECAST.LINEAR(1000000000003,{2000000000003;2000000000005;2000000000007},{1000000000000;1000000000001;1000000000002})").Number);
        Assert.Equal(-1d, Evaluate("=CORREL({1E-300;2E-300;3E-300},{-1E300;-2E300;-3E300})").Number, 13);
        Assert.Equal(1d, Evaluate("=STDEV.P({1E300;-1E300})").Number / 1E300, 13);
        Assert.Equal(1d, Evaluate("=STDEV.P({1E-300;-1E-300})").Number / 1E-300, 13);
        Assert.Equal(1d, Evaluate("=COVARIANCE.P({1E300;-1E300},{1E-300;-1E-300})").Number, 13);
        Assert.Equal(1d, Evaluate("=FORECAST.LINEAR(1E100,{1E-300;2E-300},{1E-300;2E-300})").Number / 1E100, 13);
    }

    private static FormulaValue Evaluate(string formula)
    {
        var sheet = Sheet("Test", ("Z1", formula));
        return new WorkbookCalculation(new WorkbookDocument(Guid.NewGuid(), [sheet])).Value(sheet.Id, Address("Z1"));
    }

    private static Worksheet Sheet(string name, params (string Address, string Input)[] items) => Worksheet.Create(name) with
    {
        Cells = items.ToImmutableDictionary(item => Address(item.Address), item => new Cell(item.Input))
    };

    private static CellAddress Address(string address) => CellAddress.TryParse(address, out var result) ? result : throw new ArgumentException(address);
}
