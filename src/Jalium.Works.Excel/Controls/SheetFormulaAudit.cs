using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    public static readonly DependencyProperty ShowFormulasProperty = DependencyProperty.Register(nameof(ShowFormulas),
        typeof(bool), typeof(ExcelEditor), new FrameworkPropertyMetadata(false, OnFormulaDisplayChanged));

    /// <summary>Displays exposed formulas in the worksheet cells in place of calculated results.</summary>
    public bool ShowFormulas
    {
        get => (bool)GetValue(ShowFormulasProperty)!;
        set => SetValue(ShowFormulasProperty, value);
    }

    private static void OnFormulaDisplayChanged(DependencyObject source, DependencyPropertyChangedEventArgs args)
    {
        if (source is not ExcelEditor editor) return;
        foreach (var pane in editor._panes)
            if (pane.Visible) pane.Grid.ShowFormulas = editor.ShowFormulas;
        editor._tools?.Audit.NotifyFormulaDisplayChanged();
    }

    private sealed record FormulaAuditRow(Guid SheetId, CellRange Range, string Address, string Detail, string Badge,
        WorksCommand Navigate, WorksCommand Remove, bool IsWatch = false)
    {
        public string AutomationLabel => $"{Address} · {Detail} · {Badge}";
        public Visibility RemoveVisibility => UiState.Visible(IsWatch);
    }

    private sealed class FormulaAuditTools : Bindable, IDisposable
    {
        private const int MaximumWatches = 32;
        private readonly ExcelEditor _owner;
        private readonly List<WorksheetFormulaCell> _watches = [];
        private readonly LatestUiRequest _requests = new();
        private WorksheetFormulaCell? _target;
        private WorkbookCalculation? _requestedCalculation;
        private WorksheetFormulaAudit? _audit;
        private WorksheetLocation? _intersection;
        private ImmutableArray<FormulaAuditRow> _watchRows = [];
        private ImmutableArray<FormulaAuditRow> _rows = [], _issues = [];
        private bool _open, _navigating, _loading;
        private string _caption = "", _formula = "", _result = "", _status = "";
        private AuditView _view;

        internal FormulaAuditTools(ExcelEditor owner)
        {
            _owner = owner;
            Functions = new(owner, PreparePanel);
            Toggle = new(TogglePanel, () => CanInspect);
            InspectSelection = new(() =>
            {
                if (_owner.TryCommitPendingInput()) RefreshSelection(force: true);
            }, () => CanInspect);
            SelectIntersection = new(() =>
            {
                if (_intersection is { } location) GoTo(location);
            });
            ToggleFormulaDisplay = new(() => _owner.ShowFormulas = !_owner.ShowFormulas, () => CanInspect);
            Inputs = new(() => SwitchView(AuditView.Inputs));
            Outputs = new(() => SwitchView(AuditView.Outputs));
            Evaluation = new(() => SwitchView(AuditView.Evaluation));
            Watches = new(() => SwitchView(AuditView.Watches));
            AddWatch = new(WatchSelection, CanWatchSelection);
            Navigate = new(row =>
            {
                if (row is FormulaAuditRow location)
                    GoTo(new(location.SheetId, WorksheetSelection.Single(location.Range)));
            });
            Remove = new(row =>
            {
                if (row is FormulaAuditRow location &&
                    _watches.Remove(new(location.SheetId, location.Range.Start)))
                    RefreshSelection(force: true, keepTarget: true);
            });
        }

        public FunctionCompatibilityTools Functions { get; }
        public WorksCommand Toggle { get; }
        public WorksCommand InspectSelection { get; }
        public WorksCommand SelectIntersection { get; }
        public WorksCommand ToggleFormulaDisplay { get; }
        public WorksCommand Inputs { get; }
        public WorksCommand Outputs { get; }
        public WorksCommand Evaluation { get; }
        public WorksCommand Watches { get; }
        public WorksCommand AddWatch { get; }
        public WorksCommand Navigate { get; }
        public WorksCommand Remove { get; }
        public bool IsOpen
        {
            get => _open;
            private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); }
        }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility IssueVisibility => UiState.Visible(!_issues.IsEmpty && !WatchSelected);
        public bool FormulasShown => _owner.ShowFormulas;
        public bool InputSelected => _view == AuditView.Inputs;
        public bool OutputSelected => _view == AuditView.Outputs;
        public bool EvaluationSelected => _view == AuditView.Evaluation;
        public bool WatchSelected => _view == AuditView.Watches;
        public Visibility WatchActionVisibility => UiState.Visible(WatchSelected);
        public Visibility FormulaVisibility => UiState.Visible(!WatchSelected);
        public Visibility IntersectionVisibility => UiState.Visible(IntersectionSummary.Length != 0);
        public Visibility SelectIntersectionVisibility => UiState.Visible(_intersection is not null);
        public string IntersectionSummary { get; private set; } = "";
        public string IntersectionDetail { get; private set; } = "";
        public string Caption { get => _caption; private set => Set(ref _caption, value); }
        public string Formula { get => _formula; private set => Set(ref _formula, value); }
        public string Result { get => _result; private set => Set(ref _result, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public ImmutableArray<FormulaAuditRow> Rows { get => _rows; private set => Set(ref _rows, value); }
        public ImmutableArray<FormulaAuditRow> Issues
        {
            get => _issues;
            private set { if (Set(ref _issues, value)) Notify(nameof(IssueVisibility)); }
        }

        private bool CanInspect => _owner.Session is not null && _owner.ActiveSheet is not null && _owner._grid is not null;

        private void UpdateIntersections()
        {
            _intersection = null;
            IntersectionSummary = "";
            IntersectionDetail = "";
            if (_audit is { Intersections.IsEmpty: false } audit)
            {
                var areas = audit.Intersections;
                var sheet = areas[0].SheetId;
                if (areas.All(area => area.SheetId == sheet))
                {
                    var selection = WorksheetSelection.Create(areas.Select(area => area.Range));
                    _intersection = new(sheet, selection);
                    IntersectionSummary = $"区域交集 · {selection.CellCount:N0} 个单元格";
                    IntersectionDetail = string.Join("、", selection.Areas.Take(3).Select(_owner.DisplayRangeAddress)) +
                        (selection.Areas.Length > 3 ? $" 等 {selection.Areas.Length} 个区域" : "");
                }
                else
                {
                    IntersectionSummary = $"跨表交集 · {areas.Length} 个区域";
                    IntersectionDetail = "在来源中选择要查看的区域";
                }
            }
            else if (_audit is { HasEmptyIntersection: true, Value.Text: "#NULL!" })
            {
                IntersectionSummary = "区域没有交集";
                IntersectionDetail = "检查空格两侧的引用是否重叠";
            }
            Notify(nameof(IntersectionSummary));
            Notify(nameof(IntersectionDetail));
            Notify(nameof(IntersectionVisibility));
            Notify(nameof(SelectIntersectionVisibility));
        }

        internal void NotifyFormulaDisplayChanged() => Notify(nameof(FormulasShown));

        internal void Close()
        {
            Functions.Close();
            IsOpen = false;
            _requests.Cancel();
            _loading = false;
            _requestedCalculation = null;
            _audit = null;
            UpdateIntersections();
            _watchRows = [];
            Rows = [];
            Issues = [];
        }

        public void Dispose()
        {
            Close();
            Functions.Dispose();
            _requests.Dispose();
        }

        internal void Reset()
        {
            Close();
            _target = null;
            _watches.Clear();
            SwitchView(AuditView.Inputs);
            RefreshCommands();
        }

        private void TogglePanel()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            if (!_owner.TryCommitPendingInput()) return;
            PreparePanel();
            IsOpen = true;
            RefreshSelection(force: true);
        }

        private void PreparePanel()
        {
            Close();
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close();
            tools.Validation.Close();
            tools.Conditions.Close();
            tools.Filters.Close();
            tools.Tables.Close();
            tools.Pivots.Close();
            tools.Slicers.Close();
            tools.ExternalLinks.Close();
            tools.DataConnections.Close();
            tools.ArrayFormulas.Close();
            tools.GoalSeek.Close();
            tools.Calculation.Close();
            tools.DataTables.Close();
            tools.Scenarios.Close();
            tools.Print.Close();
            tools.Protection.Close();
            tools.Cleanup.Close();
            tools.Charts.Close();
            tools.Sparklines.Close();
            tools.Outline.Close();
            tools.CloseAnnotations();
            _owner.CommitPendingInput();
        }

        internal void RefreshSelection(bool force = false, bool keepTarget = false)
        {
            RefreshCommands();
            Functions.Refresh();
            if (!IsOpen || _navigating || _owner._calculation is not { } calculation ||
                _owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid || _owner._workbook is not { } workbook) return;
            var target = keepTarget && _target is { } selected && workbook.Sheets.Any(item => item.Id == selected.SheetId)
                ? selected : new WorksheetFormulaCell(sheet.Id, grid.Anchor);
            if (!force && _target == target && ReferenceEquals(_requestedCalculation, calculation)) return;
            _target = target;
            _requestedCalculation = calculation;
            _watches.RemoveAll(watch => workbook.Sheets.All(item => item.Id != watch.SheetId));
            RefreshCommands();
            _loading = true;
            _audit = null;
            UpdateIntersections();
            _watchRows = [];
            var targetSheet = workbook.Sheets.First(item => item.Id == target.SheetId);
            Caption = $"{targetSheet.Name} · {target.Address}";
            Formula = "";
            Result = "";
            Rows = [];
            Issues = [];
            Status = "正在审计公式…";
            _ = ReadAsync(workbook, calculation, target, [.. _watches]);
        }

        private async Task ReadAsync(WorkbookDocument workbook, WorkbookCalculation calculation,
            WorksheetFormulaCell target, ImmutableArray<WorksheetFormulaCell> watches)
        {
            using var request = _requests.Begin();
            if (request is null) return;
            var token = request.Token;
            try
            {
                await Task.Delay(65, token).ConfigureAwait(false);
                var data = await Task.Run(() =>
                {
                    var audit = calculation.Audit(target, token);
                    var tracked = ImmutableArray.CreateBuilder<(WorksheetFormulaCell Cell, FormulaValue Value)>();
                    if (!watches.IsEmpty)
                    {
                        var watchCalculation = new WorkbookCalculation(workbook);
                        foreach (var watch in watches)
                        {
                            token.ThrowIfCancellationRequested();
                            tracked.Add((watch, watchCalculation.Value(watch.SheetId, watch.Address)));
                        }
                    }
                    return (Audit: audit, Watches: tracked.ToImmutable());
                }, token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    _audit = data.Audit;
                    UpdateIntersections();
                    Formula = _audit.FormulaHidden ? "受保护的公式" : _audit.Formula ?? "当前单元格没有公式";
                    Result = DisplayValue(_audit.Value, workbook, target);
                    _watchRows = [.. data.Watches.Select(watch => Row(workbook, watch.Cell,
                        DisplayValue(watch.Value, workbook, watch.Cell), "监视", isWatch: true))];
                    if (!_audit.Cycle.IsEmpty)
                        Issues = [.. _audit.Cycle.Select((cell, index) => Row(workbook, cell,
                            index == _audit.Cycle.Length - 1 ? "返回循环起点" : $"循环引用 · {index + 1}", "#CYCLE!"))];
                    else
                        Issues = [.. _audit.ErrorSources.Select(source => Row(workbook, source.Cell, "错误源", source.Code))];
                    _loading = false;
                    UpdateView();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    _loading = false;
                    Status = "公式审计失败";
                    _owner.Report?.Invoke(error.Message);
                }).ConfigureAwait(false);
            }
        }

        private void RefreshCommands()
        {
            Toggle.Requery();
            InspectSelection.Requery();
            ToggleFormulaDisplay.Requery();
            AddWatch.Requery();
        }

        private void SwitchView(AuditView view)
        {
            if (_view == view) return;
            _view = view;
            Notify(nameof(InputSelected));
            Notify(nameof(OutputSelected));
            Notify(nameof(EvaluationSelected));
            Notify(nameof(WatchSelected));
            Notify(nameof(WatchActionVisibility));
            Notify(nameof(FormulaVisibility));
            Notify(nameof(IssueVisibility));
            UpdateView();
        }

        private void UpdateView()
        {
            if (_loading) return;
            if (WatchSelected)
            {
                Rows = _watchRows;
                Status = Rows.IsEmpty ? "选择单元格，添加后可跨工作表跟踪其结果。" : $"正在监视 {Rows.Length} 个位置";
                return;
            }
            if (_audit is not { } audit || _owner._workbook is not { } workbook) return;
            if (EvaluationSelected)
            {
                Rows = [.. audit.Steps.Select((step, index) => Row(workbook, step.Cell,
                    $"{step.Expression}  →  {DisplayValue(step.Value, workbook, styleAt: null)}", $"{index + 1:D2}",
                    addLocation: false))];
                Status = audit.EvaluationStepsLimited ? "评估步骤过多，列表已达上限。" : Rows.IsEmpty
                    ? "没有可显示的求值步骤。" : "按实际求值顺序列出表达式及其结果。";
                return;
            }
            var references = InputSelected ? audit.Precedents : audit.Dependents;
            var overlaps = InputSelected ? audit.Intersections : [];
            Rows = [.. overlaps.Select(area => Row(workbook, new(area.SheetId, area.Range.Start),
                    "公式引用的重叠区域", "交集", range: area.Range)),
                .. references.Where(reference => reference.Depth != 1 || !overlaps.Contains(new(reference.SheetId, reference.Range)))
                    .Select(reference => Row(workbook, new(reference.SheetId, reference.Range.Start),
                        reference.Depth == 1 ? "直接引用" : $"第 {reference.Depth} 层", reference.Depth == 1 ? "直接" : "间接", range: reference.Range))];
            Status = audit.ReferenceSearchLimited ? "引用过多，当前列表已达搜索上限。" : Rows.IsEmpty
                ? InputSelected ? "没有可追踪的引用来源。" : "没有公式引用此单元格。"
                : $"共 {Rows.Length} 个位置 · 选择一项定位";
        }

        private FormulaAuditRow Row(WorkbookDocument workbook, WorksheetFormulaCell cell, string detail, string badge,
            bool isWatch = false, CellRange? range = null, bool addLocation = true)
        {
            var area = range ?? new CellRange(cell.Address, cell.Address);
            var sheet = workbook.Sheets.FirstOrDefault(item => item.Id == cell.SheetId);
            string address = addLocation ? $"{sheet?.Name} · {area}" : area.ToString();
            return new(cell.SheetId, area, address, detail, badge, Navigate, Remove, isWatch);
        }

        private static string DisplayValue(FormulaValue value, WorkbookDocument workbook, WorksheetFormulaCell? styleAt)
        {
            if (value.Kind == FormulaValueKind.Blank) return "空白";
            var style = styleAt is { } cell ? workbook.Sheets.FirstOrDefault(item => item.Id == cell.SheetId)?
                .Cells.GetValueOrDefault(cell.Address)?.Style : null;
            return value.Display(style, CultureInfo.CurrentCulture, workbook.DateSystem).ReplaceLineEndings(" ");
        }

        private bool CanWatchSelection() => _watches.Count < MaximumWatches && _owner.ActiveSheet is { } sheet &&
            _owner._grid is { } grid && _watches.All(watch => watch.SheetId != sheet.Id || watch.Address != grid.Anchor);

        private void WatchSelection()
        {
            if (!CanWatchSelection() || _owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            _owner.CommitPendingInput();
            var watch = new WorksheetFormulaCell(sheet.Id, grid.Anchor);
            _watches.Add(watch);
            RefreshSelection(force: true, keepTarget: true);
        }

        private void GoTo(WorksheetLocation location)
        {
            if (!_owner.TryCommitPendingInput()) return;
            _navigating = true;
            try
            {
                _owner.GoToLocation(location);
            }
            finally
            {
                _navigating = false;
                RefreshSelection(keepTarget: true);
            }
        }

        private enum AuditView { Inputs, Outputs, Evaluation, Watches }
    }
}
