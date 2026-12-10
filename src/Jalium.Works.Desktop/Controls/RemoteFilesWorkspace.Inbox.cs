using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class NotificationInboxPane : Control
{
    static NotificationInboxPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(NotificationInboxPane),
        new FrameworkPropertyMetadata(typeof(NotificationInboxPane)));
}

internal sealed partial class RemoteFilesWorkspace
{
    private readonly Func<Stream, string, RemoteDocumentVersion, CancellationToken, Task> _openConflictCopy;

    private sealed partial class View
    {
        private async Task OpenInboxAsync(CancellationToken token)
        {
            if (_http is not { } connection || _documents is not { } documents || Window.GetWindow(_owner) is not WorksWindow window) return;
            var client = new WorksInboxClient(connection, _shareCredentials);
            await using var inbox = new NotificationInboxView(client, token);
            var dialog = new ContentDialog
            {
                Title = "通知收件箱", Content = new NotificationInboxPane { DataContext = inbox },
                Width = Math.Min(768, Math.Max(420, window.ActualWidth - 52)),
                PrimaryButtonText = "打开相关修订", CloseButtonText = "关闭", IsPrimaryButtonEnabled = false
            };
            void EnableOpen(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName != nameof(NotificationInboxView.CanOpen)) return;
                dialog.IsPrimaryButtonEnabled = inbox.CanOpen;
                dialog.PrimaryButtonText = inbox.Selected?.Item switch
                {
                    { Kind: RemoteInboxEventKind.SyncConflict, Conflict.Kind: RemoteSyncConflictKind.OfflineCopy } => "编辑冲突副本",
                    { Kind: RemoteInboxEventKind.SyncConflict, Conflict.Kind: RemoteSyncConflictKind.SharedMerge } => "打开冲突时的修订",
                    { ApprovalId: not null } => "查看审批",
                    { ReviewTaskId: not null } => "查看审阅任务",
                    _ => "打开相关修订"
                };
            }
            inbox.PropertyChanged += EnableOpen;
            dialog.Opened += (_, _) => inbox.Refresh.Execute(null);
            using var closeWithWorkspace = token.Register(() => _ = _owner.Dispatcher.BeginInvoke(dialog.Hide));
            ContentDialogResult result;
            try { result = await window.ShowContentDialogAsync(dialog); }
            finally { inbox.PropertyChanged -= EnableOpen; }

            if (result != ContentDialogResult.Primary || inbox.Selected is not { Item: var item }) return;
            if (item.Kind == RemoteInboxEventKind.SyncConflict)
                await OpenSyncConflictAsync(documents, item, token);
            else if (item.ApprovalId is { } approvalId)
            {
                if (!await OpenApprovalsAsync(item.DocumentId, token, approvalId)) return;
            }
            else if (item.ReviewTaskId is { } taskId)
            {
                if (!await OpenReviewTasksAsync(token, taskId)) return;
            }
            else await OpenReviewRevisionAsync(documents, item.DocumentId, item.DocumentName, item.Revision, token);

            if (!item.IsRead)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(OperationTimeout);
                await client.MarkReadAsync(new(Ids: [item.Id]), timeout.Token);
            }
        }

        private async Task OpenSyncConflictAsync(WorksDocumentClient documents, RemoteInboxItem item, CancellationToken token)
        {
            if (item.Conflict is not { BaseRevision: >= 0 } conflict || conflict.ComparedRevision <= conflict.BaseRevision)
                throw new InvalidDataException("通知缺少有效的冲突修订。");
            if (conflict.Kind == RemoteSyncConflictKind.SharedMerge && item.Revision == conflict.ComparedRevision)
            {
                await OpenReviewRevisionAsync(documents, item.DocumentId, item.DocumentName, item.Revision, token);
                return;
            }
            if (conflict.Kind != RemoteSyncConflictKind.OfflineCopy || item.Revision != 0)
                throw new InvalidDataException("通知中的冲突类型或修订无效。");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(OperationTimeout);
            var branch = await ReadStoredRevisionAsync(documents, item.DocumentId, item.Revision, timeout.Token);
            if (branch.Format != DocumentFormat.Works || branch.ConflictOf is null || branch.ConflictBaseRevision != conflict.BaseRevision)
                throw new InvalidDataException("找不到与通知对应的冲突副本。");

            using var content = new MemoryStream((int)branch.Bytes);
            await DownloadVerifiedAsync(documents, item.DocumentId, branch, content, timeout.Token);
            await _owner._openConflictCopy(content, item.DocumentName, branch, timeout.Token);
        }
    }
}

