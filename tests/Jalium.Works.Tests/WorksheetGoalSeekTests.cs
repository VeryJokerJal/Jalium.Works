using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class WorksheetGoalSeekTests
{
    [Theory]
    [InlineData("=A1^2", 1, 2, 1.4142135623730951, 1e-8)]
    [InlineData("=A1*A1*A1+3*A1", 1, 36, 3, 1e-8)]
    [InlineData("=1/A1", 0, .25, 4, 1e-7)]
    [InlineData("=SQRT(A1-2)", 1, 3, 11, 1e-7)]
    [InlineData("=A1*5", 0, 5e100, 1e100, 1e89)]
    public void SolvesNonlinearInitiallyInvalidAndLargeMagnitudeFormulas(string formula, double start, double target,
        double expected, double inputTolerance)
    {
        var (document, sheet) = Model(formula, new Cell(start.ToString("G17", System.Globalization.CultureInfo.InvariantCulture)));
        var result = WorkbookGoalSeek.Solve(document, Request(sheet, target));
        Assert.Equal(WorkbookGoalSeekStatus.Converged, result.Status);
        Assert.InRange(Math.Abs(result.BestPoint!.Input - expected), 0, inputTolerance);
        Assert.InRange(result.BestPoint.AbsoluteError, 0, Math.Max(1e-9, Math.Abs(target) * 1e-12));
        Assert.InRange(result.Evaluations, 1, 120);
        Assert.Equal(start, new WorkbookCalculation(document).Value(sheet.Id, A("A1")).Number);
    }

    [Fact]
    public void FindsATangentRootWithoutAFalseBracket()
    {
        var (document, sheet) = Model("=(A1*A1-2)^2", new("1"));
        var result = WorkbookGoalSeek.Solve(document, Request(sheet, 0));
        Assert.Equal(WorkbookGoalSeekStatus.Converged, result.Status);
        Assert.InRange(Math.Abs(result.BestPoint!.Input - Math.Sqrt(2)), 0, 1e-5);
        Assert.InRange(result.BestPoint.AbsoluteError, 0, 1e-9);
    }

    [Theory]
    [InlineData("=IF(A1<0,-1,1)", 0)]
    [InlineData("=ROUND(A1,0)", .5)]
    [InlineData("=1/MAX(1,ABS(A1))", 0)]
    [InlineData("=(A1*A1)+1", 0)]
    public void DiscontinuousDiscreteAsymptoticAndUnreachableTargetsCannotBeApplied(string formula, double target)
    {
        var (document, sheet) = Model(formula, new("1"));
        var result = WorkbookGoalSeek.Solve(document, Request(sheet, target));
        Assert.False(result.CanApply);
        Assert.True(result.Status is WorkbookGoalSeekStatus.NoConvergence or WorkbookGoalSeekStatus.EvaluationLimit);
        Assert.InRange(result.Evaluations, 1, 120);
    }

    [Fact]
    public async Task PreviewDoesNotWriteAndAcceptsExactlyOnceWithUndoAndRedo()
    {
        var style = new CellStyle(Bold: true, NumberFormat: CellNumberFormat.Decimal);
        var (document, sheet) = Model("=A1*3", new Cell("2", Style: style));
        await using var author = ExcelSdk.FromDocument(document);
        var canceled = await ExcelSdk.PreviewGoalSeekAsync(author, Request(sheet, 30));
        Assert.True(canceled.CanApply);
        Assert.Equal(0, author.GetSnapshot().Revision);
        Assert.Equal("2", Input(author, sheet).Input);
        Assert.False(author.Undo());
        Assert.True(canceled.Cancel());
        Assert.False(canceled.Cancel());
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyGoalSeek(author, canceled));

        var ready = await ExcelSdk.PreviewGoalSeekAsync(author, Request(sheet, 30));
        var receipt = ExcelSdk.ApplyGoalSeek(author, ready);
        Assert.Equal(1, receipt.Revision);
        Assert.True(receipt.Changed);
        Assert.Equal("10", Input(author, sheet).Input);
        Assert.Equal(style, Input(author, sheet).Style);
        Assert.Equal(30, new WorkbookCalculation(ExcelSdk.GetDocument(author)).Value(sheet.Id, A("B1")).Number);
        Assert.False(ready.CanApply);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyGoalSeek(author, ready));
        Assert.True(author.Undo());
        Assert.Equal("2", Input(author, sheet).Input);
        Assert.False(author.Undo());
        Assert.True(author.Redo());
        Assert.Equal("10", Input(author, sheet).Input);
    }

    [Fact]
    public async Task PendingSolutionsAreRevisionAndSessionBound()
    {
        var (document, sheet) = Model("=A1*3", new("2"));
        await using var author = ExcelSdk.FromDocument(document);
        await using var parallel = ExcelSdk.FromDocument(document);
        var preview = await ExcelSdk.PreviewGoalSeekAsync(author, Request(sheet, 30));
        Assert.Throws<ArgumentException>(() => ExcelSdk.ApplyGoalSeek(parallel, preview));
        author.ApplyCommands(new(author.DocumentId, 0, Guid.NewGuid(), "tests.goal-seek",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("D1"), new("separate edit")))]));
        var stale = Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyGoalSeek(author, preview));
        Assert.Equal("REVISION_CONFLICT", stale.Diagnostic.Code);
        Assert.Equal("2", Input(author, sheet).Input);
        Assert.Equal(1, author.GetSnapshot().Revision);
    }

    [Fact]
    public async Task FollowsCrossSheetAndSpilledDependenciesAndAcceptsABlankInput()
    {
        var source = Worksheet.Create("Model");
        var report = Worksheet.Create("Report") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(A("B1"), new("=SEQUENCE(3,1,Model!A1,2)"))
                .Add(A("F1"), new("=B3"))
                .Add(A("G1"), new("=RANDARRAY(4)"))
        };
        var request = new WorkbookGoalSeekRequest(new(report.Id, A("F1")), 9, new(source.Id, A("A1")));
        await using var author = ExcelSdk.FromDocument(new(Guid.NewGuid(), [source, report]));
        var preview = await ExcelSdk.PreviewGoalSeekAsync(author, request);
        Assert.Equal(WorkbookGoalSeekStatus.Converged, preview.Result.Status);
        Assert.Equal(FormulaValueKind.Blank, preview.Result.OriginalInput.Kind);
        Assert.Equal(4, preview.Result.InitialResult.Number);
        Assert.Equal(5, preview.Result.BestPoint!.Input, 8);
        Assert.False(ExcelSdk.GetDocument(author).Sheets[0].Cells.ContainsKey(A("A1")));
        ExcelSdk.ApplyGoalSeek(author, preview);
        Assert.Equal(9, new WorkbookCalculation(ExcelSdk.GetDocument(author)).Value(report.Id, A("F1")).Number, 8);
        Assert.True(author.Undo());
        Assert.False(ExcelSdk.GetDocument(author).Sheets[0].Cells.ContainsKey(A("A1")));
    }

    [Fact]
    public void ReportsInvalidCellsOptionsDependenciesVolatilityAndCellValidation()
    {
        var (document, sheet) = Model("=A1*2", new("2"));
        Assert.Equal(WorkbookGoalSeekStatus.AlreadyAtTarget, Solve(document, Request(sheet, 4)).Status);
        Assert.Equal(WorkbookGoalSeekStatus.InvalidTarget, Solve(document, Request(sheet, 4) with { Target = new(sheet.Id, A("C1")) }).Status);
        Assert.Equal(WorkbookGoalSeekStatus.InvalidInput, Solve(document, Request(sheet, 4) with { Input = new(sheet.Id, A("B1")) }).Status);
        Assert.Equal(WorkbookGoalSeekStatus.InvalidOptions, Solve(document, Request(sheet, double.NaN)).Status);
        Assert.Equal(WorkbookGoalSeekStatus.InvalidOptions,
            Solve(document, Request(sheet, 4) with { Options = new(MinimumInput: 9, MaximumInput: 2) }).Status);
        Assert.Equal(WorkbookGoalSeekStatus.InvalidInput, Seek("=A1*2", new("2", CellValueKind.Text), 4).Status);
        Assert.Equal(WorkbookGoalSeekStatus.InvalidInput, Seek("=A1*2", new("=4"), 4).Status);
        Assert.Equal(WorkbookGoalSeekStatus.MissingDependency, Seek("=4", new("2"), 4).Status);
        Assert.Equal(WorkbookGoalSeekStatus.NonNumericResult, Seek("=\"constant\"", new("2"), 4).Status);
        Assert.Equal(WorkbookGoalSeekStatus.VolatileFormula, Seek("=A1+NOW()", new("2"), 4).Status);
        Assert.Equal(WorkbookGoalSeekStatus.FormulaError, Seek("=NO_SUCH_FUNCTION(A1)", new("2"), 4).Status);
        Assert.False(Solve(document, Request(sheet, 16) with { Options = new(MinimumInput: 0, MaximumInput: 3) }).CanApply);

        var range = new CellRange(A("A1"), A("A1"));
        var validation = new WorksheetValidation(Guid.NewGuid(), range, WorksheetValidationKind.Whole, First: 0, Second: 3);
        var guarded = document with { Sheets = [sheet with { Validations = [validation] }] };
        var rejected = Solve(guarded, Request(sheet, 16));
        Assert.Equal(WorkbookGoalSeekStatus.InputRejected, rejected.Status);
        Assert.False(rejected.CanApply);

        WorkbookGoalSeekResult Seek(string formula, Cell starting, double target)
        {
            var fixture = Model(formula, starting);
            return Solve(fixture.Document, Request(fixture.Sheet, target));
        }
    }

    [Fact]
    public async Task PreCancelledSearchDoesNotCreateAnEdit()
    {
        var (document, sheet) = Model("=A1*3", new("2"));
        await using var author = ExcelSdk.FromDocument(document);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await ExcelSdk.PreviewGoalSeekAsync(author, Request(sheet, 30), cancellationToken: canceled.Token));
        Assert.Equal(0, author.GetSnapshot().Revision);
    }

    private static (WorkbookDocument Document, Worksheet Sheet) Model(string formula, Cell data)
    {
        var sheet = Worksheet.Create("Model") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(A("A1"), data).Add(A("B1"), new(formula)) };
        return (new(Guid.NewGuid(), [sheet]), sheet);
    }

    private static WorkbookGoalSeekResult Solve(WorkbookDocument book, WorkbookGoalSeekRequest request) => WorkbookGoalSeek.Solve(book, request);
    private static WorkbookGoalSeekRequest Request(Worksheet sheet, double target) => new(new(sheet.Id, A("B1")), target, new(sheet.Id, A("A1")));
    private static CellAddress A(string address) => CellAddress.TryParse(address, out var result) ? result : throw new ArgumentException(address);
    private static Cell Input(WorksSession session, Worksheet sheet) => ExcelSdk.GetDocument(session).Sheets.Single(item => item.Id == sheet.Id).Cells[A("A1")];
}
