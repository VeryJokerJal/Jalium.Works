using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Sdk.UI;

public sealed class WorksAdministrationRequestEventArgs(RemotePolicyChange? change) : EventArgs
{
    /// <summary>Null requests a refresh. The host supplies the new snapshot after a successful operation.</summary>
    public RemotePolicyChange? Change { get; } = change;
}

/// <summary>Lookless tenant administration view. The host retains credentials and owns all network access.</summary>
[TemplatePart(Name = "PART_ConsoleSurface", Type = typeof(FrameworkElement))]
public sealed class WorksServiceConsole : Control
{
    private readonly ConsoleState _state;
    private FrameworkElement? _surface;

    static WorksServiceConsole() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WorksServiceConsole),
        new FrameworkPropertyMetadata(typeof(WorksServiceConsole)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ConsoleState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Entry))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Difference))]
    [DynamicDependency(nameof(Snapshot), typeof(WorksServiceConsole))]
    public WorksServiceConsole() => _state = new(this);

    public static readonly DependencyProperty SnapshotProperty =
        DependencyProperty.Register(nameof(Snapshot), typeof(RemoteAdministration), typeof(WorksServiceConsole),
            new PropertyMetadata(null, static (sender, _) => ((WorksServiceConsole)sender)._state.Reset()));

    public RemoteAdministration? Snapshot
    {
        get => (RemoteAdministration?)GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    public event EventHandler<WorksAdministrationRequestEventArgs>? Requested;

    public void ReportFailure(string reason) => _state.Failed(reason);

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_ConsoleSurface") as FrameworkElement;
        if (_surface is not null) _surface.DataContext = _state;
    }

    private sealed record Entry(string Title, string Detail, string Label, string ToolTip, WorksCommand? Action = null,
        string? AccessibleName = null, bool Highlight = false, bool Warning = false, bool Good = false)
    {
        public Visibility ButtonVisible => UiState.Visible(Action is not null);
        public Visibility TextVisible => UiState.Visible(Action is null);
    }

    private sealed record Difference(string Name, string Before, string After);

    private sealed class ConsoleState : Bindable
    {
        private readonly WorksServiceConsole _owner;
        private readonly HashSet<Guid> _suspended = [];
        private string _active = "", _jobs = "", _uploads = "", _message = "";
        private bool _jobsEnabled, _uploadsEnabled, _busy, _stale;
        private int _page;
        private RemotePolicyChange? _pending;
        private RemoteAdministration? Board => _owner.Snapshot;

        internal ConsoleState(WorksServiceConsole owner)
        {
            _owner = owner;
            Overview = new(() => Navigate(0), CanNavigate);
            Quotas = new(() => Navigate(1), CanNavigate);
            Accounts = new(() => Navigate(2), CanNavigate);
            History = new(() => Navigate(3), CanNavigate);
            Refresh = new(() => Send(null), () => !_busy && _pending is null);
            JobsSwitch = new(() => { _jobsEnabled = !_jobsEnabled; Edited(); }, CanEdit);
            UploadsSwitch = new(() => { _uploadsEnabled = !_uploadsEnabled; Edited(); }, CanEdit);
            Review = new(() => Prepare(null), CanEdit);
            Cancel = new(() => { _pending = null; _message = "已取消确认。尚未提交任何修改。"; Update(); }, () => !_busy);
            Confirm = new(() => { if (_pending is { } request) Send(request); }, () => !_busy && _pending is not null);
        }

        public WorksCommand Overview { get; }
        public WorksCommand Quotas { get; }
        public WorksCommand Accounts { get; }
        public WorksCommand History { get; }
        public WorksCommand Refresh { get; }
        public WorksCommand JobsSwitch { get; }
        public WorksCommand UploadsSwitch { get; }
        public WorksCommand Review { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Confirm { get; }
        public string Active { get => _active; set { if (Set(ref _active, value)) Edited(); } }
        public string Jobs { get => _jobs; set { if (Set(ref _jobs, value)) Edited(); } }
        public string Uploads { get => _uploads; set { if (Set(ref _uploads, value)) Edited(); } }
        public bool JobsEnabled => _jobsEnabled;
        public bool UploadsEnabled => _uploadsEnabled;
        public string JobsLabel => _jobsEnabled ? "允许新作业" : "已暂停新作业";
        public string UploadsLabel => _uploadsEnabled ? "允许新上传" : "已暂停新上传";
        public string ActiveLimit => $"上限 {Board?.Ceiling.ActiveJobs} 个";
        public string JobsLimit => $"上限 {Board?.Ceiling.JobStorageMiB:N0} MiB";
        public string UploadsLimit => $"上限 {Board?.Ceiling.UploadStorageMiB:N0} MiB";
        public string Status => _message;
        public Difference[] Differences { get; private set; } = [];
        public string Comparison => $"共 {Differences.Length} 项变更。提交后可在变更历史中恢复。";
        public string ReviewTitle => _pending?.RestoreRevision is { } revision ? $"恢复到版本 {revision}" : "确认策略修改";
        public bool Editable => CanEdit();
        public bool ShowOverview => _page == 0;
        public bool ShowQuotas => _page == 1;
        public bool ShowAccounts => _page == 2;
        public bool ShowHistory => _page == 3;
        public Visibility OverviewVisible => Page(0);
        public Visibility QuotasVisible => Page(1);
        public Visibility AccountsVisible => Page(2);
        public Visibility HistoryVisible => Page(3);
        public Visibility ReviewVisible => UiState.Visible(_pending is not null);
        public Visibility EditVisible => UiState.Visible(_page is 1 or 2 && _pending is null && !_stale);
        public Visibility JobEmpty => UiState.Visible(RecentJobs.Length == 0);
        public Visibility ActivityEmpty => UiState.Visible(Events.Length == 0);
        public string Organization => Board is { } b ? $"组织  {Short(b.TenantId)}    /    策略版本 {b.Revision}" : "尚未连接";
        public string Identity => Board?.TenantId.ToString("D") ?? "";
        public string Service => Board is { } b ? $"v{b.Version}   ·   {b.WorkerSlots} 个工作进程槽位   ·   {b.SampledAt.ToLocalTime():HH:mm:ss} 采样" : "";
        public string Availability => Board?.WorkerAvailable == true ? "转换程序可用" : "转换程序不可用";
        public string ActiveValue => Board is { } b ? $"{b.Queue.Waiting + b.Queue.Running} / {b.EffectivePolicy.ActiveJobs}" : "";
        public string JobsValue => Board is { } b ? Usage(b.Queue.ReservedBytes, b.EffectivePolicy.JobStorageMiB) : "";
        public string UploadsValue => Board is { } b ? Usage(b.UploadReservedBytes, b.EffectivePolicy.UploadStorageMiB) : "";
        public string QueueDetail => Board is { } b ? $"{b.Queue.Waiting} 个排队   ·   {b.Queue.Running} 个处理中" : "";
        public string JobsDetail => Board is { } b ? $"{b.Queue.Completed} 个完成   ·   {b.Queue.Failed} 个失败   ·   {b.Queue.Cancelled} 个取消" : "";
        public string UploadsDetail => Board is { } b ? $"{b.PendingUploads} 个分块上传已预留空间" : "";
        public string Shared => Board is { } b ? $"已计量共享席位    {b.SharedEditors} 个编辑或批注    ·    {b.SharedViewers} 个查看" : "";
        public string AccountSummary => Board is { } b ? $"{b.Members.Length} 位成员    ·    {b.Members.Count(m => m.Administrator)} 位管理员    ·    {_suspended.Count} 位暂停提交" : "";
        public double ActivePercent => Board is { } b ? Percent(b.Queue.Waiting + b.Queue.Running, b.EffectivePolicy.ActiveJobs) : 0;
        public double JobsPercent => Board is { } b ? Percent(b.Queue.ReservedBytes, (long)b.EffectivePolicy.JobStorageMiB << 20) : 0;
        public double UploadsPercent => Board is { } b ? Percent(b.UploadReservedBytes, (long)b.EffectivePolicy.UploadStorageMiB << 20) : 0;
        public Entry[] RecentJobs { get; private set; } = [];
        public Entry[] Events { get; private set; } = [];
        public Entry[] Members { get; private set; } = [];
        public Entry[] Versions { get; private set; } = [];

        private static string Short(Guid id) => id.ToString("N")[..8].ToUpperInvariant();
        private static string Usage(long bytes, int cap) => $"{bytes / 1048576d:0.#} / {cap} MiB";
        private static double Percent(long value, long max) => max <= 0 ? 0 : Math.Clamp(100d * value / max, 0, 100);
        private string Member(Guid id) => Board?.Members.FirstOrDefault(m => m.Id == id)?.DisplayName ?? Short(id);
        private bool CanNavigate() => Board is not null && !_busy && _pending is null;
        private bool CanEdit() => CanNavigate() && !_stale;
        private Visibility Page(int page) => UiState.Visible(_page == page && _pending is null && Board is not null);
        private void Navigate(int page) { _page = page; Update(); }

        private static string State(RemoteServiceJob job) => job.State switch
        {
            WorksJobState.Queued => "排队", WorksJobState.Running => "处理中",
            WorksJobState.Succeeded => "完成", WorksJobState.SucceededWithWarnings => "有提示",
            WorksJobState.Cancelled => "已取消", WorksJobState.CancelRequested => "取消中",
            _ => job.DeadLettered ? "重试耗尽" : "失败"
        };

        private static string Activity(RemoteServiceActivity item) => item.Operation switch
        {
            RemoteServiceOperation.ChangeTenantPolicy => item.Revision is { } rev ? $"策略版本 {rev}" : "策略修改",
            RemoteServiceOperation.ReadAdministration => "读取控制台",
            RemoteServiceOperation.SubmitJob => "提交作业",
            RemoteServiceOperation.ExecuteConversion => "执行转换",
            RemoteServiceOperation.BeginDocumentUpload => "开始上传",
            RemoteServiceOperation.ImportDocument => "导入文档",
            RemoteServiceOperation.SearchDocuments => "搜索文档",
            RemoteServiceOperation.ReadDocumentExcerpts => "读取原文摘录",
            RemoteServiceOperation.ReadFileSpace => "读取文件空间",
            RemoteServiceOperation.DownloadJob => "下载作业结果",
            RemoteServiceOperation.EditDocument => "编辑文档",
            RemoteServiceOperation.EditSharedDocument => "共享编辑",
            _ => "服务请求"
        };

        private static string Outcome(RemoteServiceActivity item) => item.DiagnosticCode switch
        {
            "TASK_TIMEOUT" => "处理超时",
            "ADMIN_REQUIRED" or "PERMISSION_DENIED" or "SHARE_PERMISSION_DENIED" => "权限不足",
            "POLICY_DENIED" => "策略已暂停",
            "POLICY_VERSION_EXPIRED" => "版本已过期",
            "REVISION_CONFLICT" => "版本冲突",
            "INVALID_ARGUMENT" => "参数无效",
            "UPLOAD_QUOTA" or "JOB_TENANT_STORAGE_LIMIT" or "JOB_STORE_STORAGE_LIMIT" => "容量不足",
            "JOB_TENANT_QUEUE_LIMIT" or "QUEUE_FULL" => "队列已满",
            "DOCUMENT_NOT_FOUND" or "JOB_NOT_FOUND" => "未找到记录",
            "WORKER_MEMORY_LIMIT" or "WORKER_CPU_LIMIT" or "RESOURCE_LIMIT" => "超出资源限制",
            _ when item.Stage == RemoteAuditStage.Disconnected => "连接中断",
            _ when item.Stage == RemoteAuditStage.WorkerFailed => "处理失败",
            _ when item.Status is >= 200 and < 300 => "已生效",
            _ when item.Status >= 500 => "服务错误",
            _ => "请求被拒绝"
        };

        private static string Format(string format) => format switch
        {
            "Validation" => "文档验证", "Works" => "JWORK", "Text" => "TXT",
            _ => format.ToUpperInvariant()
        };

        internal void Reset()
        {
            bool committed = _pending is not null && _busy;
            _pending = null;
            _busy = _stale = false;
            _suspended.Clear();
            _message = "";
            Differences = [];
            RecentJobs = Events = Members = Versions = [];
            if (Board is { } b)
            {
                var p = b.EffectivePolicy;
                _active = p.ActiveJobs.ToString(CultureInfo.InvariantCulture);
                _jobs = p.JobStorageMiB.ToString(CultureInfo.InvariantCulture);
                _uploads = p.UploadStorageMiB.ToString(CultureInfo.InvariantCulture);
                _jobsEnabled = p.JobsEnabled;
                _uploadsEnabled = p.UploadsEnabled;
                _suspended.UnionWith(p.SuspendedMembers.Where(id => b.Members.Any(m => m.Id == id && !m.Administrator)));
                _message = committed ? $"已保存。当前策略版本 {b.Revision}。" :
                    !b.History[0].Policy.Equivalent(p) ? "部署上限已降低，显示实际生效的配额。" :
                    !p.JobsEnabled || !p.UploadsEnabled ? $"当前策略    {JobsLabel}   ·   {UploadsLabel}" : "仅显示当前组织的数据。";
                RecentJobs = [.. b.Queue.Recent.Select(job => new Entry($"{Format(job.Format)}   ·   {Short(job.Id)}",
                    $"{job.UpdatedAt.ToLocalTime():MM-dd HH:mm}   ·   {Member(job.ActorId)}" + (job.Attempt > 0 ? $"   ·   第 {job.Attempt} 次" : ""),
                    State(job), job.Id.ToString("D") + (job.ErrorCode is null ? "" : "   " + job.ErrorCode),
                    Warning: job.State is WorksJobState.Failed or WorksJobState.SucceededWithWarnings,
                    Good: job.State == WorksJobState.Succeeded))];
                Events = [.. b.Activity.Select(item => new Entry(Activity(item),
                    $"{item.Time.ToLocalTime():MM-dd HH:mm}   ·   {Member(item.ActorId)}   ·   {Short(item.TraceId)}",
                    Outcome(item), $"{item.Operation}  {item.Status}  {item.DiagnosticCode}\n{item.TraceId:D}",
                    Warning: item.Status is null or >= 400, Good: item.Status is >= 200 and < 300))];
                Versions = [.. b.History.Select(item => new Entry(
                    $"版本 {item.Revision}    " + (item.Revision == 0 ? "部署初始值" :
                    $"{Member(item.ActorId)}   ·   {item.Time.ToLocalTime():yyyy-MM-dd HH:mm}" +
                    (item.RestoredFrom is { } r ? $"   ·   恢复自版本 {r}" : "")),
                    Describe(item.Policy), item.Revision == b.Revision ? "当前版本" : "恢复此版",
                    item.Revision == 0 ? "初始配置" : $"审计追踪    {item.TraceId:D}",
                    item.Revision == b.Revision ? null : new(() => Prepare(item.Revision), CanEdit),
                    $"恢复策略版本 {item.Revision}"))];
                BuildMembers();
            }
            else
            {
                _page = 0;
                _active = _jobs = _uploads = "";
                _jobsEnabled = _uploadsEnabled = false;
            }
            foreach (var key in new[] { nameof(Organization), nameof(Identity), nameof(Availability), nameof(Service), nameof(ActiveValue),
                nameof(JobsValue), nameof(UploadsValue), nameof(ActivePercent), nameof(JobsPercent), nameof(UploadsPercent),
                nameof(QueueDetail), nameof(JobsDetail), nameof(UploadsDetail), nameof(Shared), nameof(ActiveLimit), nameof(JobsLimit),
                nameof(UploadsLimit), nameof(Active), nameof(Jobs), nameof(Uploads), nameof(Members), nameof(RecentJobs), nameof(Events),
                nameof(Versions), nameof(JobEmpty), nameof(ActivityEmpty) }) Notify(key);
            Update();
        }

        private static string Describe(RemoteTenantPolicy p) =>
            $"活跃作业 {p.ActiveJobs} 个   ·   作业 {p.JobStorageMiB} MiB   ·   上传 {p.UploadStorageMiB} MiB" +
            (!p.JobsEnabled ? "   ·   停止作业" : "") + (!p.UploadsEnabled ? "   ·   停止上传" : "") +
            (p.SuspendedMembers.Length > 0 ? $"   ·   暂停 {p.SuspendedMembers.Length} 人" : "");

        private void BuildMembers()
        {
            if (Board is not { } b) return;
            Members = [.. b.Members.Select(member =>
            {
                bool paused = _suspended.Contains(member.Id);
                string name = Member(member.Id);
                string label = member.Administrator ? "管理员" : paused ? "恢复提交" : "暂停提交";
                return new Entry(name + (member.Id == b.SubjectId ? "   ·   我" : ""),
                    $"{(member.Administrator ? "管理员" : paused ? "已暂停" : "普通成员")}   ·   {member.Id:D}",
                    label, member.Id.ToString("D"), member.Administrator ? null : new(() =>
                    {
                        if (!_suspended.Add(member.Id)) _suspended.Remove(member.Id);
                        BuildMembers();
                        Edited();
                    }, CanEdit), label + " " + name, paused);
            })];
            Notify(nameof(Members));
            Notify(nameof(AccountSummary));
        }

        private void Edited()
        {
            if (!CanEdit()) return;
            _message = "有尚未提交的设置。刷新或关闭将放弃修改。";
            Update();
        }

        private static int Number(string text, string label, int max)
        {
            if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value < 1 || value > max)
                throw new ArgumentException($"{label}应为 1 至 {max} 的整数。");
            return value;
        }

        private void Prepare(long? restore)
        {
            if (!CanEdit() || Board is not { } board) return;
            try
            {
                var before = board.EffectivePolicy;
                RemoteTenantPolicy after;
                if (restore is { } revision)
                {
                    _pending = board.PrepareRestore(revision, Guid.NewGuid());
                    after = board.History.First(r => r.Revision == revision).Policy;
                }
                else
                {
                    var max = board.Ceiling;
                    after = new(Number(_active, "活跃作业数", max.ActiveJobs), Number(_jobs, "作业存储", max.JobStorageMiB),
                        Number(_uploads, "上传暂存", max.UploadStorageMiB), _jobsEnabled, _uploadsEnabled, [.. _suspended.Order()]);
                    _pending = board.PrepareChange(after, Guid.NewGuid());
                }
                var lines = new List<Difference>();
                void Diff(string name, string from, string to)
                {
                    if (from != to) lines.Add(new(name, from, to));
                }
                Diff("活跃作业", $"{before.ActiveJobs} 个", $"{after.ActiveJobs} 个");
                Diff("作业存储", $"{before.JobStorageMiB} MiB", $"{after.JobStorageMiB} MiB");
                Diff("上传暂存", $"{before.UploadStorageMiB} MiB", $"{after.UploadStorageMiB} MiB");
                Diff("新作业", before.JobsEnabled ? "允许" : "暂停", after.JobsEnabled ? "允许" : "暂停");
                Diff("新上传", before.UploadsEnabled ? "允许" : "暂停", after.UploadsEnabled ? "允许" : "暂停");
                foreach (var id in after.SuspendedMembers.Except(before.SuspendedMembers))
                    lines.Add(new($"{Member(id)}   ·   {Short(id)}", "允许提交", "暂停提交"));
                foreach (var id in before.SuspendedMembers.Except(after.SuspendedMembers))
                    lines.Add(new($"{Member(id)}   ·   {Short(id)}", "暂停提交", "允许提交"));
                Differences = [.. lines];
                Notify(nameof(Differences));
                _message = $"确认后将从版本 {board.Revision} 新建版本 {board.Revision + 1}。";
            }
            catch (ArgumentException error) { _message = error.Message; }
            Update();
        }

        private void Send(RemotePolicyChange? change)
        {
            if (_busy) return;
            if (_owner.Requested is not { } handler) { Failed("尚未连接管理服务。"); return; }
            _busy = true;
            _message = change is null ? "正在刷新…" : "正在保存策略…";
            Update();
            handler(_owner, new(change));
        }

        internal void Failed(string reason)
        {
            _busy = false;
            _stale = true;
            _pending = null;
            _message = reason + " 请刷新后核对最新版本。";
            Update();
        }

        private void Update()
        {
            foreach (var name in new[] { nameof(ShowOverview), nameof(ShowQuotas), nameof(ShowAccounts), nameof(ShowHistory),
                nameof(OverviewVisible), nameof(QuotasVisible), nameof(AccountsVisible), nameof(HistoryVisible),
                nameof(ReviewVisible), nameof(EditVisible), nameof(ReviewTitle), nameof(Comparison), nameof(Status), nameof(Editable),
                nameof(JobsEnabled), nameof(UploadsEnabled), nameof(JobsLabel), nameof(UploadsLabel), nameof(AccountSummary) }) Notify(name);
            foreach (var command in new[] { Overview, Quotas, Accounts, History, Refresh, JobsSwitch, UploadsSwitch, Review, Cancel, Confirm })
                command.Requery();
            foreach (var item in Members) item.Action?.Requery();
            foreach (var item in Versions) item.Action?.Requery();
        }
    }
}