internal sealed class NotificationInboxView : Bindable, IAsyncDisposable
{
    private readonly WorksInboxClient _client;
    private readonly CancellationTokenSource _lifetime;
    private RemoteInboxSnapshot? _snapshot;
    private Task? _operation;
    private InboxRow? _selected;
    private long _preferencesVersion;
    private RemoteInboxPreferences _loadedPreferences = new();
    private bool _documentShares = true, _reviewMentions = true, _reviewTasks = true, _approvals = true, _syncConflicts = true, _quiet, _busy;
    private string _status = "";

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NotificationInboxView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(InboxRow))]
    public NotificationInboxView(WorksInboxClient client, CancellationToken token)
    {
        _client = client;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Refresh = Command(async ct => Show(await _client.GetAsync(ct), loadPreferences: true));
        MarkAll = Command(ct => MarkReadAsync(new(All: true), ct), () => _snapshot?.UnreadCount > 0);
        MarkSelected = Command(ct => MarkReadAsync(new(Ids: [Selected!.Item.Id]), ct), () => Selected?.Item.IsRead == false);
        Save = Command(SaveAsync, () => _snapshot is not null && HasPreferenceChange);
    }

    public InboxRow[] Rows { get; private set; } = [];
    public InboxRow? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Notify(nameof(CanOpen));
            Notify(nameof(ConflictGuidance));
            Notify(nameof(ConflictGuidanceVisibility));
            MarkSelected.Requery();
        }
    }
    public bool CanOpen => !_busy && Selected is not null;
    public string ConflictGuidance => Selected?.Item.Conflict?.Kind switch
    {
        RemoteSyncConflictKind.OfflineCopy => "打开后可独立编辑并另存到本机。",
        RemoteSyncConflictKind.SharedMerge => "要继续处理未同步的修改，请在保存草稿的设备打开该共享文档。",
        _ => ""
    };
    public Visibility ConflictGuidanceVisibility => UiState.Visible(ConflictGuidance.Length > 0);
    public Visibility EmptyVisibility => UiState.Visible(_snapshot is { Items.IsEmpty: true });
    public string Summary => _snapshot is { } page ? $"{page.UnreadCount} 条未读" : "正在读取通知";
    public string QuietStatus => _snapshot?.Preferences.QuietUntil is { } until
        ? $"免打扰至 {until.ToLocalTime():MM-dd HH:mm}" : "接收通知中";
    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool DocumentShares { get => _documentShares; set { if (Set(ref _documentShares, value)) Save.Requery(); } }
    public bool ReviewMentions { get => _reviewMentions; set { if (Set(ref _reviewMentions, value)) Save.Requery(); } }
    public bool ReviewTasks { get => _reviewTasks; set { if (Set(ref _reviewTasks, value)) Save.Requery(); } }
    public bool Approvals { get => _approvals; set { if (Set(ref _approvals, value)) Save.Requery(); } }
    public bool SyncConflicts { get => _syncConflicts; set { if (Set(ref _syncConflicts, value)) Save.Requery(); } }
    public bool Quiet { get => _quiet; set { if (Set(ref _quiet, value)) Save.Requery(); } }

    public WorksCommand Refresh { get; }
    public WorksCommand MarkAll { get; }
    public WorksCommand MarkSelected { get; }
    public WorksCommand Save { get; }

    private bool HasPreferenceChange => DocumentShares != _loadedPreferences.DocumentShares ||
        ReviewMentions != _loadedPreferences.ReviewMentions || ReviewTasks != _loadedPreferences.ReviewTasks ||
        Approvals != _loadedPreferences.Approvals || SyncConflicts != _loadedPreferences.SyncConflicts ||
        Quiet != _loadedPreferences.QuietUntil.HasValue;

    private WorksCommand Command(Func<CancellationToken, Task> action, Func<bool>? enabled = null) =>
        new(() => _operation = RunAsync(action), () => !_busy && !_lifetime.IsCancellationRequested && (enabled?.Invoke() ?? true));

    private async Task MarkReadAsync(RemoteInboxReadRequest request, CancellationToken token)
    {
        Show(await _client.MarkReadAsync(request, token), loadPreferences: false);
        Status = "已更新阅读状态。";
    }

    private async Task SaveAsync(CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? until = Quiet ? _loadedPreferences.QuietUntil > now ? _loadedPreferences.QuietUntil : now.AddHours(1) : null;
        var preferences = new RemoteInboxPreferences(DocumentShares, ReviewMentions, until, ReviewTasks, Approvals, SyncConflicts);
        Show(await _client.SetPreferencesAsync(new(_preferencesVersion, preferences), token), loadPreferences: true);
        Status = "通知偏好已保存。";
    }

    private void Show(RemoteInboxSnapshot page, bool loadPreferences)
    {
        var current = Selected?.Item.Id;
        _snapshot = page;
        if (loadPreferences)
        {
            _loadedPreferences = page.Preferences;
            _preferencesVersion = page.PreferencesVersion;
            DocumentShares = page.Preferences.DocumentShares;
            ReviewMentions = page.Preferences.ReviewMentions;
            ReviewTasks = page.Preferences.ReviewTasks;
            Approvals = page.Preferences.Approvals;
            SyncConflicts = page.Preferences.SyncConflicts;
            Quiet = page.Preferences.QuietUntil.HasValue;
        }
        Rows = [.. page.Items.Select(item => new InboxRow(item))];
        Notify(nameof(Rows));
        Selected = Rows.FirstOrDefault(row => row.Item.Id == current) ?? Rows.FirstOrDefault();
        Notify(nameof(Summary));
        Notify(nameof(QuietStatus));
        Notify(nameof(EmptyVisibility));
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        _busy = true;
        Status = "";
        Requery();
        try { await action(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (WorksSdkException error) { Status = error.Diagnostic.Message; }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
        { Status = "连接中断。可刷新通知后继续。"; }
        finally { _busy = false; Requery(); }
    }

    private void Requery()
    {
        Refresh.Requery();
        MarkAll.Requery();
        MarkSelected.Requery();
        Save.Requery();
        Notify(nameof(CanOpen));
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        if (_operation is not null) await _operation;
        _lifetime.Dispose();
    }

    internal sealed record InboxRow(RemoteInboxItem Item)
    {
        public string Title => Item.DocumentName;
        public string Detail => Item.Conflict is { } conflict
            ? $"基线 {conflict.BaseRevision} · 服务修订 {conflict.ComparedRevision} · {Item.CreatedAt.ToLocalTime():MM-dd HH:mm}"
            : $"{Item.Sender} · {Item.CreatedAt.ToLocalTime():MM-dd HH:mm}";
        public string EventLabel => Item.Kind switch
        {
            RemoteInboxEventKind.ReviewMention => "在批注中提及你",
            RemoteInboxEventKind.ReviewTaskAssigned => "向你分派了审阅任务",
            RemoteInboxEventKind.ApprovalRequested => "请你审批此修订",
            RemoteInboxEventKind.ApprovalDecided => "审批结果已更新",
            RemoteInboxEventKind.SyncConflict => Item.Conflict?.Kind switch
            {
                RemoteSyncConflictKind.OfflineCopy => "离线修改已保存为冲突副本",
                RemoteSyncConflictKind.SharedMerge => "共享修改与服务修订冲突",
                _ => "同步冲突"
            },
            _ => "与你分享了文档"
        };
        public string AccessibleName => $"{Title}，{EventLabel}，{Detail}，{(Item.IsRead ? "已读" : "未读")}";
        public Visibility Unread => UiState.Visible(!Item.IsRead);
    }
}
