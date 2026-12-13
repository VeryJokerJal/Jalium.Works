using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Threading;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class DataConnectionTools
    {
        private static readonly ImmutableArray<string> RefreshPolicies = ["在工作簿内合并", "仅同一隐私组"];
        private static readonly ImmutableArray<string> RefreshIntervals = ["每 1 分钟", "每 5 分钟", "每 15 分钟", "每 60 分钟"];
        private static readonly ImmutableArray<int> RefreshMinutes = [1, 5, 15, 60];

        private readonly DispatcherTimer _refreshTimer = new();
        private CancellationTokenSource? _refreshReading;
        private WorkbookDataRefreshPlan? _refreshPlan;
        private bool _refreshOpen, _scheduleEnabled, _scheduledRead, _acceptRefreshDrift;
        private int _privacyIndex, _intervalIndex = 1;
        private string _privacyGroup = "", _refreshStatus = "", _scheduleStatus = "";
        private ImmutableArray<RefreshRow> _refreshRows = [];

        public WorksCommand ShowRefresh { get; private set; } = null!;
        public WorksCommand BindSource { get; private set; } = null!;
        public WorksCommand PreviewRefresh { get; private set; } = null!;
        public WorksCommand CommitRefresh { get; private set; } = null!;
        public WorksCommand ToggleSchedule { get; private set; } = null!;
        public Visibility RefreshVisibility => UiState.Visible(!_connections.IsEmpty);
        public Visibility RefreshOptionsVisibility => UiState.Visible(_refreshOpen);
        public Visibility RefreshGroupVisibility => UiState.Visible(_privacyIndex == 1);
        public Visibility RefreshStatusVisibility => UiState.Visible(RefreshStatus.Length != 0);
        public Visibility ScheduleStatusVisibility => UiState.Visible(ScheduleStatus.Length != 0);
        public Visibility RefreshDriftVisibility => UiState.Visible(_refreshPlan is { CanApply: true, RequiresSchemaConsent: true });
        public Visibility RefreshResultsVisibility => UiState.Visible(!_refreshRows.IsEmpty);
        public string RefreshOptionsLabel => _refreshOpen ? "收起批量刷新" : "批量与定时刷新";
        public string ScheduleAction => _scheduleEnabled ? "停止定时" : "开启定时";
        public string RefreshBindingSummary => $"已绑定 {BoundCount} / {_connections.Length}";
        public string SourceBindingSummary => Selected is { } item && _boundSources.ContainsKey(item.Definition.Id)
            ? "本次会话已绑定" : "需要绑定来源";
        public ImmutableArray<string> RefreshPolicyChoices => RefreshPolicies;
        public ImmutableArray<string> RefreshIntervalChoices => RefreshIntervals;
        public ImmutableArray<RefreshRow> RefreshRows => _refreshRows;
        public string RefreshStatus
        {
            get => _refreshStatus;
            private set { if (Set(ref _refreshStatus, value)) Notify(nameof(RefreshStatusVisibility)); }
        }
        public string ScheduleStatus
        {
            get => _scheduleStatus;
            private set { if (Set(ref _scheduleStatus, value)) Notify(nameof(ScheduleStatusVisibility)); }
        }
        public int PrivacyIndex
        {
            get => _privacyIndex;
            set
            {
                if (value < 0 || value >= RefreshPolicies.Length || !Set(ref _privacyIndex, value)) return;
                Notify(nameof(RefreshGroupVisibility));
                Invalidate();
                DiscardRefreshPreview();
            }
        }
        public int RefreshIntervalIndex
        {
            get => _intervalIndex;
            set
            {
                if (value < 0 || value >= RefreshMinutes.Length || !Set(ref _intervalIndex, value)) return;
                ArmSchedule();
            }
        }
        public string PrivacyGroup
        {
            get => _privacyGroup;
            set { if (Set(ref _privacyGroup, value ?? "")) Invalidate(); }
        }
        public bool AcceptRefreshDrift
        {
            get => _acceptRefreshDrift;
            set { if (Set(ref _acceptRefreshDrift, value)) CommitRefresh.Requery(); }
        }

        private bool IsReading => _reading is not null || _refreshReading is not null;
        private int BoundCount => _connections.Count(item => _boundSources.TryGetValue(item.Definition.Id, out var binding) &&
            binding.Connector == item.Definition.Source.Connector);
        private bool CanBind => CanWrite && !IsReading && SourceReady && Selected?.Definition.Source.Connector == Connector;

        private void InitializeRefreshCommands()
        {
            ShowRefresh = new(() =>
            {
                _refreshOpen = !_refreshOpen;
                Notify(nameof(RefreshOptionsLabel));
                Notify(nameof(RefreshOptionsVisibility));
            });
            BindSource = new(BindSelectedSource, () => CanBind);
            PreviewRefresh = new(() => _ = PreviewRefreshAsync(scheduled: false), () => CanWrite && !IsReading && !_connections.IsEmpty);
            CommitRefresh = new(ApplyRefreshPreview, () => CanWrite && !IsReading &&
                _refreshPlan is { CanApply: true } plan && (!plan.RequiresSchemaConsent || AcceptRefreshDrift));
            ToggleSchedule = new(ChangeSchedule, () => _scheduleEnabled || CanWrite && !IsReading &&
                !_connections.IsEmpty && BoundCount == _connections.Length);
            _refreshTimer.Tick += ScheduleTick;
        }

        private SourceBinding CaptureSourceBinding() => new(Connector, TakesUrl ? Location.Trim() : Location,
            SourceSheet, SourceRange.Trim(), Query, Account, Authentication, Secret, PrivacyGroup.Trim());

        private void BindSelectedSource()
        {
            if (!CanBind || Selected is not { } selected) return;
            try
            {
                var binding = CaptureSourceBinding();
                CreateInput(binding);
                _boundSources[selected.Definition.Id] = binding;
                DiscardRefreshPreview();
                Status = "本次会话的来源已更新。";
                NotifyBinding();
            }
            catch (InvalidDataException error) { Status = error.Message; }
            catch (ArgumentException) { Status = "数据源地址或凭据格式无效。"; }
        }

        private WorkbookDataPrivacyOptions RefreshPrivacy(Guid? edited = null, SourceBinding? binding = null)
        {
            var options = new WorkbookDataPrivacyOptions((WorkbookDataCombinePolicy)PrivacyIndex);
            if (options.Policy != WorkbookDataCombinePolicy.SamePrivacyGroup) return options;

            var groups = _boundSources.ToImmutableDictionary(item => item.Key, item => item.Value.PrivacyGroup);
            if (edited is { } id && binding is not null) groups = groups.SetItem(id, binding.PrivacyGroup);
            return options with { Groups = groups };
        }

        private void NotifyBinding()
        {
            Notify(nameof(RefreshBindingSummary));
            Notify(nameof(SourceBindingSummary));
            BindSource.Requery();
            ToggleSchedule.Requery();
        }

        private void RequeryRefresh()
        {
            BindSource.Requery(); PreviewRefresh.Requery(); CommitRefresh.Requery(); ToggleSchedule.Requery();
        }

        private void DiscardRefreshPreview(bool cancelRead = true)
        {
            if (cancelRead) _refreshReading?.Cancel();
            _refreshPlan = null;
            AcceptRefreshDrift = false;
            Notify(nameof(RefreshDriftVisibility));
            RequeryRefresh();
        }

        private async Task PreviewRefreshAsync(bool scheduled)
        {
            if (IsReading || _owner.Session is not { } session || !_owner.CanEditStructure) return;
            if (!scheduled && !_owner.TryCommitPendingInput()) return;
            if (scheduled && _owner.HasPendingInput)
            {
                RefreshStatus = "正在编辑单元格，本轮定时刷新已跳过。";
                return;
            }

            DiscardRefreshPreview(cancelRead: false);
            var request = CancellationTokenSource.CreateLinkedTokenSource(_owner.SessionLifetime);
            _refreshReading = request;
            _scheduledRead = scheduled;
            RefreshStatus = "正在按依赖顺序读取数据源…";
            var snapshot = session.Snapshot;
            NotifyPreview();
            Requery();
            try
            {
                var workbook = (WorkbookDocument)snapshot.Document;
                var bindings = new Dictionary<Guid, WorkbookDataInput>();
                foreach (var item in workbook.DataConnections)
                {
                    var definition = item.Definition;
                    if (_boundSources.TryGetValue(definition.Id, out var binding) && binding.Connector == definition.Source.Connector)
                        bindings.Add(definition.Id, CreateInput(binding));
                }
                var plan = await WorkbookDataRefresh.PreviewAsync(session, snapshot, bindings, null, new() { Privacy = RefreshPrivacy() }, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_owner.Session, session)) return;
                if (session.Snapshot.Revision != plan.Revision)
                {
                    RefreshStatus = "工作簿已更新，请重新预览。";
                    return;
                }

                ShowRefreshRows(plan);
                _refreshPlan = plan;
                Notify(nameof(RefreshDriftVisibility));
                RefreshStatus = plan.Error ?? plan.Entries.FirstOrDefault(entry => entry.Error is not null)?.Error ??
                    (plan.RequiresSchemaConsent ? "数据模式有变化，请核对各来源后确认加载。" : "刷新预览就绪。");
                if (scheduled && plan.CanApply && !plan.RequiresSchemaConsent)
                {
                    if (!_owner.HasPendingInput && _owner.CanEditStructure) ApplyRefresh(session, plan, false);
                    else RefreshStatus = "正在编辑，请完成输入后加载本次预览。";
                }
            }
            catch (OperationCanceledException) { if (ReferenceEquals(_owner.Session, session)) RefreshStatus = "已取消刷新。"; }
            catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException)
            {
                if (ReferenceEquals(_owner.Session, session)) RefreshStatus = error.Message;
            }
            finally
            {
                if (ReferenceEquals(_refreshReading, request))
                {
                    _refreshReading = null;
                    _scheduledRead = false;
                    NotifyPreview();
                    Requery();
                }
                request.Dispose();
            }
        }

        private void ApplyRefreshPreview()
        {
            if (_refreshPlan is not { } plan || _owner.Session is not { } session || !_owner.TryCommitPendingInput()) return;
            try { ApplyRefresh(session, plan, AcceptRefreshDrift); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
            {
                RefreshStatus = error.Message;
            }
        }

        private void ApplyRefresh(DocumentSession session, WorkbookDataRefreshPlan plan, bool accept)
        {
            var edits = plan.PrepareEdits(accept);
            session.Execute(new EditCommand(plan.Id, plan.DocumentId, plan.Revision, "local", new EditBatch(edits), "Desktop"));
            DiscardRefreshPreview(cancelRead: false);
            RefreshStatus = $"已刷新 {plan.Entries.Length} 个连接，可一次撤销。";
        }

        private void ShowRefreshRows(WorkbookDataRefreshPlan plan)
        {
            _refreshRows = [.. plan.Entries.Select(entry =>
            {
                var preview = entry.Preview;
                string detail = entry.Error ?? (preview is null ? "" :
                    $"{preview.ObservedAt.ToLocalTime():HH:mm:ss} · {preview.RowCount:N0} 条记录");
                if (entry.Attempts > 1) detail += $" · 尝试 {entry.Attempts} 次";
                if (preview?.RequiresSchemaConsent == true)
                    detail += "\n" + string.Join("\n", preview.SchemaChanges.Select(change => DescribeChange("来源", change))
                        .Concat(preview.OutputSchemaChanges.Select(change => DescribeChange("输出", change))));
                return new RefreshRow(entry.Definition.Name, entry.Definition.Source.Label, detail);
            })];
            Notify(nameof(RefreshRows));
            Notify(nameof(RefreshResultsVisibility));
        }

        private void ChangeSchedule()
        {
            if (_scheduleEnabled)
            {
                StopSchedule();
                if (_scheduledRead) _refreshReading?.Cancel();
                return;
            }
            _scheduleEnabled = true;
            Notify(nameof(ScheduleAction));
            ArmSchedule();
        }

        private void ArmSchedule()
        {
            if (!_scheduleEnabled || _scheduledRead) return;
            _refreshTimer.Stop();
            var interval = TimeSpan.FromMinutes(RefreshMinutes[RefreshIntervalIndex]);
            _refreshTimer.Interval = interval;
            ScheduleStatus = $"下次刷新 {DateTimeOffset.Now.Add(interval):HH:mm:ss}";
            _refreshTimer.Start();
        }

        private async void ScheduleTick(object? sender, EventArgs args)
        {
            _refreshTimer.Stop();
            if (!_scheduleEnabled) return;
            ScheduleStatus = "正在定时刷新";
            try { await PreviewRefreshAsync(scheduled: true); }
            finally { ArmSchedule(); }
        }

        private void StopSchedule()
        {
            _refreshTimer.Stop();
            if (!_scheduleEnabled) return;
            _scheduleEnabled = false;
            ScheduleStatus = "";
            Notify(nameof(ScheduleAction));
            ToggleSchedule.Requery();
        }

        private void ResetRefresh()
        {
            StopSchedule();
            DiscardRefreshPreview();
            _refreshRows = [];
            _refreshOpen = false;
            PrivacyIndex = 0;
            RefreshStatus = "";
            Notify(nameof(RefreshRows));
            Notify(nameof(RefreshResultsVisibility));
            Notify(nameof(RefreshOptionsLabel));
            Notify(nameof(RefreshOptionsVisibility));
        }

        public sealed record RefreshRow(string Name, string Source, string Detail);
    }
}
