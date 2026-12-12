using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>Replaceable model editor and solution report for ExcelEditor.</summary>
public sealed class WorkbookSolverPane : Control
{
    static WorkbookSolverPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorkbookSolverPane),
        new FrameworkPropertyMetadata(typeof(WorkbookSolverPane)));
}

public partial class ExcelEditor
{
    private sealed record SolverRow(string Label, string Before, string After);

    private sealed class SolverRule : Bindable
    {
        private readonly Action _changed;
        private string _left = "", _right = "";
        private int _kind;

        internal SolverRule(Action changed, Action<SolverRule> remove)
        {
            _changed = changed;
            Remove = new(() => remove(this));
        }

        public WorksCommand Remove { get; }
        public string Left { get => _left; set { if (Set(ref _left, value)) _changed(); } }
        public string Right { get => _right; set { if (Set(ref _right, value)) _changed(); } }
        public int Kind
        {
            get => _kind;
            set
            {
                if (value is < 0 or > 4 || !Set(ref _kind, value)) return;
                Notify(nameof(OperandVisibility));
                Notify(nameof(DomainVisibility));
                _changed();
            }
        }
        public Visibility OperandVisibility => UiState.Visible(Kind < 3);
        public Visibility DomainVisibility => UiState.Visible(Kind >= 3);
    }

    private sealed class SolverTools : Bindable, IDisposable
    {
        private readonly ExcelEditor _owner;
        private readonly Action _preparePane;
        private readonly LatestUiRequest _requests = new();
        private ImmutableArray<SolverRule> _rules = [];
        private WorkbookSolverResult? _result;
        private long? _revision;
        private Guid _sheet;
        private bool _open, _options, _includeReport, _positive = true;
        private int _direction, _domain, _strategy;
        private string _objective = "", _inputs = "", _target = "", _tolerance = "1E-7", _seconds = "10", _status = "";

