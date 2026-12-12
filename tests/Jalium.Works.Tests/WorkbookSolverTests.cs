using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Direction = Jalium.Works.Engine.WorkbookSolverObjective;
using Domain = Jalium.Works.Engine.WorkbookSolverDomain;
using Relation = Jalium.Works.Engine.WorkbookSolverRelation;
using Status = Jalium.Works.Engine.WorkbookSolverStatus;
using Strategy = Jalium.Works.Engine.WorkbookSolverStrategy;

namespace Jalium.Works.Tests;

public sealed class WorkbookSolverTests
{
    private static CellAddress A(string name) => CellAddress.TryParse(name, out var cell) ? cell : throw new ArgumentException(name);
    private static Worksheet Sheet(string objective, params (string Name, string Input)[] data) => Worksheet.Create("Model") with
    {
        Cells = data.ToImmutableDictionary(item => A(item.Name), item => new Cell(item.Input)).Add(A("C1"), new(objective))
    };
    private static WorkbookDocument Book(params Worksheet[] sheets) => new(Guid.NewGuid(), [.. sheets]);
    private static WorksheetFormulaCell C(Worksheet sheet, string name) => new(sheet.Id, A(name));
    private static WorkbookSolverRequest Model(Worksheet sheet, params WorkbookSolverConstraint[] constraints) =>
        new(C(sheet, "C1"), Direction.Maximize, [new(C(sheet, "A1")), new(C(sheet, "B1"))], [.. constraints]);

    [Fact]
    public void ContinuousAllocationReturnsOriginalUnitsAndLiveConstraintValues()
    {
        var sheet = Sheet("=SUMPRODUCT(A1:B1,A2:B2)+5", ("A1", "1"), ("B1", "2"), ("A2", "40"), ("B2", "30"),
            ("D1", "=2*A1+B1"), ("D2", "=SUM(A1:B1)+B1"), ("E1", "100"), ("E2", "80"));
        var request = Model(sheet, new(C(sheet, "D1"), Relation.LessOrEqual, Right: C(sheet, "E1")),
            new(C(sheet, "D2"), Relation.LessOrEqual, Right: C(sheet, "E2")));
        var result = WorkbookSolver.Solve(Book(sheet), request);
        Assert.Equal(Status.Optimal, result.Status);
        Assert.Equal(Strategy.Linear, result.Strategy);
        Assert.Equal(105, result.InitialObjective.Number);
        Assert.Equal(2205, result.Objective);
        Assert.Equal(2205, result.BestBound);
        Assert.Equal(new[] { 40d, 20d }, result.Assignments.Select(item => item.Value));
        Assert.Equal(new[] { 100d, 80d }, result.Checks.Select(item => item.Right));
        Assert.All(result.Checks, item => Assert.Equal(0, item.Violation));
        Assert.True(result.Pivots > 0);
        Assert.Equal("1", sheet.Cells[A("A1")].Input);
    }

    [Fact]
    public void PhaseOneHandlesNegativeInputsRedundantEqualitiesAndMinimization()
    {
        var sheet = Sheet("=2*A1+B1-7", ("D1", "=A1+B1"), ("D2", "=2*D1"));
        var request = Model(sheet, new(C(sheet, "D1"), Relation.Equal, 4),
            new(C(sheet, "D2"), Relation.Equal, 8), new(C(sheet, "B1"), Relation.GreaterOrEqual, 3)) with
        {
            Direction = Direction.Minimize,
            Variables = [new(C(sheet, "A1"), Minimum: null), new(C(sheet, "B1"), Maximum: 6)]
        };
        var result = WorkbookSolver.Solve(Book(sheet), request);
        Assert.True(result.ProvenOptimal, result.Message);
        Assert.Equal(-5, result.BestBound);
        Assert.Equal(-5, result.Objective);
        Assert.Equal(new[] { -2d, 6d }, result.Assignments.Select(v => v.Value));
        var target = WorkbookSolver.Solve(Book(sheet), request with { Direction = Direction.Target, Target = -4 });
        Assert.Equal(Status.TargetReached, target.Status);
        Assert.Null(target.BestBound);
        Assert.Equal(-4, target.Objective);
        Assert.False(target.ProvenOptimal);
    }

