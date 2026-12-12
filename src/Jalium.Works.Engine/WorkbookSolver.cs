using System.Collections.Immutable;
using System.Diagnostics;

namespace Jalium.Works.Engine;

public enum WorkbookSolverObjective { Maximize, Minimize, Target }
public enum WorkbookSolverDomain { Continuous, Integer, Binary }
public enum WorkbookSolverRelation { LessOrEqual, Equal, GreaterOrEqual }
public enum WorkbookSolverStrategy { Automatic, Linear, LocalSearch }
public enum WorkbookSolverStatus
{
    Optimal, TargetReached, Feasible, Infeasible, Unbounded, NoSolution, LimitReached,
    InvalidModel, Unsupported, CalculationError, InputRejected
}

public sealed record WorkbookSolverVariable(WorksheetFormulaCell Cell, WorkbookSolverDomain Domain = WorkbookSolverDomain.Continuous,
    double? Minimum = 0, double? Maximum = null);

/// <summary>Compare a cell to a constant or to another live cell. Exactly one right operand must be set.</summary>
public sealed record WorkbookSolverConstraint(WorksheetFormulaCell Left, WorkbookSolverRelation Relation,
    double? Constant = null, WorksheetFormulaCell? Right = null);

public sealed record WorkbookSolverOptions(WorkbookSolverStrategy Strategy = WorkbookSolverStrategy.Automatic,
    double Tolerance = 1e-7, TimeSpan? TimeLimit = null, int MaximumNodes = 512, int MaximumEvaluations = 4096,
    bool IncludeReport = false);

public sealed record WorkbookSolverRequest(WorksheetFormulaCell Objective, WorkbookSolverObjective Direction,
    ImmutableArray<WorkbookSolverVariable> Variables, ImmutableArray<WorkbookSolverConstraint> Constraints,
    double? Target = null, WorkbookSolverOptions? Options = null);

public sealed record WorkbookSolverAssignment(WorksheetFormulaCell Cell, FormulaValue Original, double Value);
public sealed record WorkbookSolverCheck(WorkbookSolverConstraint Constraint, double Left, double Right, double Violation);

/// <summary>BestBound is an upper bound for maximization and a lower bound for minimization, in worksheet units.</summary>
public sealed record WorkbookSolverResult(WorkbookSolverStatus Status, WorkbookSolverStrategy Strategy, string Message,
    FormulaValue InitialObjective, double? Objective, double? BestBound, ImmutableArray<WorkbookSolverAssignment> Assignments,
    ImmutableArray<WorkbookSolverCheck> Checks, int Nodes, int Pivots, int Evaluations, TimeSpan Elapsed)
{
    internal DocumentEdit? Change { get; init; }
    public Worksheet? Report { get; internal init; }
    public bool CanApply => Change is not null;
    public bool ProvenOptimal => Status == WorkbookSolverStatus.Optimal;
}

/// <summary>Solves against an immutable snapshot. Only a replay through the ordinary workbook edit rules can produce a change.</summary>
public static partial class WorkbookSolver
{
    public const int MaximumVariables = 32;
    public const int MaximumConstraints = 128;

    public static WorkbookSolverResult Solve(WorkbookDocument workbook, WorkbookSolverRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var options = request.Options ?? new();
        var limit = options.TimeLimit ?? TimeSpan.FromSeconds(10);
        if (!Enum.IsDefined(options.Strategy) || !Enum.IsDefined(request.Direction) ||
            (request.Direction == WorkbookSolverObjective.Target) != request.Target.HasValue ||
            request.Target is { } target && !double.IsFinite(target) ||
            !double.IsFinite(options.Tolerance) || options.Tolerance is < 1e-10 or > .01 ||
            limit <= TimeSpan.Zero || limit > TimeSpan.FromMinutes(1) ||
            options.MaximumNodes is < 1 or > 4096 || options.MaximumEvaluations is < 4 or > 50_000 ||
            request.Variables.IsDefaultOrEmpty || request.Variables.Length > MaximumVariables ||
            request.Constraints.IsDefault || request.Constraints.Length > MaximumConstraints)
            return new(WorkbookSolverStatus.InvalidModel, options.Strategy, "请检查目标、变量数量、约束数量、容差和求解预算。",
                default, null, null, [], [], 0, 0, 0, TimeSpan.Zero);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        var search = new Search(workbook, request, options, deadline.Token);
        try
        {
            var solution = search.Run();
            cancellationToken.ThrowIfCancellationRequested();
            return options.IncludeReport && solution.Objective is not null ? search.WithReport(solution) : solution;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return search.Stop("已达到求解时间上限。");
        }
        catch (StopSearch error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return error.Status == WorkbookSolverStatus.LimitReached ? search.Stop(error.Message) :
                search.Finish(error.Status, error.Message, discard: true);
        }
    }

