using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using static Jalium.Works.Excel.ExcelAnalysisTools;

namespace Jalium.Works.Tests;

public sealed class ExcelAnalysisTests
{
    private static Worksheet Sheet(double?[,] input)
    {
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int j = 0; j < input.GetLength(1); j++)
            for (int i = 0; i < input.GetLength(0); i++)
                if (input[i, j] is { } x) cells[new(i, j)] = WorkbookGoalSeek.CreateInput(x, null);
        return Worksheet.Create("O'Brien") with { Cells = cells.ToImmutable() };
    }

    private static async Task<ExcelAnalysisOutput> Run(ExcelAnalysisTool tool, double?[,] values, ExcelAnalysisOptions? options = null)
    {
        var sheet = Sheet(values);
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var preview = await ExcelSdk.PreviewAnalysisAsync(session,
            new(sheet.Id, new(new(0, 0), new(values.GetLength(0) - 1, values.GetLength(1) - 1)), tool, options));
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.True(preview.CanApply);
        return preview.Report.Output;
    }

    private static double At(ExcelAnalysisOutput output, string section, int row, int column) =>
        Assert.IsType<double>(output.Sections.Single(s => s.Key == section).Rows[row].Values[column]);

    [Fact]
    public async Task LongleyMatchesCertifiedEstimatesIncludingIllConditionedInterceptAndStandardErrors()
    {
        // NIST StRD Longley, https://www.itl.nist.gov/div898/strd/lls/data/LINKS/v-Longley.shtml
        var output = await Run(Regression, new double?[,]
        {
            { 60323, 83.0, 234289, 2356, 1590, 107608, 1947 },
            { 61122, 88.5, 259426, 2325, 1456, 108632, 1948 },
            { 60171, 88.2, 258054, 3682, 1616, 109773, 1949 },
            { 61187, 89.5, 284599, 3351, 1650, 110929, 1950 },
            { 63221, 96.2, 328975, 2099, 3099, 112075, 1951 },
            { 63639, 98.1, 346999, 1932, 3594, 113270, 1952 },
            { 64989, 99.0, 365385, 1870, 3547, 115094, 1953 },
            { 63761, 100.0, 363112, 3578, 3350, 116219, 1954 },
            { 66019, 101.2, 397469, 2904, 3048, 117388, 1955 },
            { 67857, 104.6, 419180, 2822, 2857, 118734, 1956 },
            { 68169, 108.4, 442769, 2936, 2798, 120445, 1957 },
            { 66513, 110.8, 444546, 4681, 2637, 121950, 1958 },
            { 68655, 112.6, 482704, 3813, 2552, 123366, 1959 },
            { 69564, 114.2, 502601, 3931, 2514, 125368, 1960 },
            { 69331, 115.7, 518173, 4806, 2572, 127852, 1961 },
            { 70551, 116.9, 554894, 4007, 2827, 130081, 1962 },
        });
        double[] coefficients = [-3482258.63459582, 15.0618722713733, -.035819179292591, -2.02022980381683,
            -1.03322686717359, -.0511041056535807, 1829.15146461355];
        double[] errors = [890420.383607373, 84.9149257747669, .0334910077722432, .488399681651699,
            .214274163161675, .22607320006937, 455.478499142212];
        for (int j = 0; j < coefficients.Length; j++)
        {
            Assert.InRange(Math.Abs(At(output, "coefficients", j, 0) / coefficients[j] - 1), 0, 1e-9);
            Assert.InRange(Math.Abs(At(output, "coefficients", j, 1) / errors[j] - 1), 0, 1e-9);
        }
        Assert.Equal(.995479004577296, At(output, "fit", 0, 2), 12);
        Assert.Equal(304.854073561965, At(output, "fit", 0, 4), 8);
        Assert.Equal(330.285339234588, At(output, "anova", 0, 3), 8);
        Assert.Equal(836424.055505915, At(output, "anova", 1, 0), 5);
        Assert.Equal(16, output.Sections.Single(s => s.Key == "residuals").Rows.Length);
    }

    [Fact]
    public async Task RegressionFiltersWholeObservationsAndHandlesPerfectAndSingularModels()
    {
        double?[,] points = { { 3, 1 }, { 5, 2 }, { null, 10 }, { 7, 3 }, { 9, 4 } };
        var result = await Run(Regression, points);
        Assert.Equal(1, At(result, "coefficients", 0, 0), 12);
        Assert.Equal(2, At(result, "coefficients", 1, 0), 12);
        Assert.Equal("行 4", result.Sections[3].Rows[2].Label);
        Assert.Null(result.Sections[1].Rows[0].Values[3]);
        Assert.Null(result.Sections[2].Rows[0].Values[4]);
        Assert.Equal(3, (await Run(Regression, points, new(IncludeResiduals: false))).Sections.Length);
        await Assert.ThrowsAsync<ArgumentException>(() => Run(Regression, new double?[,] { { 2, 1, 2 }, { 3, 2, 4 }, { 5, 3, 6 }, { 6, 4, 8 } }));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(Regression, new double?[,] { { 1, 1 }, { 2, 2 } }));
    }

    [Fact]
    public async Task OneWayMatchesNistAndHandlesDifferentGroupSizes()
    {
        // https://www.itl.nist.gov/div898/handbook/prc/section4/prc433.htm
        var output = await Run(OneWayAnova, new double?[,]
            { { 6.9, 8.3, 8 }, { 5.4, 6.8, 10.5 }, { 5.8, 7.8, 8.1 }, { 4.6, 9.2, 6.9 }, { 4, 6.5, 9.3 } });
        Assert.Equal(27.8973333333333, At(output, "anova", 0, 0), 11);
        Assert.Equal(17.452, At(output, "anova", 1, 0), 11);
        Assert.Equal(9.59110703644281, At(output, "anova", 0, 3), 11);
        Assert.Equal(.00324822260085931, At(output, "anova", 0, 4), 13);
        Assert.Equal(3.88529383465239, At(output, "anova", 0, 5), 11);
        var unequal = await Run(OneWayAnova, new double?[,] { { 1, 4 }, { 3, 5 }, { null, 6 } });
        Assert.Equal(3, At(unequal, "anova", 1, 1));
        Assert.Equal(10.8, At(unequal, "anova", 0, 0), 12);
        await Assert.ThrowsAsync<ArgumentException>(() => Run(OneWayAnova, new double?[,] { { 1, 2 }, { 1, 2 } }));
    }

    [Fact]
    public async Task TwoWaySeparatesInteractionOnlyForReplicatedBalancedBlocks()
    {
        double?[,] points = { { 1, 3 }, { 3, 5 }, { 5, 11 }, { 7, 13 } };
        var result = await Run(TwoWayAnova, points, new(RowsPerSample: 2));
        Assert.Equal(new double?[] { 32, 72, 8, 8, 120 }, result.Sections[0].Rows.Select(r => r.Values[0]));
        Assert.Equal(4, At(result, "anova", 2, 3));
        var single = await Run(TwoWayAnova, points);
        Assert.Equal(4, single.Sections[0].Rows.Length);
        Assert.Equal(3, At(single, "anova", 2, 1));
        Assert.Equal(120, single.Sections[0].Rows.Take(3).Sum(r => r.Values[0]!.Value), 12);
        await Assert.ThrowsAsync<ArgumentException>(() => Run(TwoWayAnova, points, new(RowsPerSample: 3)));
        points[0, 1] = null;
        await Assert.ThrowsAsync<ArgumentException>(() => Run(TwoWayAnova, points));
    }

    [Fact]
    public async Task SampleTestsRespectPairingAndFractionalDegreesOfFreedom()
    {
        double?[,] pairs = { { 3, 6 }, { 4, 19 }, { 5, 3 }, { null, 101 }, { 8, 2 }, { 9, 14 }, { 1, 4 }, { 2, 5 }, { 4, 17 }, { 5, 1 } };
        var result = await Run(PairedTTest, pairs);
        Assert.Equal(.196016, At(result, "test", 0, 2), 6);
        Assert.Equal(8, At(result, "test", 0, 1));
        double?[,] two = { { 1, 5 }, { 2, 7 }, { 3, 9 } };
        var welch = await Run(WelchTTest, two, new(Difference: -5));
        Assert.Equal(50d / 17, At(welch, "test", 0, 1), 12);
        Assert.Equal(1, At(welch, "test", 0, 2));
        Assert.Equal(4, At(await Run(PooledTTest, two), "test", 0, 1));
        Assert.Equal(.4, At(await Run(VarianceFTest, two), "test", 0, 3), 12);
        await Assert.ThrowsAsync<DivideByZeroException>(() => Run(PairedTTest, new double?[,] { { 1, 2 }, { 3, 4 } }));
        await Assert.ThrowsAsync<DivideByZeroException>(() => Run(VarianceFTest, new double?[,] { { 1, 2 }, { 1, 4 } }));
    }

    [Fact]
    public async Task SummaryPreservesSmallDifferencesAndMatricesUseCompleteCases()
    {
        double?[,] points = { { 1e13 + 1, 8 }, { 1e13 + 2, 6 }, { 1e13 + 3, 4 }, { 1e13 + 4, null } };
        var output = await Run(DescriptiveStatistics, points);
        Assert.Equal(5d / 3, At(output, "shape", 0, 0), 13);
        Assert.Equal(-1.2, At(output, "shape", 0, 4), 12);
        Assert.Equal(1, At(output, "shape", 1, 5));
        Assert.Equal(-1, At(await Run(Correlation, points), "matrix", 1, 0), 12);
        Assert.Equal(-4d / 3, At(await Run(Covariance, points), "matrix", 0, 1), 12);
        var one = await Run(DescriptiveStatistics, new double?[,] { { 5 } });
        Assert.Null(one.Sections[0].Rows[0].Values[3]);
        await Assert.ThrowsAsync<ArgumentException>(() => Run(DescriptiveStatistics, points, new(Alpha: 1)));
    }

    [Fact]
    public async Task MovingAverageSmoothingAndHistogramKeepBoundaryConventions()
    {
        double?[,] points = { { 1 }, { 2 }, { 3 }, { 4 }, { 5 } };
        var result = await Run(MovingAverage, points);
        Assert.Null(result.Sections[0].Rows[1].Values[0]);
        Assert.Equal(2, At(result, "series", 2, 0));
        Assert.Equal(4, At(result, "series", 4, 0));
        Assert.Equal(4.0625, At(await Run(ExponentialSmoothing, points, new(SmoothingFactor: .5)), "series", 4, 0));
        var histogram = await Run(Histogram, points, new(Bins: 2));
        Assert.Equal(3, At(histogram, "bins-1", 0, 2));
        Assert.Equal(2, At(histogram, "bins-1", 1, 2));
        Assert.Equal(1, At(histogram, "bins-1", 1, 4));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(ExponentialSmoothing, points, new(SmoothingFactor: double.NaN)));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(MovingAverage, points, new(Interval: 6)));
        points[2, 0] = null;
        await Assert.ThrowsAsync<ArgumentException>(() => Run(MovingAverage, points));
    }

    [Fact]
    public async Task SpectrumUsesNegativeSignAndRoundTripsBothComponents()
    {
        var wave = await Run(Fourier, new double?[,] { { 0 }, { 1 }, { 0 }, { -1 } });
        Assert.Equal(-2, At(wave, "transform", 1, 1), 13);
        Assert.Equal(2, At(wave, "transform", 3, 1), 13);
        double?[,] values = { { 2, 3 }, { 0, -4 }, { 2, 1 }, { -5, -6 }, { 3, 1 }, { 4, 6 }, { 0, 9 }, { -2, 2 } };
        var forward = await Run(Fourier, values);
        var spectrum = new double?[8, 2];
        for (int i = 0; i < 8; i++)
            for (int j = 0; j < 2; j++) spectrum[i, j] = At(forward, "transform", i, j);
        var inverse = await Run(InverseFourier, spectrum);
        for (int i = 0; i < 8; i++)
            for (int j = 0; j < 2; j++) Assert.Equal(values[i, j]!.Value, At(inverse, "transform", i, j), 12);
        await Assert.ThrowsAsync<ArgumentException>(() => Run(Fourier, new double?[,] { { 1 }, { 2 }, { 3 } }));
    }

    [Fact]
    public async Task VisibleHeadersRecalculationAndLiteralLabelsArePreservedInAnUndoableReport()
    {
        var sheet = Sheet(new double?[,] { { null, 1, 2, 999, 3 }, { null, 3, 5, 999, 7 } });
        sheet = sheet with
        {
            ManuallyHiddenColumns = [3], ManuallyHiddenRows = [1],
            Cells = sheet.Cells.SetItem(new(0, 0), new("=1+1", CellValueKind.Text))
                .SetItem(new(0, 4), new("=B1+C1")).SetItem(new(1, 0), new("Unused"))
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var request = new ExcelAnalysisRequest(sheet.Id, new(new(0, 0), new(1, 4)), DescriptiveStatistics,
            new(Labels: true, GroupByRows: true, VisibleOnly: true));
        var preview = await ExcelSdk.PreviewAnalysisAsync(session, request);
        var report = preview.Report;
        Assert.Equal("'O''Brien'!A1:E2", report.Source);
        Assert.Single(report.Output.Sections[0].Rows);
        Assert.Equal(2, At(report.Output, "summary", 0, 1));
        Assert.Equal(CellValueKind.Text, report.Worksheet.Cells[new(8, 0)].ValueKind);
        Assert.Equal("=1+1", report.Worksheet.Cells[new(8, 0)].Input);
        Assert.Contains(DescriptiveStatistics.Title, report.Worksheet.Cells[new(0, 0)].Input);
        Assert.Contains(report.Source, report.Worksheet.Cells[new(1, 0)].Input);
        Assert.Contains("α", report.Worksheet.Cells[new(3, 0)].Input);
        Assert.True(ExcelSdk.ApplyAnalysis(session, preview).Changed);
        Assert.False(preview.CanApply);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyAnalysis(session, preview));
        Assert.True(session.Undo());
        Assert.Single(ExcelSdk.GetDocument(session).Sheets);
        Assert.False(session.Undo());
    }

    [Fact]
    public async Task ReportFormatsLongDecimalsAndExtremeTailsWithoutRoundingTheStoredValue()
    {
        var sheet = Sheet(new double?[,] { { 1 } });
        var tool = new ExcelAnalysisTool("test.precision", "Precision", "Display",
            static (_, _) => new("Test", "Display", [new("result", "Values", ["Mean", "Tail", "Count"],
                [new("Row", [27.897333333333325, 1.23456789e-85, 5])])]));
        foreach (bool asDisplayed in new[] { false, true })
        {
            await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]) { PrecisionAsDisplayed = asDisplayed });
            var preview = await ExcelSdk.PreviewAnalysisAsync(session, new(sheet.Id, new(new(0, 0), new(0, 0)), tool));
            Assert.True(ExcelSdk.ApplyAnalysis(session, preview).Changed);
            var book = ExcelSdk.GetDocument(session);
            var report = book.Sheets[^1];
            var calc = new WorkbookCalculation(book);
            var mean = calc.Value(report.Id, new(8, 1));
            var tail = calc.Value(report.Id, new(8, 2));
            Assert.Equal(27.897333333333325, mean.Number);
            Assert.Equal(1.23456789e-85, tail.Number);
            if (asDisplayed) Assert.Null(report.Cells[new(8, 1)].Style?.NumberFormatCode);
            else
            {
                var invariant = System.Globalization.CultureInfo.InvariantCulture;
                Assert.Equal("27.89733333", mean.Display(report.Cells[new(8, 1)].Style, invariant));
                Assert.Equal("1.23457E-85", tail.Display(report.Cells[new(8, 2)].Style, invariant));
            }
        }
    }

    [Fact]
    public async Task ManualModeUsesFreshFormulaResultsWithoutChangingSavedValues()
    {
        var sheet = Sheet(new double?[,] { { 1, 2 }, { 4, 5 } });
        sheet = sheet with { Cells = sheet.Cells.Add(new(0, 2), new("=A1+B1")).Add(new(1, 2), new("=A2+B2")) };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        await ExcelSdk.SetCalculationModeAsync(session, WorkbookCalculationMode.Manual);
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(0, 0), new("5")))]));
        var request = new ExcelAnalysisRequest(sheet.Id, new(new(0, 2), new(1, 2)), DescriptiveStatistics);
        var preview = await ExcelSdk.PreviewAnalysisAsync(session, request);
        Assert.Equal(8, At(preview.Report.Output, "summary", 0, 1));
        Assert.Equal(3, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet.Id, new(0, 2)).Number);
        Assert.True(ExcelSdk.ApplyAnalysis(session, preview).Changed);
        Assert.Equal(WorkbookCalculationMode.Manual, ExcelSdk.GetDocument(session).CalculationMode);
    }

    [Fact]
    public async Task SheetLimitAllowsPreviewAndPreventsInsertion()
    {
        var sheet = Sheet(new double?[,] { { 1 }, { 3 } });
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet, .. Enumerable.Range(1, 254).Select(i => Worksheet.Create($"Sheet{i}"))]);
        await using var session = ExcelSdk.FromDocument(book);
        var preview = await ExcelSdk.PreviewAnalysisAsync(session, new(sheet.Id, new(new(0, 0), new(1, 0)), DescriptiveStatistics));
        Assert.Equal(2, At(preview.Report.Output, "summary", 0, 1));
        Assert.False(preview.CanApply);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyAnalysis(session, preview));
        Assert.Equal(0, session.GetSnapshot().Revision);
    }

    [Fact]
    public async Task AnalysisIsBoundToItsSessionRevisionAndStructureProtection()
    {
        var sheet = Sheet(new double?[,] { { 1 }, { 2 } });
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var request = new ExcelAnalysisRequest(sheet.Id, new(new(0, 0), new(1, 0)), DescriptiveStatistics);
        await using var session = ExcelSdk.FromDocument(book);
        await using var other = ExcelSdk.FromDocument(book);
        await using var locked = ExcelSdk.FromDocument(book with { Protection = new() });
        var restricted = await ExcelSdk.PreviewAnalysisAsync(locked, request);
        Assert.False(restricted.CanApply);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyAnalysis(locked, restricted));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExcelSdk.PreviewAnalysisAsync(session, request, cancellationToken: new(true)));
        var cancelled = await ExcelSdk.PreviewAnalysisAsync(session, request);
        Assert.True(cancelled.Cancel());
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyAnalysis(session, cancelled));
        var preview = await ExcelSdk.PreviewAnalysisAsync(session, request);
        Assert.Throws<ArgumentException>(() => ExcelSdk.ApplyAnalysis(other, preview));
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "test",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(0, 0), new("4")))]));
        Assert.False(preview.CanApply);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyAnalysis(session, preview)).Diagnostic.Code);
        Assert.Single(ExcelSdk.GetDocument(session).Sheets);
    }

    [Fact]
    public async Task UnusableInputAndMalformedExtensionResultsNeverProduceReports()
    {
        var sheet = Worksheet.Create("Broken");
        sheet = sheet with { Cells = sheet.Cells.Add(new(0, 0), new("=1/0")).Add(new(1, 0), new("Text")) };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        foreach (var range in new CellRange[] { new(new(0, 0), new(0, 0)), new(new(1, 0), new(1, 0)),
            new(new(2, 0), new(2, 32)), new(new(0, 0), new(100000, 0)) })
            await Assert.ThrowsAsync<ArgumentException>(() => ExcelSdk.PreviewAnalysisAsync(session, new(sheet.Id, range, DescriptiveStatistics)));
        var broken = new ExcelAnalysisTool("test.invalid", "Invalid", "",
            static (_, _) => new("Test", "Test", [new("result", "Result", ["Value"], [new("Row", [])])]));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(broken, new double?[,] { { 1 } }));
        var invalid = new ExcelAnalysisTool("test.nonfinite", "Invalid", "",
            static (_, _) => new("Test", "Test", [new("result", "Result", ["Value"], [new("Row", [double.NaN])])]));
        await Assert.ThrowsAsync<ArithmeticException>(() => Run(invalid, new double?[,] { { 1 } }));
        Assert.Equal(Default.Length, Default.Select(t => t.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