    [Fact]
    public void InfeasibleUnboundedAndUnprovenAreDifferentOutcomes()
    {
        var sheet = Sheet("=A1+B1");
        var book = Book(sheet);
        Assert.Equal(Status.Unbounded, WorkbookSolver.Solve(book, Model(sheet)).Status);
        var impossible = Model(sheet, new(C(sheet, "A1"), Relation.LessOrEqual, 1),
            new(C(sheet, "A1"), Relation.GreaterOrEqual, 2));
        var result = WorkbookSolver.Solve(book, impossible);
        Assert.Equal(Status.Infeasible, result.Status);
        Assert.False(result.CanApply);
        Assert.Empty(result.Assignments);
        Assert.Equal(Status.NoSolution, WorkbookSolver.Solve(book,
            Model(sheet) with { Variables = [new(C(sheet, "A1"), Domain.Integer)] }).Status);
        Assert.Equal(Status.Infeasible, WorkbookSolver.Solve(book, Model(sheet) with
        {
            Direction = Direction.Target, Target = .5,
            Variables = [new(C(sheet, "A1"), Domain.Binary), new(C(sheet, "B1"), Domain.Binary)]
        }).Status);
    }

    [Fact]
    public void RelaxationBoundSurvivesInterruptionAndCannotBeCommittedAsAnIntegerSolution()
    {
        var sheet = Sheet("=5*A1+4*B1", ("D1", "=6*A1+4*B1"), ("D2", "=A1+2*B1"));
        var model = Model(sheet, new(C(sheet, "D1"), Relation.LessOrEqual, 24),
            new(C(sheet, "D2"), Relation.LessOrEqual, 6)) with
        {
            Variables = [new(C(sheet, "A1"), Domain.Integer), new(C(sheet, "B1"), Domain.Integer)]
        };
        var limited = WorkbookSolver.Solve(Book(sheet), model with { Options = new(MaximumNodes: 1) });
        Assert.Equal(Status.LimitReached, limited.Status);
        Assert.Equal(21, limited.BestBound);
        Assert.Null(limited.Objective);
        Assert.False(limited.CanApply);
        var complete = WorkbookSolver.Solve(Book(sheet), model);
        Assert.Equal(Status.Optimal, complete.Status);
        Assert.Equal(20, complete.Objective);
        Assert.Equal(20, complete.BestBound);
        Assert.True(complete.Nodes > 1);
        Assert.Equal(new[] { 4d, 0d }, complete.Assignments.Select(v => v.Value));
    }

    [Fact]
    public void BothIntegerDirectionsAgreeWithAnIndependentExhaustiveSearch()
    {
        var rng = new Random(420);
        for (int test = 0; test < 60; test++)
        {
            int p = rng.Next(-5, 8), q = rng.Next(-5, 8), a = rng.Next(1, 6), b = rng.Next(1, 6);
            int limit = rng.Next(-8, 22), floor = rng.Next(-6, 6);
            bool minimize = test % 2 == 0, binary = test % 3 == 0;
            var sheet = Sheet($"={p}*A1+{q}*B1", ("D1", $"={a}*A1+{b}*B1"), ("D2", "=A1-B1"));
            var model = Model(sheet, new(C(sheet, "D1"), Relation.LessOrEqual, limit),
                new(C(sheet, "D2"), Relation.GreaterOrEqual, floor)) with
            {
                Direction = minimize ? Direction.Minimize : Direction.Maximize,
                Variables = [new(C(sheet, "A1"), Domain.Integer, -3, 6),
                    new(C(sheet, "B1"), binary ? Domain.Binary : Domain.Integer, 0, 7)]
            };
            var expected = (from x in Enumerable.Range(-3, 10)
                            from y in Enumerable.Range(0, binary ? 2 : 8)
                            where a * x + b * y <= limit && x - y >= floor
                            select (double)(p * x + q * y)).ToArray();
            var result = WorkbookSolver.Solve(Book(sheet), model);
            if (expected.Length == 0) Assert.Equal(Status.Infeasible, result.Status);
            else
            {
                Assert.True(result.ProvenOptimal, $"case {test} {result.Message}");
                Assert.Equal(minimize ? expected.Min() : expected.Max(), result.Objective);
                Assert.Equal(result.Objective, result.BestBound);
                Assert.All(result.Assignments, cell => Assert.Equal(Math.Truncate(cell.Value), cell.Value));
            }
        }
    }