    internal sealed class StopSearch(WorkbookSolverStatus status, string message) : Exception(message)
    {
        internal WorkbookSolverStatus Status { get; } = status;
    }

    private sealed record Candidate(double[] Inputs, double Objective, ImmutableArray<WorkbookSolverCheck> Checks,
        double Violation, double Loss);

    private sealed partial class Search
    {
        private readonly WorkbookDocument _book;
        private readonly WorkbookSolverRequest _request;
        private readonly WorkbookSolverOptions _options;
        private readonly CancellationToken _token;
        private readonly Stopwatch _time = Stopwatch.StartNew();
        private readonly WorkbookCalculation _calculation;
        private readonly Dictionary<Guid, int> _sheets;
        private readonly Dictionary<WorksheetFormulaCell, int> _variables = [];
        private readonly double[] _lower, _upper;
        private readonly FormulaValue[] _start;
        private readonly CellStyle?[] _styles;
        private WorkbookSolverStrategy _strategy;
        private FormulaValue _initial;
        private Candidate? _verified;
        private DocumentEdit? _edit;
        private double? _bound;
        private int _nodes, _pivots, _evaluations;
        private int Count => _request.Variables.Length;
        private bool IsInteger(int index) => _request.Variables[index].Domain != WorkbookSolverDomain.Continuous;
        private bool IsTarget => _request.Direction == WorkbookSolverObjective.Target;
        private bool Minimize => _request.Direction == WorkbookSolverObjective.Minimize;
        private double Tolerance => _options.Tolerance;
        private int VerificationBudget => _options.IncludeReport ? 2 : 1;

        internal Search(WorkbookDocument book, WorkbookSolverRequest request, WorkbookSolverOptions options, CancellationToken token)
        {
            _book = book;
            _request = request;
            _options = options;
            _strategy = options.Strategy;
            _token = token;
            _calculation = new(book, TimeProvider.System, token, TimeProvider.System.GetLocalNow().DateTime);
            _sheets = book.Sheets.Select((sheet, index) => (sheet.Id, index)).ToDictionary(item => item.Id, item => item.index);
            _lower = new double[Count];
            _upper = new double[Count];
            _styles = new CellStyle?[Count];
            _start = new FormulaValue[Count];
        }

        internal WorkbookSolverResult Run()
        {
            CheckTime();
            Validate();
            _token.ThrowIfCancellationRequested();
            _initial = _calculation.SolverScenario(_book, _token).ReadSolverValue(_request.Objective);
            if (_strategy != WorkbookSolverStrategy.LocalSearch)
            {
                var model = _calculation.ReadLinearModel(_request, _variables, _token);
                if (model is not null)
                {
                    _strategy = WorkbookSolverStrategy.Linear;
                    return SolveLinear(model);
                }
                if (_strategy == WorkbookSolverStrategy.Linear)
                    return Finish(WorkbookSolverStatus.Unsupported, "无法将所有公式解析为线性模型。请选择自动或局部搜索。");
            }
            _strategy = WorkbookSolverStrategy.LocalSearch;
            return SolveLocal();
        }