        internal SolverTools(ExcelEditor owner, Action preparePane)
        {
            _owner = owner;
            _preparePane = preparePane;
            Toggle = new(TogglePane, () => owner.ActiveSheet is { IsChartSheet: false });
            UseObjective = new(() => { if (owner._grid is { } grid) Objective = grid.Anchor.ToString(); });
            UseInputs = new(() => { if (owner._grid is { } grid) Inputs = string.Join(", ", grid.SelectionSet.Areas); });
            ChooseDirection = new(value =>
            {
                int direction = value switch { "Min" => 1, "Target" => 2, _ => 0 };
                if (_direction == direction) return;
                _direction = direction;
                NotifyDirection();
                Invalidate();
            });
            AddRule = new(() => { Rules = [.. Rules, NewRule()]; Invalidate(); },
                () => Rules.Length < WorkbookSolver.MaximumConstraints);
            Options = new(() =>
            {
                _options = !_options;
                Notify(nameof(OptionsVisibility));
                Notify(nameof(OptionsLabel));
            });
            Run = new(() => _ = RunAsync(), () => IsOpen && _revision is null && owner.Session is not null);
            Back = new(() => Reset("已保留当前设置，工作表没有更改。"));
            Accept = new(Apply, () => _result?.CanApply == true && owner.CanEdit && !owner.HasSheetGroup);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand UseObjective { get; }
        public WorksCommand UseInputs { get; }
        public WorksCommand ChooseDirection { get; }
        public WorksCommand AddRule { get; }
        public WorksCommand Options { get; }
        public WorksCommand Run { get; }
        public WorksCommand Back { get; }
        public WorksCommand Accept { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility ModelVisibility => UiState.Visible(_revision is null);
        public Visibility StopVisibility => UiState.Visible(_revision is not null && _result is null);
        public Visibility ReportVisibility => UiState.Visible(_result is not null);
        public Visibility ValuesVisibility => UiState.Visible(_result?.Objective is not null);
        public Visibility ChecksVisibility => UiState.Visible(_result is { Checks.IsEmpty: false });
        public Visibility BoundVisibility => UiState.Visible(_result?.BestBound is not null);
        public Visibility OptionsVisibility => UiState.Visible(_options);
        public string OptionsLabel => _options ? "收起求解选项  −" : "求解选项  ＋";
        public bool Maximize => _direction == 0;
        public bool Minimize => _direction == 1;
        public bool MatchTarget => _direction == 2;
        public Visibility TargetVisibility => UiState.Visible(MatchTarget);
        public string Objective { get => _objective; set { if (Set(ref _objective, value)) Invalidate(); } }
        public string Inputs { get => _inputs; set { if (Set(ref _inputs, value)) Invalidate(); } }
        public string Target { get => _target; set { if (Set(ref _target, value)) Invalidate(); } }
        public string Tolerance { get => _tolerance; set { if (Set(ref _tolerance, value)) Invalidate(); } }
        public string Seconds { get => _seconds; set { if (Set(ref _seconds, value)) Invalidate(); } }
        public bool Nonnegative { get => _positive; set { if (Set(ref _positive, value)) Invalidate(); } }
        public bool IncludeReport { get => _includeReport; set { if (Set(ref _includeReport, value)) Invalidate(); } }
        public int Domain { get => _domain; set { if (value is >= 0 and <= 2 && Set(ref _domain, value)) Invalidate(); } }
        public int Strategy { get => _strategy; set { if (value is >= 0 and <= 2 && Set(ref _strategy, value)) Invalidate(); } }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public ImmutableArray<SolverRule> Rules { get => _rules; private set { if (Set(ref _rules, value)) AddRule.Requery(); } }
        public string ResultLabel => _result?.Status switch
        {
            WorkbookSolverStatus.Optimal => "最优解",
            WorkbookSolverStatus.TargetReached => "已达到目标",
            WorkbookSolverStatus.Feasible => "可行解",
            WorkbookSolverStatus.LimitReached when _result.Objective is not null => "可行解 · 已达上限",
            WorkbookSolverStatus.Infeasible => "约束无解",
            WorkbookSolverStatus.Unbounded => "目标无界",
            _ => "未能确认结果"
        };
        public string ResultAddress => Objective + "  ·  " + (Maximize ? "最大值" : Minimize ? "最小值" : "目标 " + Target);
        public string ResultValue => Number(_result?.Objective);
        public string InitialValue => _result?.InitialObjective.Display() ?? "";
        public string Bound => (Minimize ? "下界  " : "上界  ") + Number(_result?.BestBound);
        public string Method => _result?.Strategy switch
        {
            WorkbookSolverStrategy.Linear when _result.Nodes > 1 => "分支定界",
            WorkbookSolverStrategy.Linear => "线性规划",
            WorkbookSolverStrategy.LocalSearch => "局部搜索",
            _ => "自动选择"
        };
        public string Statistics => _result is not { } r ? "" : r.Strategy == WorkbookSolverStrategy.Linear
            ? $"{r.Nodes:N0} 个节点  ·  {r.Pivots:N0} 次迭代  ·  {r.Elapsed.TotalSeconds:0.00} 秒"
            : $"{r.Evaluations:N0} 次计算  ·  {r.Elapsed.TotalSeconds:0.00} 秒";
        public ImmutableArray<SolverRow> Values => _result is null ? [] : [.. _result.Assignments.Select(a =>
            new SolverRow(a.Cell.Address.ToString(), a.Original.Kind == FormulaValueKind.Blank ? "空白" : a.Original.Display(), Number(a.Value)))];
        public ImmutableArray<SolverRow> Checks => _result is null ? [] : [.. _result.Checks.Select(c =>
            new SolverRow(c.Constraint.Left.Address.ToString(), Number(c.Left),
                (c.Constraint.Relation switch { WorkbookSolverRelation.LessOrEqual => "≤ ", WorkbookSolverRelation.GreaterOrEqual => "≥ ", _ => "= " }) +
                Number(c.Right)))];
        private static string Number(double? value) => value?.ToString("G12", CultureInfo.CurrentCulture) ?? "";

        private void TogglePane()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (_owner.ActiveSheet is not { IsChartSheet: false } sheet || _owner._grid is not { } grid || !_owner.TryCommitPendingInput()) return;
            _preparePane();
            _sheet = sheet.Id;
            Objective = grid.Anchor.ToString();
            Inputs = Target = "";
            Domain = Strategy = _direction = 0;
            Nonnegative = true;
            IncludeReport = false;
            Rules = [NewRule()];
            NotifyDirection();
            IsOpen = true;
            Reset();
        }

        private void NotifyDirection()
        {
            Notify(nameof(Maximize)); Notify(nameof(Minimize)); Notify(nameof(MatchTarget)); Notify(nameof(TargetVisibility));
        }

        private SolverRule NewRule() => new(Invalidate, rule =>
        {
            Rules = Rules.Remove(rule);
            Invalidate();
        });

        private WorkbookSolverRequest Request()
        {
            if (!CellAddress.TryParse(Objective, out var objective)) throw new ArgumentException("请填写目标公式格，例如 F2。");
            double? target = null;
            if (MatchTarget)
            {
                if (!GoalSeekTools.TryNumber(Target, out double desired)) throw new ArgumentException("请输入目标值，例如 125 或 15%。");
                target = desired;
            }
            if (!GoalSeekTools.TryNumber(Tolerance, out double tolerance) || tolerance is < 1e-10 or > .01)
                throw new ArgumentException("容差须介于 1E-10 到 0.01 之间。");
            if (!GoalSeekTools.TryNumber(Seconds, out double seconds) || seconds is < .01 or > 60)
                throw new ArgumentException("时间上限须介于 0.01 到 60 秒之间。");
            var domains = new Dictionary<CellAddress, WorkbookSolverDomain>();
            if (!WorksheetPrintSettings.TryParseAreas(Inputs, out var areas) || areas.IsEmpty ||
                areas.Sum(a => a.Count) > WorkbookSolver.MaximumVariables)
                throw new ArgumentException($"请填写 1 至 {WorkbookSolver.MaximumVariables} 个可变格，例如 B2:D2, F2。");
            foreach (var range in areas)
            foreach (var cell in Addresses(range))
                if (!domains.TryAdd(cell, (WorkbookSolverDomain)Domain)) throw new ArgumentException($"{cell} 在可变格中重复。");

            var constraints = ImmutableArray.CreateBuilder<WorkbookSolverConstraint>();
            var typed = new HashSet<CellAddress>();
            for (int index = 0; index < Rules.Length; index++)
            {
                var row = Rules[index];
                if (row.Kind < 3 && string.IsNullOrWhiteSpace(row.Left) && string.IsNullOrWhiteSpace(row.Right)) continue;
                if (!WorksheetPrintSettings.TryParseArea(row.Left, out var left) || left.Count > WorkbookSolver.MaximumConstraints)
                    throw new ArgumentException($"第 {index + 1} 条约束的左侧需要单元格或区域。");
                if (row.Kind >= 3)
                {
                    foreach (var key in Addresses(left))
                    {
                        if (!domains.ContainsKey(key) || !typed.Add(key))
                            throw new ArgumentException($"{key} 必须是可变格且只能单独指定一次类型。");
                        domains[key] = row.Kind == 3 ? WorkbookSolverDomain.Integer : WorkbookSolverDomain.Binary;
                    }
                    continue;
                }
                if (constraints.Count + left.Count > WorkbookSolver.MaximumConstraints)
                    throw new ArgumentException($"展开后最多支持 {WorkbookSolver.MaximumConstraints} 条约束。");
                bool scalar = GoalSeekTools.TryNumber(row.Right, out double constant);
                CellRange right = default;
                if (!scalar && (!WorksheetPrintSettings.TryParseArea(row.Right, out right) || right.Count != 1 &&
                    (left.Bottom - left.Top != right.Bottom - right.Top || left.Right - left.Left != right.Right - right.Left)))
                    throw new ArgumentException($"第 {index + 1} 条约束右侧需要数值、单元格或同等大小的区域。");
                foreach (var key in Addresses(left))
                {
                    var offset = right.Count == 1 ? right.Start : new CellAddress(
                        right.Top + key.Row - left.Top, right.Left + key.Column - left.Left);
                    constraints.Add(new(new(_sheet, key), (WorkbookSolverRelation)row.Kind,
                        scalar ? constant : null, scalar ? null : new WorksheetFormulaCell(_sheet, offset)));
                }
            }
            return new(new(_sheet, objective), (WorkbookSolverObjective)_direction,
                [.. domains.Select(pair => new WorkbookSolverVariable(new(_sheet, pair.Key), pair.Value, Nonnegative ? 0 : null))],
                constraints.ToImmutable(), target, new((WorkbookSolverStrategy)Strategy, tolerance, TimeSpan.FromSeconds(seconds),
                    IncludeReport: IncludeReport));

            static IEnumerable<CellAddress> Addresses(CellRange area)
            {
                for (int row = area.Top; row <= area.Bottom; row++)
                for (int col = area.Left; col <= area.Right; col++) yield return new(row, col);
            }
        }

        private async Task RunAsync()
        {
            if (!_owner.TryCommitPendingInput() || _owner.Session?.Snapshot is not { Document: WorkbookDocument book } snapshot ||
                _owner.ActiveSheet?.Id != _sheet) return;
            WorkbookSolverRequest request;
            try { request = Request(); }
            catch (ArgumentException ex) { Status = ex.Message; return; }
            using var operation = _requests.Begin();
            if (operation is null) return;
            var token = operation.Token;
            _revision = snapshot.Revision;
            Status = "正在计算候选方案…";
            Update();
            try
            {
                var result = await Task.Run(() => WorkbookSolver.Solve(book, request, token), token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, operation, () =>
                {
                    if (_owner.Session?.Snapshot.Revision != snapshot.Revision || _owner.ActiveSheet?.Id != _sheet)
                    { Reset("工作表已更新，请重新求解。"); return; }
                    _result = result;
                    Status = result.Message + (result.Objective is null ? "" : !result.CanApply && IncludeReport ? " 报告尚未生成，请调整预算后重试。"
                        : !result.CanApply ? " 当前输入已符合方案。"
                        : !_owner.CanEdit || _owner.HasSheetGroup ? " 当前仅可预览。" : "");
                    Update();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, operation, () => Reset(error.Message)).ConfigureAwait(false);
            }
        }

        private void Apply()
        {
            if (!_owner.RequireSingleWorksheet() || !_owner.TryCommitPendingInput() ||
                _owner.Session is not { IsReadOnly: false } session || _result?.Change is not { } edit ||
                _revision is not { } revision || _owner.ActiveSheet?.Id != _sheet) return;
            try
            {
                var report = _result.Report;
                session.Execute(new EditCommand(Guid.NewGuid(), session.Snapshot.Document.Id, revision, "local", edit, "Desktop"));
                Reset(report is null ? "已写入方案。可用一次撤销恢复全部可变格。" : $"已写入方案并添加「{report.Name}」，可一起撤销。");
                _owner.Activate();
            }
            catch (EditConflictException) { Reset("工作表已更新，请重新求解。"); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException) { Reset(error.Message); }
        }

        private void Invalidate()
        {
            if (_revision is not null) Reset();
            else Status = "";
        }

        private void Reset(string message = "")
        {
            _requests.Cancel();
            _revision = null;
            _result = null;
            Status = message;
            Update();
        }

        private void Update()
        {
            Notify(nameof(ModelVisibility)); Notify(nameof(StopVisibility)); Notify(nameof(ReportVisibility));
            Notify(nameof(ValuesVisibility)); Notify(nameof(ChecksVisibility)); Notify(nameof(BoundVisibility));
            Notify(nameof(ResultLabel)); Notify(nameof(ResultAddress)); Notify(nameof(ResultValue)); Notify(nameof(InitialValue));
            Notify(nameof(Method)); Notify(nameof(Statistics)); Notify(nameof(Bound)); Notify(nameof(Values)); Notify(nameof(Checks));
            Requery();
        }

        internal void Refresh(DocumentSnapshot snapshot)
        {
            if (_revision is { } revision && revision != snapshot.Revision) Reset("工作表已更新，请重新求解。");
        }
        internal void Requery() { Toggle.Requery(); Run.Requery(); Accept.Requery(); }
        internal void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            Reset();
        }
        public void Dispose() => _requests.Dispose();
    }
}