    [Fact]
    public void VerySmallPivotsAndDecimalBoundsDoNotDisappear()
    {
        var sheet = Sheet("=0.0000000000001*A1+B1/10", ("D1", "=0.000000000001*A1"));
        var model = Model(sheet, new(C(sheet, "D1"), Relation.LessOrEqual, 3e-12),
            new(C(sheet, "B1"), Relation.LessOrEqual, .1));
        var result = WorkbookSolver.Solve(Book(sheet), model);
        Assert.True(result.ProvenOptimal, result.Message);
        Assert.Equal(3, result.Assignments[0].Value);
        Assert.Equal(.1, result.Assignments[1].Value);
        Assert.Equal(.0100000000003, result.Objective!.Value, 14);
    }

    [Fact]
    public void NonlinearObjectiveUsesRealWorkbookValuesAndNeverClaimsGlobalOptimality()
    {
        var sheet = Sheet("=(A1-3)^2+(B1-4)^2", ("D1", "=A1^2+B1^2"), ("A1", "0"), ("B1", "0"));
        var model = Model(sheet, new WorkbookSolverConstraint(C(sheet, "D1"), Relation.LessOrEqual, 25))
            with { Direction = Direction.Minimize };
        var result = WorkbookSolver.Solve(Book(sheet), model);
        Assert.Equal(Strategy.LocalSearch, result.Strategy);
        Assert.Equal(Status.Feasible, result.Status);
        Assert.InRange(result.Objective!.Value, 0, 1e-8);
        Assert.False(result.ProvenOptimal);
        Assert.Null(result.BestBound);
        Assert.True(result.CanApply);
        Assert.Equal(Status.Unsupported, WorkbookSolver.Solve(Book(sheet), model with { Options = new(Strategy.Linear) }).Status);
        var nonlinearConstraint = WorkbookSolver.Solve(Book(sheet with
        {
            Cells = sheet.Cells.SetItem(A("C1"), new("=A1+B1"))
        }), model with { Direction = Direction.Maximize });
        Assert.Equal(Status.Feasible, nonlinearConstraint.Status);
        Assert.InRange(nonlinearConstraint.Objective!.Value, 7.07, 7.072);
        Assert.True(nonlinearConstraint.Checks.Single().Violation <= 1e-7);
        var impossible = WorkbookSolver.Solve(Book(sheet), model with { Direction = Direction.Target, Target = -1 });
        Assert.Equal(Status.NoSolution, impossible.Status);
        Assert.False(impossible.CanApply);
    }

    [Fact]
    public void LocalSearchCanLeaveAnUndefinedStartingPointWithAPairedMove()
    {
        var sheet = Sheet("=1/(A1*B1)", ("A1", "0"), ("B1", "0"));
        var model = Model(sheet) with
        {
            Direction = Direction.Minimize,
            Variables = [new(C(sheet, "A1"), Domain.Integer, Maximum: 4), new(C(sheet, "B1"), Maximum: 2)]
        };
        var result = WorkbookSolver.Solve(Book(sheet), model);
        Assert.Equal(Status.Feasible, result.Status);
        Assert.Equal(.125, result.Objective);
        Assert.Null(result.BestBound);
        Assert.Equal("#DIV/0!", result.InitialObjective.Text);
    }