        private void Validate()
        {
            if (_book.PrecisionAsDisplayed)
                throw new StopSearch(WorkbookSolverStatus.Unsupported, "启用以显示精度计算时，输入可能被舍入，暂不支持规划求解。");
            var objective = Sheet(_request.Objective);
            if (objective.Cells.GetValueOrDefault(_request.Objective.Address) is not { IsFormula: true })
                throw Invalid("目标格必须包含公式。");
            for (int i = 0; i < Count; i++)
            {
                _token.ThrowIfCancellationRequested();
                var variable = _request.Variables[i];
                if (variable is null || !Enum.IsDefined(variable.Domain) || !_variables.TryAdd(variable.Cell, i) ||
                    variable.Minimum is { } min && !double.IsFinite(min) || variable.Maximum is { } max && !double.IsFinite(max))
                    throw Invalid("可变格重复或变量类型、边界无效。");
                var sheet = Sheet(variable.Cell);
                var address = variable.Cell.Address;
                var cell = sheet.Cells.GetValueOrDefault(address);
                _styles[i] = cell?.Style;
                _start[i] = cell is null || cell.Input.Length == 0 ? FormulaValue.Blank : FormulaValue.FromCell(cell);
                if (cell?.IsFormula == true || _start[i].Kind is not (FormulaValueKind.Blank or FormulaValueKind.Number) ||
                    !WorksheetProtectionPolicy.CanWriteCell(sheet, address) || sheet.MergeAt(address) is not null ||
                    sheet.PivotAt(address) is not null || sheet.ArrayFormulaAt(address) is not null || sheet.DataTableAt(address) is not null ||
                    sheet.Tables.Any(t => t.Range.Contains(address) && (address.Row == t.Range.Top || t.HasTotalsRow && address.Row == t.Range.Bottom)) ||
                    _calculation.IsSpillDestination(sheet.Id, address))
                    throw Invalid($"{sheet.Name}!{address} 必须是可直接编辑的普通数字或空白格。");
                double lo = variable.Minimum ?? double.NegativeInfinity, hi = variable.Maximum ?? double.PositiveInfinity;
                if (lo > hi) throw Invalid($"{address} 的下限大于上限。");
                if (variable.Domain == WorkbookSolverDomain.Binary) { lo = Math.Max(0, lo); hi = Math.Min(1, hi); }
                _lower[i] = IsInteger(i) ? Math.Ceiling(lo) : lo;
                _upper[i] = IsInteger(i) ? Math.Floor(hi) : hi;
                if (_lower[i] > _upper[i]) throw new StopSearch(WorkbookSolverStatus.Infeasible, $"{address} 的范围内没有满足条件的整数。");
            }
            foreach (var constraint in _request.Constraints)
            {
                if (constraint is null || !Enum.IsDefined(constraint.Relation) || constraint.Constant.HasValue == constraint.Right.HasValue ||
                    constraint.Constant is { } value && !double.IsFinite(value))
                    throw Invalid("每个约束的右侧都需要一个数字或一个单元格。");
                Sheet(constraint.Left);
                if (constraint.Right is { } right) Sheet(right);
            }
        }

        private static StopSearch Invalid(string message) => new(WorkbookSolverStatus.InvalidModel, message);

        private void CheckTime()
        {
            _token.ThrowIfCancellationRequested();
            if (_time.Elapsed >= (_options.TimeLimit ?? TimeSpan.FromSeconds(10)))
                throw new StopSearch(WorkbookSolverStatus.LimitReached, "已达到求解时间上限。");
        }

        private Worksheet Sheet(WorksheetFormulaCell key)
        {
            if (!key.Address.IsValid || !_sheets.TryGetValue(key.SheetId, out int index) ||
                _book.Sheets[index] is not { IsVisible: true, IsChartSheet: false } sheet)
                throw Invalid("请选择可见工作表中的有效单元格。");
            return sheet;
        }

        private SetCells[] Writes(double[] values) => [.. _variables.GroupBy(item => item.Key.SheetId).Select(group =>
            new SetCells(group.Key, group.ToImmutableDictionary(item => item.Key.Address,
                item => (Cell?)WorkbookGoalSeek.CreateInput(values[item.Value], _styles[item.Value]))))];

