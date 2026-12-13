using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using static Jalium.Works.Tests.OfficeRoundTripTests;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class ExcelCustomFunctionTests
{
    [Fact]
    public async Task NestedCallsUseTypedArgumentsAndRefreshTransitiveDependentsAcrossSheets()
    {
        var source = Sheet("Inputs", ("A1", "2"), ("A2", "3"), ("B1", "=demo.sum(A1:A2)"),
            ("B2", "=DEMO.SUM(A1:A2)"), ("C1", "=DEMO.NEXT(DEMO.SUM(A1:A2))"));
        var target = Sheet("Result", ("A1", "=Inputs!C1+Inputs!B2"), ("A2", "=DEMO.NEXT(Inputs!B2)"));
        await using var session = Book(target, source);
        int calls = 0;
        var set = new ExcelFunctionSet([
            new("Demo.Sum", [ExcelFunctionParameter.Range], async (args, token) =>
            {
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref calls);
                return FormulaValue.Numeric(args[0].Values.Sum(value => value.Number));
            }, IsPure: true),
            new("DEMO.NEXT", [ExcelFunctionParameter.Number], (args, _) =>
                new(FormulaValue.Numeric(args[0].Values[0].Number + 1)))
        ], ["demo.sum", "demo.next"]);
        var opening = session.GetSnapshot();
        Assert.Equal(FormulaValue.Error("#NAME?"), await Value(session, target));
        var report = await ExcelSdk.RecalculateFunctionsAsync(session, set);
        Assert.Equal(1, calls);
        Assert.Equal(3, report.Calls);
        Assert.Equal(2, report.Reused);
        Assert.Equal(0, report.Failures);
        Assert.Equal(FormulaValue.Numeric(11), await Value(session, target));
        Assert.Equal(FormulaValue.Numeric(6), await Value(session, target, "A2"));
        Assert.Same(opening, session.GetSnapshot());
        Assert.Equal(FormulaValue.Error("#NAME?"), new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(target.Id, default));
        Write(session, source, "A2", "8");
        Assert.Equal(FormulaValue.Error("#NAME?"), await Value(session, target));
        var next = await ExcelSdk.RecalculateFunctionsAsync(session, set);
        Assert.True(next.Generation > report.Generation);
        Assert.Equal(2, calls);
        Assert.Equal(FormulaValue.Numeric(21), await Value(session, target));
        session.Undo();
        Assert.Equal(FormulaValue.Error("#NAME?"), await Value(session, target));
    }

    [Fact]
    public async Task ExplicitGrantsPrecedeArgumentsAndBranchSelectionPrecedesExecution()
    {
        int calls = 0;
        var sheet = Sheet("Data", ("A1", "=DEMO.DENIED(DEMO.TEST())"), ("B1", "=IF(FALSE,DEMO.TEST(),4)"),
            ("C1", "=IFERROR(DEMO.DENIED(3),42)"), ("D1", "=DEMO.TEST(4)"), ("E1", "=DEMO.UNKNOWN()"));
        await using var session = Book(sheet);
        var functions = new ExcelFunctionSet([
            new("demo.denied", [ExcelFunctionParameter.Number], (_, _) => throw new InvalidOperationException()),
            new("demo.test", [], (_, _) => new(FormulaValue.Numeric(++calls)))], ["demo.test"]);
        var report = await ExcelSdk.RecalculateFunctionsAsync(session, functions);
        Assert.Equal(0, calls);
        Assert.Equal(0, report.Calls);
        Assert.Equal(FormulaValue.Error("#BLOCKED!"), await Value(session, sheet));
        Assert.Equal(FormulaValue.Numeric(4), await Value(session, sheet, "B1"));
        Assert.Equal(FormulaValue.Numeric(42), await Value(session, sheet, "C1"));
        Assert.Equal(FormulaValue.Error("#VALUE!"), await Value(session, sheet, "D1"));
        Assert.True((await Read(session, sheet, "D1")).NeedsRecalculation);
        Assert.Equal(FormulaValue.Error("#NAME?"), await Value(session, sheet, "E1"));
        Assert.Contains(report.Issues, issue => issue.Failure == ExcelFunctionFailure.InvalidArguments);
        Assert.Contains(report.Issues, issue => issue.Failure == ExcelFunctionFailure.PermissionDenied);
    }

    [Fact]
    public async Task EditedAndSupersededGenerationsCannotPublishLateValues()
    {
        var sheet = Sheet("Data", ("A1", "=DEMO.FETCH()"), ("B1", "=A1*10"));
        await using var session = Book(sheet);
        var first = new Deferred();
        var old = ExcelSdk.RecalculateFunctionsAsync(session, first.Set);
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var next = await ExcelSdk.RecalculateFunctionsAsync(session, Constant(7));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old.WaitAsync(TimeSpan.FromSeconds(10)));
        await first.FinishAsync();
        Assert.Equal(2, next.Generation);
        Assert.Equal(FormulaValue.Numeric(70), await Value(session, sheet, "B1"));
        var second = new Deferred();
        var editing = ExcelSdk.RecalculateFunctionsAsync(session, second.Set);
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(FormulaValue.Error("#NAME?"), await Value(session, sheet));
        Write(session, sheet, "A1", "=1+2");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editing.WaitAsync(TimeSpan.FromSeconds(10)));
        await second.FinishAsync();
        Assert.Equal(FormulaValue.Numeric(30), await Value(session, sheet, "B1"));
    }

    [Fact]
    public async Task TimeoutIsLocalAndLateResultsNeverBecomeSuccessfulCaches()
    {
        var sheet = Sheet("Data", ("A1", "=DEMO.FETCH()"), ("B1", "=A1+1"), ("C1", "=4+5"));
        await using var session = Book(sheet);
        var waiting = new Deferred();
        var report = await ExcelSdk.RecalculateFunctionsAsync(session, waiting.WithTimeout(TimeSpan.FromMilliseconds(200)));
        Assert.Equal(ExcelFunctionFailure.TimedOut, Assert.Single(report.Issues).Failure);
        await waiting.FinishAsync();
        foreach (var address in new[] { "A1", "B1" })
        {
            var cell = await Read(session, sheet, address);
            Assert.Equal(FormulaValue.Error("#BUSY!"), cell.Value);
            Assert.True(cell.NeedsRecalculation);
            Assert.Equal(WorkbookFormulaResultOrigin.None, cell.ResultOrigin);
        }
        Assert.Equal(FormulaValue.Numeric(9), await Value(session, sheet, "C1"));
        Assert.Null(ExcelSdk.GetDocument(session).Sheets[0].Cells[default].CalculatedCache);
        await ExcelSdk.RecalculateFunctionsAsync(session, Constant(10));
        Assert.Equal(FormulaValue.Numeric(11), await Value(session, sheet, "B1"));
        ExcelSdk.ClearFunctionResults(session);
        Assert.Equal(FormulaValue.Error("#NAME?"), await Value(session, sheet));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("clear")]
    [InlineData("close")]
    [InlineData("budget")]
    public async Task CancellationDoesNotWaitForAnUncooperativeCallback(string action)
    {
        var sheet = Sheet("Data", ("A1", "=DEMO.FETCH()"));
        await using var session = Book(sheet);
        using var external = new CancellationTokenSource();
        var waiting = new Deferred();
        var work = ExcelSdk.RecalculateFunctionsAsync(session,
            action == "budget" ? waiting.WithTimeout(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(350)) : waiting.Set, external.Token);
        await waiting.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (action == "cancel") external.Cancel();
        if (action == "clear") ExcelSdk.ClearFunctionResults(session);
        if (action == "close") await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        if (action == "budget") await Assert.ThrowsAsync<TimeoutException>(() => work);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(5)));
        await waiting.FinishAsync();
        if (action != "close") Assert.Equal(FormulaValue.Error("#NAME?"), await Value(session, sheet));
    }

    [Fact]
    public async Task TimedOutHandlersHoldTheirSlotsUntilTheyReturn()
    {
        var sheet = Sheet("Queue", ("A1", "=DEMO.WAIT()"), ("A2", "=DEMO.WAIT()"),
            ("A3", "=DEMO.WAIT()"), ("A4", "=DEMO.WAIT()"), ("A5", "=DEMO.WAIT()"), ("A6", "=21*2"));
        await using var session = Book(sheet);
        var release = new TaskCompletionSource<FormulaValue>(TaskCreationOptions.RunContinuationsAsynchronously);
        var functions = new ExcelFunctionSet([new("DEMO.WAIT", [], (_, _) => new(release.Task))],
            ["DEMO.WAIT"], new() { Timeout = TimeSpan.FromMilliseconds(200) });
        try
        {
            var report = await ExcelSdk.RecalculateFunctionsAsync(session, functions);
            Assert.Equal(4, report.Calls);
            Assert.Equal(4, report.Issues.Count(issue => issue.Failure == ExcelFunctionFailure.TimedOut));
            Assert.Equal(FormulaValue.Error("#LIMIT!"), await Value(session, sheet, "A5"));
            Assert.Equal(FormulaValue.Numeric(42), await Value(session, sheet, "A6"));
        }
        finally { release.TrySetResult(FormulaValue.Numeric(99)); }
    }

    [Fact]
    public async Task PureFailureDoesNotPoisonAnotherSiteAndSecretsDoNotEnterTheReport()
    {
        var sheet = Sheet("Data", ("A1", "=DEMO.FETCH()"), ("B1", "=DEMO.FETCH()"), ("C1", "=B1+1"),
            ("D1", "=DEMO.FETCH()"), ("E1", "=2+3"));
        await using var session = Book(sheet);
        int attempts = 0;
        var set = new ExcelFunctionSet([new("DEMO.FETCH", [], (_, _) =>
            ++attempts == 1 ? throw new InvalidOperationException("HOST_SECRET") : new(FormulaValue.Numeric(8)), true)], ["DEMO.FETCH"]);
        var report = await ExcelSdk.RecalculateFunctionsAsync(session, set);
        Assert.Equal(2, attempts);
        Assert.Equal(ExcelFunctionFailure.Failed, Assert.Single(report.Issues).Failure);
        Assert.DoesNotContain("HOST_SECRET", report.ToString());
        Assert.Equal(FormulaValue.Error("#CONNECT!"), await Value(session, sheet));
        Assert.Equal(FormulaValue.Numeric(9), await Value(session, sheet, "C1"));
        Assert.Equal(FormulaValue.Numeric(8), await Value(session, sheet, "D1"));
        Assert.Equal(FormulaValue.Numeric(5), await Value(session, sheet, "E1"));
    }

    [Fact]
    public async Task ManualWorkbookEvaluatesSpillBranchesWithoutChangingManualState()
    {
        var sheet = Sheet("Data", ("A1", "=SEQUENCE(DEMO.FETCH(),1)"), ("B1", "=SUM(A1#)"));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]) { CalculationMode = WorkbookCalculationMode.Manual });
        var report = await ExcelSdk.RecalculateFunctionsAsync(session, Constant(3));
        Assert.Equal(1, report.Calls);
        Assert.Equal(FormulaValue.Numeric(3), await Value(session, sheet, "A3"));
        Assert.Equal(FormulaValue.Numeric(6), await Value(session, sheet, "B1"));
        Assert.Equal(new CellRange(default, Address("A3")), ExcelSdk.GetSpill(session, sheet.Id, Address("A2"))?.Range);
        Assert.Equal(WorkbookCalculationMode.Manual, ExcelSdk.GetDocument(session).CalculationMode);
        Assert.Null(sheet.Cells[default].CalculatedCache);
    }

    [Fact]
    public async Task EnforcesTypesCallAndArgumentBudgetsAndRejectsMalformedResults()
    {
        var sheet = Sheet("Data", ("A1", "=DEMO.N(1,TRUE,\"ok\")"), ("B1", "=DEMO.N(1,FALSE,\"ok\")"),
            ("C1", "=DEMO.N(\"1\",TRUE,\"ok\")"), ("D1", "=DEMO.R(A1:C1)"), ("E1", "=DEMO.R(A2:C2)"));
        await using var session = Book(sheet);
        var functions = new ExcelFunctionSet([
            new("DEMO.N", [ExcelFunctionParameter.Number, ExcelFunctionParameter.Boolean, ExcelFunctionParameter.Text],
                (_, _) => new(new FormulaValue(FormulaValueKind.Number, double.NaN, null))),
            new("DEMO.R", [ExcelFunctionParameter.Range], (_, _) => new(FormulaValue.Numeric(5)))
        ], ["DEMO.N", "DEMO.R"], new() { MaximumCalls = 1, MaximumArgumentValues = 4 });
        var report = await ExcelSdk.RecalculateFunctionsAsync(session, functions);
        Assert.Equal(1, report.Calls);
        Assert.Contains(report.Issues, item => item.Failure == ExcelFunctionFailure.InvalidResult);
        Assert.Contains(report.Issues, item => item.Failure == ExcelFunctionFailure.BudgetExceeded);
        Assert.Contains(report.Issues, item => item.Failure == ExcelFunctionFailure.InvalidArguments);
        Assert.Equal(FormulaValue.Error("#CONNECT!"), await Value(session, sheet));
        Assert.Equal(FormulaValue.Error("#LIMIT!"), await Value(session, sheet, "B1"));
        Assert.Equal(FormulaValue.Error("#VALUE!"), await Value(session, sheet, "C1"));
        Assert.Equal(FormulaValue.Error("#LIMIT!"), await Value(session, sheet, "E1"));
    }

    [Fact]
    public async Task AuditSelectionClipboardAndChartsProjectTheSameGenerationWithoutReinvokingCallbacks()
    {
        var sheet = Sheet("Metrics", ("A1", "Item"), ("B1", "Cost"), ("A2", "Part"), ("A3", "Total"),
            ("B2", "=DEMO.FETCH()"), ("B3", "=B2*2"));
        var original = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var chart = WorksheetCharts.FromSelection(original, sheet.Id, new(default, Address("B3")), WorksheetChartKind.Column, "Cost");
        await using var session = ExcelSdk.FromDocument(original with { Sheets = [sheet with { Charts = [chart] }] });
        int invoked = 0;
        var registry = new ExcelFunctionSet([new("DEMO.FETCH", [], (_, _) => new(FormulaValue.Numeric(5 + ++invoked)))], ["DEMO.FETCH"]);
        var report = await ExcelSdk.RecalculateFunctionsAsync(session, registry);
        var range = new CellRange(Address("B2"), Address("B3"));
        var total = FormulaValue.Numeric(12);
        Assert.Equal("12", ExcelSdk.GetCellPresentation(session, sheet.Id, range.End).Text);
        Assert.Equal(total, ExcelSdk.CopyCells(session, sheet.Id, range).Cells[1].Calculated);
        Assert.Equal(18d, ExcelSdk.SummarizeWorksheetSelection(session, sheet.Id, WorksheetSelection.Single(range)).Sum);
        Assert.Equal(total, ExcelSdk.CalculateChart(session, sheet.Id, chart.Id).Series[0].Values.Points[1].Value);
        Assert.Equal(12d, ExcelSdk.CopyChart(session, sheet.Id, chart.Id).Chart.Series[0].Values[1]);
        var audit = await ExcelSdk.AuditFormulaAsync(session, sheet.Id, range.End);
        Assert.Equal(total, audit.Value);
        Assert.Contains(audit.Precedents, item => item.Range.Contains(range.Start));
        Assert.Equal(1, invoked);
        Write(session, sheet, "B2", "20");
        Assert.Equal("40", ExcelSdk.GetCellPresentation(session, sheet.Id, range.End).Text);
        Assert.Equal("#NAME?", ExcelSdk.GetCellPresentation(session, sheet.Id, range.End, revision: report.Revision).Text);
        Assert.Equal(1, invoked);
    }

    [Fact]
    public async Task HintsRespectLocaleAndDefinedLambdaShadowsARegistration()
    {
        var input = Sheet("Library", ("A1", "=DEMO.TOTAL(5,4)"));
        var other = Sheet("Desk", ("A1", "=DEMO.TOTAL(5,4)"));
        var workbook = new WorkbookDocument(Guid.NewGuid(), [input, other])
        {
            DefinedNames = [new(Guid.NewGuid(), "DEMO.TOTAL", input.Id, "=LAMBDA(first,second,first+second)")]
        };
        await using var session = ExcelSdk.FromDocument(workbook);
        int callbacks = 0;
        var functions = new ExcelFunctionSet([new("DEMO.TOTAL", [ExcelFunctionParameter.Number, ExcelFunctionParameter.Number],
            (args, _) =>
            {
                callbacks++;
                return new(FormulaValue.Numeric(args[0].Values[0].Number * args[1].Values[0].Number));
            }) { Description = "Scale a quantity" }], ["DEMO.TOTAL"]);
        const string draft = "=demo.total(5;";
        Assert.Null(functions.GetFormulaHint(draft, draft.Length, WorksheetFormulaLocale.DeDe, workbook, input.Id));
        var hint = functions.GetFormulaHint(draft, draft.Length, WorksheetFormulaLocale.DeDe, workbook, other.Id);
        Assert.NotNull(hint);
        Assert.Equal("DEMO.TOTAL(number; number)", hint.Signature);
        Assert.Equal(ExcelFunctionParameter.Number, hint.Parameter);
        Assert.Equal(1, hint.ArgumentIndex);
        Assert.True(hint.IsGranted);
        Assert.Equal(0, callbacks);
        await ExcelSdk.RecalculateFunctionsAsync(session, functions);
        Assert.Equal(FormulaValue.Numeric(9), await Value(session, input));
        Assert.Equal(FormulaValue.Numeric(20), await Value(session, other));
        Assert.Equal(1, callbacks);
    }

    [Theory]
    [InlineData(Format.Xlsx, "sample.xlsx")]
    [InlineData(Format.Works, "sample.jwork")]
    public async Task SavingPreservesFormulaWithoutExportingCallbacksOrSessionValues(Format format, string name)
    {
        var sheet = Sheet("Desk", ("A1", "=DEMO.FETCH()"), ("B1", "=A1+1"));
        await using var session = Book(sheet);
        var report = await ExcelSdk.RecalculateFunctionsAsync(session, Constant(724189));
        Assert.Equal(1, report.Calls);
        Assert.Equal(FormulaValue.Numeric(724190), await Value(session, sheet, "B1"));
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        stream.Position = 0;
        await using var opened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions(name));
        var saved = ExcelSdk.GetDocument(opened).Sheets[0];
        Assert.Equal("=DEMO.FETCH()", saved.Cells[default].Input);
        foreach (var key in new[] { "A1", "B1" })
        {
            var read = await Read(opened, saved, key);
            Assert.Equal(FormulaValue.Error("#NAME?"), read.Value);
            Assert.Null(read.ImportedStaleValue);
        }
        await ExcelSdk.RecalculateFunctionsAsync(opened, Constant(9));
        Assert.Equal(FormulaValue.Numeric(10), await Value(opened, saved, "B1"));
        Assert.Equal(FormulaValue.Numeric(724190), await Value(session, sheet, "B1"));
    }

    [Fact]
    public async Task IdenticalNonPureCallsAreDistinctAndReadbackNeverExecutesHostCode()
    {
        int count = 0;
        var sheet = Sheet("Data", ("A1", "=DEMO.FETCH()+DEMO.FETCH()"), ("B1", "=A1*2"), ("C1", "=DEMO.FETCH()"));
        await using var session = Book(sheet);
        var registry = new ExcelFunctionSet([new("DEMO.FETCH", [], (_, _) => new(FormulaValue.Numeric(++count)))], ["DEMO.FETCH"]);
        var progress = new List<WorkbookRecalculationProgress>();
        var report = await ExcelSdk.RecalculateFunctionsAsync(session, registry, progress: new CaptureProgress(progress));
        Assert.Equal(3, report.Calls);
        Assert.Equal(0, report.Reused);
        Assert.Equal(new WorkbookRecalculationProgress(0, 3), progress.First());
        Assert.Equal(new WorkbookRecalculationProgress(3, 3), progress.Last());
        var queries = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Value(session, sheet, "B1")));
        Assert.All(queries, value => Assert.Equal(FormulaValue.Numeric(6), value));
        Assert.Equal(3, count);
        var values = session.FunctionResults(session.GetSnapshot())!;
        Assert.Equal(FormulaValue.Error("#NAME?"), values.WithDocument(ExcelSdk.GetDocument(session)).Value(sheet.Id, default));
    }

    private sealed class CaptureProgress(List<WorkbookRecalculationProgress> progress) : IProgress<WorkbookRecalculationProgress>
    {
        public void Report(WorkbookRecalculationProgress value) => progress.Add(value);
    }

    [Fact]
    public void RejectsAmbiguousRegistrationsAndUnexpectedGrants()
    {
        var definition = new ExcelCustomFunction("DEMO.FETCH", [], (_, _) => new(FormulaValue.Blank));
        foreach (string name in new[] { "SUM", "_xlfn.DEMO.FETCH", "demo..test", "DEMO.X!", "STDEV.S" })
            Assert.Throws<ArgumentException>(() => new ExcelFunctionSet([definition with { Name = name }]));
        Assert.Throws<ArgumentException>(() => new ExcelFunctionSet([definition, definition with { Name = "demo.fetch" }]));
        Assert.Throws<ArgumentException>(() => new ExcelFunctionSet([definition], ["unregistered"]));
        Assert.Empty(new ExcelFunctionSet([definition]).GrantedNames);
    }

    private sealed class Deferred
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ExcelFunctionSet Set => WithTimeout(TimeSpan.FromSeconds(20));

        internal ExcelFunctionSet WithTimeout(TimeSpan timeout, TimeSpan? total = null) =>
            new([new("DEMO.FETCH", [], async (_, token) =>
            {
                using var watch = token.Register(() => _cancelled.TrySetResult());
                Started.TrySetResult();
                await _release.Task;
                return FormulaValue.Numeric(999);
            })], ["DEMO.FETCH"], new() { Timeout = timeout, TotalTimeout = total ?? TimeSpan.FromMinutes(1) });

        internal async Task FinishAsync()
        {
            try { await _cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { _release.TrySetResult(); }
        }
    }

    private static ExcelFunctionSet Constant(int value) =>
        new([new("DEMO.FETCH", [], (_, _) => new(FormulaValue.Numeric(value)))], ["DEMO.FETCH"]);
    private static WorksSession Book(params Worksheet[] sheets) => ExcelSdk.FromDocument(new(Guid.NewGuid(), [.. sheets]));
    private static Worksheet Sheet(string name, params (string Key, string Value)[] cells) =>
        Worksheet.Create(name) with { Cells = cells.ToImmutableDictionary(cell => Address(cell.Key), cell => new Cell(cell.Value)) };
    private static void Write(WorksSession session, Worksheet sheet, string key, string value) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "host",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address(key), new(value)))]));
    private static async Task<CalculatedCell> Read(WorksSession session, Worksheet sheet, string key) =>
        (await session.CalculateAsync(sheet.Id, new(Address(key), Address(key)))).Cells.Single();
    private static async Task<FormulaValue> Value(WorksSession session, Worksheet sheet, string key = "A1") =>
        (await Read(session, sheet, key)).Value;
}