    [Fact]
    public void MinimizedMixedIntegerModelReportsALowerBoundBeforeBranching()
    {
        var sheet = Sheet("=A1+B1", ("D1", "=2*A1+B1"));
        var model = Model(sheet, new WorkbookSolverConstraint(C(sheet, "D1"), Relation.GreaterOrEqual, 3.4)) with
        {
            Direction = Direction.Minimize,
            Variables = [new(C(sheet, "A1"), Domain.Integer), new(C(sheet, "B1"))]
        };
        var book = Book(sheet);
        var limited = WorkbookSolver.Solve(book, model with { Options = new(MaximumNodes: 1) });
        Assert.Equal(Status.LimitReached, limited.Status);
        Assert.Equal(1.7, limited.BestBound);
        Assert.Null(limited.Objective);
        var incumbent = WorkbookSolver.Solve(book, model with { Options = new(MaximumNodes: 2) });
        Assert.Equal(Status.LimitReached, incumbent.Status);
        Assert.Equal(2.4, incumbent.Objective);
        Assert.Equal(1.7, incumbent.BestBound);
        Assert.False(incumbent.ProvenOptimal);
        Assert.True(incumbent.CanApply);
        var result = WorkbookSolver.Solve(book, model);
        Assert.Equal(Status.Optimal, result.Status);
        Assert.Equal(2, result.Objective);
        Assert.Equal(2, result.BestBound);
    }

    [Fact]
    public void CurvesAndDiscontinuitiesCannotBeCertifiedBySampling()
    {
        var sheet = Sheet("=IF(A1<2,0,10)", ("A1", "0"));
        var model = Model(sheet) with { Direction = Direction.Target, Target = 3, Variables = [new(C(sheet, "A1"), Maximum: 5)] };
        var result = WorkbookSolver.Solve(Book(sheet), model);
        Assert.Equal(Status.NoSolution, result.Status);
        Assert.Null(result.Objective);
        Assert.False(result.CanApply);
        var root = Sheet("=A1*A1");
        var solution = WorkbookSolver.Solve(Book(root), Model(root) with { Direction = Direction.Target, Target = 2 });
        Assert.Equal(Status.TargetReached, solution.Status);
        Assert.InRange(Math.Abs(solution.Objective!.Value - 2), 0, 1e-7);
        Assert.False(solution.ProvenOptimal);
    }

    [Fact]
    public void InvalidInputsVolatilityAndValidationDoNotProduceAnEdit()
    {
        var sheet = Sheet("=A1+B1", ("A1", "1"), ("B1", "2"));
        var model = Model(sheet) with { Variables = [new(C(sheet, "A1"), Maximum: 8)] };
        var book = Book(sheet);
        Assert.Equal(Status.InvalidModel, WorkbookSolver.Solve(book, model with { Variables = [.. model.Variables, .. model.Variables] }).Status);
        Assert.Equal(Status.InvalidModel, WorkbookSolver.Solve(book, model with { Options = new(Tolerance: double.NaN) }).Status);
        Assert.Equal(Status.InvalidModel, WorkbookSolver.Solve(book, model with { Options = new(TimeLimit: TimeSpan.Zero) }).Status);
        Assert.Equal(Status.InvalidModel, WorkbookSolver.Solve(Book(sheet with { Protection = new() }), model).Status);
        Assert.Equal(Status.InvalidModel, WorkbookSolver.Solve(book, model with { Variables = [new(C(sheet, "C1"))] }).Status);
        Assert.Equal(Status.InvalidModel, WorkbookSolver.Solve(book, model with
            { Constraints = [new(C(sheet, "B1"), Relation.Equal, 1, C(sheet, "A1"))] }).Status);
        Assert.Equal(Status.Unsupported, WorkbookSolver.Solve(Book(sheet with
            { Cells = sheet.Cells.SetItem(A("C1"), new("=A1+RAND()")) }), model).Status);
        var rule = new WorksheetValidation(Guid.NewGuid(), new(A("A1"), A("A1")), WorksheetValidationKind.Whole, First: 0, Second: 3);
        var rejected = WorkbookSolver.Solve(Book(sheet with { Validations = [rule] }), model);
        Assert.Equal(Status.InputRejected, rejected.Status);
        Assert.False(rejected.CanApply);
        Assert.Empty(rejected.Assignments);
    }