        private Candidate? Evaluate(double[] inputs, WorkbookDocument? validated = null)
        {
            CheckTime();
            if (_evaluations >= _options.MaximumEvaluations)
                throw new StopSearch(WorkbookSolverStatus.LimitReached, "已达到公式计算上限。");
            _evaluations++;
            var scenario = validated ?? _book;
            if (validated is null)
            {
                var sheets = _book.Sheets.ToBuilder();
                foreach (var change in Writes(inputs))
                {
                    int index = _sheets[change.SheetId];
                    var sheet = sheets[index];
                    var cells = sheet.Cells.ToBuilder();
                    foreach (var (key, cell) in change.Values) cells[key] = cell!;
                    sheets[index] = sheet with { Cells = cells.ToImmutable() };
                }
                scenario = _book with { Sheets = sheets.MoveToImmutable() };
            }
            var calc = _calculation.SolverScenario(scenario, _token);
            double? Read(WorksheetFormulaCell reference)
            {
                var value = calc.ReadSolverValue(reference);
                return value.Kind == FormulaValueKind.Number ? value.Number : null;
            }
            if (Read(_request.Objective) is not { } objective) return null;
            double loss = IsTarget ? Math.Abs(objective - _request.Target!.Value) : Minimize ? objective : -objective;
            double violation = IsTarget ? Math.Max(0, loss - Tolerance) : 0;
            var checks = ImmutableArray.CreateBuilder<WorkbookSolverCheck>(_request.Constraints.Length);
            foreach (var rule in _request.Constraints)
            {
                if (Read(rule.Left) is not { } left || (rule.Right is { } other ? Read(other) : rule.Constant) is not { } right)
                    return null;
                double excess = rule.Relation switch
                {
                    WorkbookSolverRelation.LessOrEqual => Math.Max(0, left - right),
                    WorkbookSolverRelation.GreaterOrEqual => Math.Max(0, right - left),
                    _ => Math.Abs(left - right)
                };
                checks.Add(new(rule, left, right, excess));
                violation += Math.Max(0, excess - Tolerance);
            }
            return double.IsFinite(violation) && double.IsFinite(loss)
                ? new(inputs, objective, checks.MoveToImmutable(), violation, loss) : null;
        }

        // The preview contains the same atomic edit that the host will submit. Validate all sheets together.
        private void Verify(double[] inputs, double? predicted = null)
        {
            for (int i = 0; i < Count; i++)
                if (!double.IsFinite(inputs[i]) || inputs[i] < _lower[i] || inputs[i] > _upper[i] ||
                    IsInteger(i) && (inputs[i] != Math.Truncate(inputs[i]) || Math.Abs(inputs[i]) > 9_007_199_254_740_991))
                    throw new StopSearch(WorkbookSolverStatus.CalculationError, "候选值无法精确表示或超出变量边界。");
            var changes = Writes(inputs);
            DocumentEdit edit = changes.Length == 1 ? changes[0] : new SetWorkbookCells([.. changes]);
            WorkbookDocument workbook;
            try { workbook = (WorkbookDocument)edit.ApplyChecked(_book); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
            {
                throw new StopSearch(WorkbookSolverStatus.InputRejected, error.Message);
            }
            var candidate = Evaluate(inputs, workbook);
            if (candidate is not { Violation: 0 } || predicted is { } expected && Math.Abs(candidate.Objective - expected) > Tolerance)
                throw new StopSearch(WorkbookSolverStatus.CalculationError, "候选值未通过工作簿重算校验，无法确认目标和约束。");
            CheckTime();
            _verified = candidate;
            _edit = _start.Select((value, i) => value.Kind != FormulaValueKind.Number || value.Number != inputs[i]).Any(changed => changed)
                ? edit : null;
        }

        internal WorkbookSolverResult Stop(string reason) => Finish(WorkbookSolverStatus.LimitReached,
            reason + (_verified is null ? "尚未确认可行解。" : "已保留复核通过的可行解，尚未证明最优。"));

        internal WorkbookSolverResult Finish(WorkbookSolverStatus status, string message, bool discard = false)
        {
            var solution = discard ? null : _verified;
            return new(status, _strategy, message, _initial, solution?.Objective, discard ? null : _bound,
                solution is null ? [] : [.. _request.Variables.Select((v, i) => new WorkbookSolverAssignment(v.Cell, _start[i], solution.Inputs[i]))],
                solution?.Checks ?? [], _nodes, _pivots, _evaluations, _time.Elapsed) { Change = discard || _options.IncludeReport ? null : _edit };
        }
    }
}

public sealed partial class WorkbookCalculation
{
    internal WorkbookCalculation SolverScenario(WorkbookDocument scenario, CancellationToken token) =>
        new(scenario, _timeProvider, token, _evaluationTime)
        {
            _goalSeekObservation = new(default, token),
            _scenarioSpillCandidates = Candidates(SourceWorkbook)
        };

    internal FormulaValue ReadSolverValue(WorksheetFormulaCell reference)
    {
        var value = Value(reference.SheetId, reference.Address);
        if (_goalSeekObservation?.UsesClock == true)
            throw new WorkbookSolver.StopSearch(WorkbookSolverStatus.Unsupported, "目标或约束依赖时间或随机值，无法稳定复现。");
        if (value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" })
            throw new WorkbookSolver.StopSearch(WorkbookSolverStatus.LimitReached, "公式超出计算预算。");
        return value;
    }
}
