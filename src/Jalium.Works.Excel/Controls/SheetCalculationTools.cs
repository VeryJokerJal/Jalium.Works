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
        private bool _open;
        private string _status = "";
        private double _percent;

        internal WorkbookCalculationTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(TogglePane, () => _owner.Session is not null);
            UseAutomatic = new(() => _ = RunAsync(WorkbookCalculationMode.Automatic), () => CanChange(WorkbookCalculationMode.Automatic));
            UseManual = new(() => _ = RunAsync(WorkbookCalculationMode.Manual), () => CanChange(WorkbookCalculationMode.Manual));
            UseAutomaticExceptTables = new(() => _ = RunAsync(WorkbookCalculationMode.AutomaticExceptDataTables),
                () => CanChange(WorkbookCalculationMode.AutomaticExceptDataTables));
            RecalculateWorkbook = new(() => _ = RunAsync(), CanRun);
            RecalculateSheet = new(() => _ = RunAsync(sheet: _owner.ActiveSheet?.Id), () => CanRun() && _owner.ActiveSheet is not null);
            Cancel = new(() => _active?.Cancel(), () => _active is not null);
        }

        private WorkbookCalculationMode Mode => _owner._workbook?.CalculationMode ?? WorkbookCalculationMode.Automatic;
        public WorksCommand Toggle { get; }
        public WorksCommand UseAutomatic { get; }
        public WorksCommand UseManual { get; }
        public WorksCommand UseAutomaticExceptTables { get; }
        public WorksCommand RecalculateWorkbook { get; }
        public WorksCommand RecalculateSheet { get; }
        public WorksCommand Cancel { get; }
        public bool IsOpen { get => _open; private set { if (Set(ref _open, value)) Notify(nameof(Visibility)); } }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility RunningVisibility => UiState.Visible(_active is not null);
        public double Percent { get => _percent; private set => Set(ref _percent, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public bool IsAutomatic => Mode == WorkbookCalculationMode.Automatic;
        public bool IsManual => Mode == WorkbookCalculationMode.Manual;
        public bool IsAutomaticExceptTables => Mode == WorkbookCalculationMode.AutomaticExceptDataTables;
        public string ModeText => IsManual ? "手动计算" : IsAutomaticExceptTables ? "自动计算（除模拟运算表）" : "自动计算";

        internal void Refresh()
        {
            Notify(nameof(IsAutomatic));
            Notify(nameof(IsManual));
            Notify(nameof(IsAutomaticExceptTables));
            Notify(nameof(ModeText));
            Toggle.Requery();
            UseAutomatic.Requery();
            UseManual.Requery();
            UseAutomaticExceptTables.Requery();
            RecalculateWorkbook.Requery();
            RecalculateSheet.Requery();
            Cancel.Requery();
        }

        private bool CanRun() => _active is null && _owner.CanEdit && _owner.Session is { IsReadOnly: false };
        private bool CanChange(WorkbookCalculationMode mode) => CanRun() && Mode != mode;

        internal void Close()
        {
            _requests.Cancel();
            _active = null;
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
            tools.ArrayFormulas.Close(); tools.Sparklines.Close(); tools.ExternalLinks.Close();
            IsOpen = true;
        }

        internal Task RecalculateOpenAsync(IReadOnlyList<DocumentSession> workbooks)
        {
            if (_active is not null || workbooks.Count == 0) return Task.CompletedTask;
            if (workbooks.Count > 1 && !IsOpen) TogglePane();
            return RunAsync(workbooks: workbooks);
        }

        private async Task RunAsync(WorkbookCalculationMode? mode = null, Guid? sheet = null,
            IReadOnlyList<DocumentSession>? workbooks = null)
        {
            if (_owner.Session is not { } session || _active is not null || workbooks is null && !CanRun()) return;
            if (!_owner.TryCommitPendingInput()) return;
            using var request = _requests.Begin();
            if (request is null) return;
            _active = request;
            Percent = 0;
            Status = mode is null ? "正在重算…" : "正在更新计算模式…";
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
            try
            {
                if (mode is { } policy)
                    await session.SetWorkbookCalculationModeAsync(policy, request.Token, progress).ConfigureAwait(false);
                else if (workbooks is not null)
                    foreach (var workbook in workbooks)
                    {
                        workbookIndex++;
                        await workbook.RecalculateWorkbookAsync(cancellationToken: request.Token, progress: progress).ConfigureAwait(false);
                    }
                else
                    await session.RecalculateWorkbookAsync(sheet, request.Token, progress).ConfigureAwait(false);
                message = mode is not null ? "计算模式已更新" : workbooks is { Count: > 1 }
                    ? $"已重算 {workbooks.Count:N0} 个工作簿" : "重算完成";
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { message = "已取消重算"; }
            catch (EditConflictException) { message = "工作簿已修改，请重新计算。"; }
            catch (Exception error) when (error is not OutOfMemoryException) { message = error.Message; }
            await UiState.PublishAsync(_owner.Dispatcher, request, () =>
            {
                _active = null;
                Status = message;
                Notify(nameof(RunningVisibility));
                Refresh();
                if (!IsOpen) _owner.SetStatus(message);
            }).ConfigureAwait(false);
        }

        public void Dispose() => _requests.Dispose();
    }
}