    [Fact]
    public async Task MultiSheetWritesArePreviewedVerifiedAtomicAndUndoable()
    {
        var input = Worksheet.Create("Inputs") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(A("A1"), new("1", Style: new(Bold: true))) };
        var report = Sheet("=Inputs!A1*2+B1", ("D1", "=Inputs!A1+B1"));
        var model = Model(report, new WorkbookSolverConstraint(C(report, "D1"), Relation.LessOrEqual, 10)) with
            { Variables = [new(C(input, "A1"), Domain.Integer, Maximum: 4), new(C(report, "B1"))] };
        await using var session = ExcelSdk.FromDocument(Book(input, report));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExcelSdk.PreviewSolverAsync(session, model, cancellationToken: cancellation.Token));
        var cancelled = await ExcelSdk.PreviewSolverAsync(session, model);
        Assert.True(cancelled.Cancel());
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplySolver(session, cancelled));
        var preview = await ExcelSdk.PreviewSolverAsync(session, model);
        Assert.True(preview.CanApply);
        Assert.Equal(14, preview.Result.Objective);
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.False(session.Undo());
        Assert.True(ExcelSdk.ApplySolver(session, preview).Changed);
        Assert.Equal(1, session.GetSnapshot().Revision);
        var edited = ExcelSdk.GetDocument(session);
        Assert.True(edited.Sheets[0].Cells[A("A1")].Style!.Bold);
        Assert.Equal(14, new WorkbookCalculation(edited).Value(report.Id, A("C1")).Number);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplySolver(session, preview));
        Assert.True(session.Undo());
        Assert.False(session.Undo());
        Assert.Equal("1", ExcelSdk.GetDocument(session).Sheets[0].Cells[A("A1")].Input);
        Assert.False(ExcelSdk.GetDocument(session).Sheets[1].Cells.ContainsKey(A("B1")));
        Assert.True(session.Redo());
    }

    [Fact]
    public async Task ReportIsStaticUniquelyNamedAndUndoableTogetherWithTheDecisionCells()
    {
        var sheet = Sheet("=A1+B1", ("A1", "1"), ("B1", "2")) with { Name = "Line O'Brien" };
        var book = Book(sheet, Worksheet.Create("求解报告1"));
        var model = Model(sheet, new WorkbookSolverConstraint(C(sheet, "A1"), Relation.LessOrEqual, 8)) with
        {
            Variables = [new(C(sheet, "A1"), Domain.Integer), new(C(sheet, "B1"), Maximum: 3)],
            Options = new(IncludeReport: true)
        };
        await using var session = ExcelSdk.FromDocument(book);
        var preview = await ExcelSdk.PreviewSolverAsync(session, model);
        Assert.True(preview.CanApply, preview.Result.Message);
        var report = Assert.IsType<Worksheet>(preview.Result.Report);
        Assert.Equal("求解报告2", report.Name);
        Assert.Equal("'Line O''Brien'!C1", report.Cells[A("A6")].Input);
        Assert.Equal("11", report.Cells[A("D6")].Input);
        Assert.Equal("11", report.Cells[A("F6")].Input);
        Assert.Equal("8", report.Cells[A("D9")].Input);
        Assert.DoesNotContain(report.Cells.Values, cell => cell.IsFormula);
        Assert.Equal(2, ExcelSdk.GetDocument(session).Sheets.Length);
        ExcelSdk.ApplySolver(session, preview);
        Assert.Equal(report.Id, ExcelSdk.GetDocument(session).Sheets[2].Id);
        Assert.True(session.Undo());
        Assert.Equal(2, ExcelSdk.GetDocument(session).Sheets.Length);
        Assert.Equal("1", ExcelSdk.GetDocument(session).Sheets[0].Cells[A("A1")].Input);
        Assert.False(session.Undo());
        var rejected = WorkbookSolver.Solve(book with { Protection = new() }, model);
        Assert.Equal(Status.InputRejected, rejected.Status);
        Assert.False(rejected.CanApply);
        Assert.Null(rejected.Report);
    }

    [Fact]
    public void ReportInsertionCannotChangeAnObjectiveThatReadsAPreviouslyMissingSheet()
    {
        var sheet = Sheet("=A1+IFERROR('求解报告1'!D6,0)", ("A1", "0"));
        var model = Model(sheet) with { Variables = [new(C(sheet, "A1"), Maximum: 4)] };
        Assert.Equal(4, WorkbookSolver.Solve(Book(sheet), model).Objective);
        var rejected = WorkbookSolver.Solve(Book(sheet), model with { Options = new(IncludeReport: true) });
        Assert.Equal(Status.InputRejected, rejected.Status);
        Assert.False(rejected.CanApply);
        Assert.Null(rejected.Report);
    }

    [Fact]
    public async Task ManualModeUsesFreshValuesForThePreviewWithoutUpdatingCachedResults()
    {
        var sheet = Sheet("=A1*B1", ("A1", "1"), ("B1", "2"));
        await using var session = ExcelSdk.FromDocument(Book(sheet));
        await ExcelSdk.SetCalculationModeAsync(session, WorkbookCalculationMode.Manual);
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("B1"), new("5")))]));
        var model = Model(sheet) with { Variables = [new(C(sheet, "A1"), Maximum: 3)] };
        var preview = await ExcelSdk.PreviewSolverAsync(session, model);
        Assert.Equal(5, preview.Result.InitialObjective.Number);
        Assert.Equal(15, preview.Result.Objective);
        Assert.Equal(2, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet.Id, A("C1")).Number);
        ExcelSdk.ApplySolver(session, preview);
        Assert.Equal(WorkbookCalculationMode.Manual, ExcelSdk.GetDocument(session).CalculationMode);
        await ExcelSdk.RecalculateAsync(session, sheet.Id);
        Assert.Equal(15, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet.Id, A("C1")).Number);
    }

    [Fact]
    public void BoundedWorkNeverTurnsAnInterruptedTrialIntoAnOptimum()
    {
        var sheet = Sheet("=(A1-3)^2+(B1-4)^2", ("A1", "0"), ("B1", "0"));
        var model = Model(sheet) with { Direction = Direction.Minimize };
        var early = WorkbookSolver.Solve(Book(sheet), model with { Options = new(TimeLimit: TimeSpan.FromTicks(1)) });
        Assert.Equal(Status.LimitReached, early.Status);
        Assert.False(early.CanApply);
        var limited = WorkbookSolver.Solve(Book(sheet), model with { Options = new(MaximumEvaluations: 6) });
        Assert.Equal(Status.LimitReached, limited.Status);
        Assert.False(limited.ProvenOptimal);
        Assert.InRange(limited.Evaluations, 1, 6);
        Assert.Null(limited.BestBound);
        Assert.True(limited.CanApply);
    }

    [Fact]
    public async Task RevisionAndSessionConflictsCannotOverwriteNewEdits()
    {
        var sheet = Sheet("=A1*2");
        var book = Book(sheet);
        var model = Model(sheet) with { Variables = [new(C(sheet, "A1"), Maximum: 5)] };
        await using var session = ExcelSdk.FromDocument(book);
        await using var other = ExcelSdk.FromDocument(book);
        var preview = await ExcelSdk.PreviewSolverAsync(session, model);
        Assert.Throws<ArgumentException>(() => ExcelSdk.ApplySolver(other, preview));
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "test",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("A1"), new("2")))]));
        Assert.False(preview.CanApply);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplySolver(session, preview)).Diagnostic.Code);
        Assert.Equal("2", ExcelSdk.GetDocument(session).Sheets[0].Cells[A("A1")].Input);
    }
}
