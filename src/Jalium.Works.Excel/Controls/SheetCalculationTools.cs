using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    /// <summary>Runs the host's open-workbook recalculation with the editor's progress and cancel controls.</summary>
    public Task RecalculateOpenWorkbooksAsync(IReadOnlyList<DocumentSession> workbooks)
    {
        ArgumentNullException.ThrowIfNull(workbooks);
        return _tools.Calculation.RecalculateOpenAsync(workbooks.Where(book => !book.IsReadOnly &&
            book.Snapshot.Document is WorkbookDocument).Distinct().ToArray());
    }

    private sealed class WorkbookCalculationTools : Bindable, IDisposable
    {
        private readonly ExcelEditor _owner;
        private readonly LatestUiRequest _requests = new();
        private LatestUiRequest.Request? _active;
        private DocumentSnapshot? _precisionReview;
        private bool _open;
        private bool _changingPrecision;
        private string _status = "";
        private double _percent;

        internal WorkbookCalculationTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePane, () => _owner.Session is not null);
            UseAutomatic = new(() => _ = RunAsync(WorkbookCalculationMode.Automatic), CanRun);
            UseManual = new(() => _ = RunAsync(WorkbookCalculationMode.Manual), CanRun);
            UseAutomaticExceptTables = new(() => _ = RunAsync(WorkbookCalculationMode.AutomaticExceptDataTables),
                CanRun);
            RecalculateWorkbook = new(() => _ = RunAsync(), CanRun);
            RecalculateSheet = new(() => _ = RunAsync(sheet: _owner.ActiveSheet?.Id), () => CanRun() && _owner.ActiveSheet is not null);
            RunFunctions = new(() => _ = RunAsync(functions: _owner._customFunctions),
                () => _active is null && _owner.Session is not null && _owner._customFunctions is { GrantedNames.IsEmpty: false });
            ClearFunctions = new(ClearFunctionValues, () => _active is null && _owner._displayedFunctions is not null);
            Cancel = new(() => _active?.Cancel(), () => _active is not null && !_changingPrecision);
            ToggleDisplayPrecision = new(ReviewDisplayPrecision, CanRun);
            ConfirmDisplayPrecision = new(ApplyDisplayPrecision, () => CanRun() && _precisionReview is not null);
            DismissDisplayPrecision = new(() => { _precisionReview = null; Refresh(); }, () => _precisionReview is not null);
        }

        private WorkbookCalculationMode Mode => _owner._workbook?.CalculationMode ?? WorkbookCalculationMode.Automatic;
        public WorksCommand Toggle { get; }
        public WorksCommand UseAutomatic { get; }
        public WorksCommand UseManual { get; }
        public WorksCommand UseAutomaticExceptTables { get; }
        public WorksCommand RecalculateWorkbook { get; }
        public WorksCommand RecalculateSheet { get; }
        public WorksCommand RunFunctions { get; }
        public WorksCommand ClearFunctions { get; }
        public Visibility FunctionVisibility => UiState.Visible(_owner._customFunctions is not null);
        public string FunctionCount => _owner._customFunctions is { } set ? $"已授权 {set.GrantedNames.Length} / {set.Names.Length}" : "";
        public string FunctionNames => _owner._customFunctions is { GrantedNames.IsEmpty: false } set
            ? string.Join("   ·   ", set.GrantedNames) : "尚未授权任何函数";
        public string FunctionScope => _owner._displayedFunctions is null
            ? "仅在点击运行时处理本工作簿的公式参数。"
            : "结果仅本次会话可见，编辑后请重新运行。";
        public WorksCommand Cancel { get; }
        public WorksCommand ToggleDisplayPrecision { get; }
        public WorksCommand ConfirmDisplayPrecision { get; }
        public WorksCommand DismissDisplayPrecision { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility RunningVisibility => UiState.Visible(_active is not null && !_changingPrecision);
        public Visibility PrecisionReviewVisibility => UiState.Visible(_precisionReview is not null);
        public bool PrecisionAsDisplayed => _owner._workbook?.PrecisionAsDisplayed == true;
        public string PrecisionActionText => PrecisionAsDisplayed ? "以显示精度计算 · 已启用" : "启用以显示精度计算";
        public double Percent { get => _percent; private set => Set(ref _percent, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public bool IsAutomatic => Mode == WorkbookCalculationMode.Automatic;
        public bool IsManual => Mode == WorkbookCalculationMode.Manual;
        public bool IsAutomaticExceptTables => Mode == WorkbookCalculationMode.AutomaticExceptDataTables;
        public string ModeText => IsManual ? "手动计算" : IsAutomaticExceptTables ? "自动计算（除模拟运算表）" : "自动计算";

        internal void Refresh()
        {
            if (_precisionReview is { } review && _owner.Session?.Snapshot != review) _precisionReview = null;
            Notify(nameof(IsAutomatic));
            Notify(nameof(IsManual));
            Notify(nameof(IsAutomaticExceptTables));
            Notify(nameof(ModeText));
            Notify(nameof(FunctionVisibility));
            Notify(nameof(FunctionNames));
            Notify(nameof(FunctionCount));
            Notify(nameof(FunctionScope));
            RunFunctions.Requery();
            ClearFunctions.Requery();
            Notify(nameof(PrecisionAsDisplayed));
            Notify(nameof(PrecisionActionText));
            Notify(nameof(PrecisionReviewVisibility));
            Toggle.Requery();
            UseAutomatic.Requery();
            UseManual.Requery();
            UseAutomaticExceptTables.Requery();
            RecalculateWorkbook.Requery();
            RecalculateSheet.Requery();
            Cancel.Requery();
            ToggleDisplayPrecision.Requery();
            ConfirmDisplayPrecision.Requery();
            DismissDisplayPrecision.Requery();
        }

        private bool CanRun() => _active is null && _owner.CanEdit && _owner.Session is { IsReadOnly: false };

        internal void Close()
        {
            _requests.Cancel();
            _active = null;
            _changingPrecision = false;
            _precisionReview = null;
            IsOpen = false;
            Status = "";
            Notify(nameof(RunningVisibility));
            Refresh();
        }

        private void TogglePane()
        {
            if (IsOpen) { Close(); _owner.Activate(); return; }
            _owner.CommitPendingInput();
            var tools = _owner._tools;
            tools.SortOpen = false;
            tools.Names.Close(); tools.Validation.Close(); tools.Conditions.Close(); tools.Filters.Close();
            tools.Tables.Close(); tools.Pivots.Close(); tools.Print.Close(); tools.Cleanup.Close(); tools.Charts.Close();
            tools.CloseAnnotations(); tools.Audit.Close(); tools.Outline.Close(); tools.GoalSeek.Close();
            tools.ArrayFormulas.Close(); tools.Sparklines.Close(); tools.ExternalLinks.Close(); tools.DataTables.Close(); tools.Scenarios.Close();
            IsOpen = true;
        }

        internal Task RecalculateOpenAsync(IReadOnlyList<DocumentSession> workbooks)
        {
            if (_active is not null || workbooks.Count == 0) return Task.CompletedTask;
            if (workbooks.Count > 1 && !IsOpen) TogglePane();
            return RunAsync(workbooks: workbooks);
        }

        private void ReviewDisplayPrecision()
        {
            if (!CanRun() || !_owner.TryCommitPendingInput() || _owner.Session?.Snapshot is not { } snapshot) return;
            if (PrecisionAsDisplayed)
                _ = RunAsync(precision: (snapshot, false));
            else
            {
                _precisionReview = snapshot;
                Refresh();
            }
        }

        private void ApplyDisplayPrecision()
        {
            if (!CanRun() || _precisionReview is not { } snapshot) return;
            _precisionReview = null;
            Refresh();
            _ = RunAsync(precision: (snapshot, true));
        }

        private void ClearFunctionValues()
        {
            _owner._functionSession?.ClearFunctionResults();
            _owner.ShowFunctionResults();
            Status = "已清除本次计算结果";
        }

        private async Task RunAsync(WorkbookCalculationMode? mode = null, Guid? sheet = null,
            IReadOnlyList<DocumentSession>? workbooks = null, (DocumentSnapshot Snapshot, bool Enabled)? precision = null,
            ExcelFunctionSet? functions = null)
        {
            if (_owner.Session is not { } session || _active is not null || mode == Mode ||
                functions is null && workbooks is null && !CanRun()) return;
            if (!_owner.TryCommitPendingInput()) return;
            using var request = _requests.Begin();
            if (request is null) return;
            _active = request;
            _changingPrecision = precision is not null;
            Percent = 0;
            Status = precision is not null ? "正在更新计算精度…" : mode is null ? "正在重算…" : "正在更新计算模式…";
            Notify(nameof(RunningVisibility));
            Refresh();
            int workbookIndex = 0;
            var progress = new Progress<WorkbookRecalculationProgress>(value =>
            {
                _ = UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (!ReferenceEquals(_active, request)) return;
                    Percent = value.Total == 0 ? 0 : 100d * value.Completed / value.Total;
                    Status = workbooks is { Count: > 1 }
                        ? $"工作簿 {workbookIndex:N0} / {workbooks.Count:N0}    ·    公式 {value.Completed:N0} / {value.Total:N0}"
                        : $"已处理 {value.Completed:N0} / {value.Total:N0} 个公式";
                });
            });
            string message;
            ExcelFunctionReport? functionReport = null;
            try
            {
                if (functions is not null)
                    functionReport = await ExcelSdk.RecalculateFunctionsAsync(_owner.EnsureFunctionSession(session),
                        functions, request.Token, progress).ConfigureAwait(false);
                else if (precision is { } update)
                    await Task.Run(() => session.Execute(EditCommand.Create(update.Snapshot,
                        new SetWorkbookDisplayPrecision(update.Enabled), origin: "Excel")), request.Token).ConfigureAwait(false);
                else if (mode is { } policy)
                    await session.SetWorkbookCalculationModeAsync(policy, request.Token, progress).ConfigureAwait(false);
                else if (workbooks is not null)
                    foreach (var workbook in workbooks)
                    {
                        workbookIndex++;
                        await workbook.RecalculateWorkbookAsync(cancellationToken: request.Token, progress: progress).ConfigureAwait(false);
                    }
                else
                    await session.RecalculateWorkbookAsync(sheet, request.Token, progress).ConfigureAwait(false);
                message = precision is not null ? "计算精度已更新" : mode is not null ? "计算模式已更新" : workbooks is { Count: > 1 }
                    ? $"已重算 {workbooks.Count:N0} 个工作簿" : "重算完成";
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { message = "已取消重算"; }
            catch (OperationCanceledException) when (functions is not null) { message = "工作簿或任务已更新，本次计算已取消。"; }
            catch (EditConflictException) { message = precision is not null ? "工作簿已修改，请重新确认计算精度。" : "工作簿已修改，请重新计算。"; }
            catch (Exception error) when (error is not OutOfMemoryException) { message = error.Message; }
            await UiState.PublishAsync(_owner.Dispatcher, request, () =>
            {
                _active = null;
                _changingPrecision = false;
                if (functions is not null)
                {
                    _owner.ShowFunctionResults();
                    if (functionReport is { } report)
                        message = _owner.Session?.Snapshot is not { } current ||
                            _owner._functionSession?.FunctionResults(current, report.Generation) is null
                            ? "工作簿已更改，请重新运行。" : Describe(report);
                }
                Status = message;
                Notify(nameof(RunningVisibility));
                Refresh();
                if (!IsOpen) _owner.SetStatus(message);
            }, completeOnCancellation: true).ConfigureAwait(false);
        }

        private string Describe(ExcelFunctionReport report)
        {
            string summary = $"调用 {report.Calls:N0} 次   ·   复用 {report.Reused:N0} 次";
            if (report.Issues.IsEmpty) return summary;
            var issue = report.Issues[0];
            string reason = issue.Failure switch
            {
                ExcelFunctionFailure.PermissionDenied => "未获授权",
                ExcelFunctionFailure.InvalidArguments => "参数数量或类型不匹配",
                ExcelFunctionFailure.InvalidResult => "返回值无效",
                ExcelFunctionFailure.TimedOut => "运行超时",
                ExcelFunctionFailure.BudgetExceeded => "超过调用或数据量上限",
                _ => "运行失败"
            };
            var sheet = _owner._workbook?.Sheets.FirstOrDefault(item => item.Id == issue.WorksheetId);
            return $"{summary}   ·   {report.Failures:N0} 项异常\n{sheet?.Name}!{issue.Address}   {issue.Function} {reason}";
        }

        public void Dispose() => _requests.Dispose();
    }
}
