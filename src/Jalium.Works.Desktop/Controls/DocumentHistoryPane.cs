using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class DocumentHistoryPane : Control
{
    static DocumentHistoryPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(DocumentHistoryPane),
        new FrameworkPropertyMetadata(typeof(DocumentHistoryPane)));
}

internal sealed class DocumentHistoryView : Bindable, IAsyncDisposable
{
    private readonly WorksDocumentClient _client;
    private readonly Guid _documentId;
    private readonly CancellationTokenSource _lifetime;
    private readonly List<RemoteDocumentVersion> _versions = [];
    private readonly WorksCommand[] _actions;
    private RemoteDocumentHistory? _history;
    private RemoteDocumentComparison? _comparison;
    private RemoteRestoreRequest? _restore;
    private Task _pending = Task.CompletedTask;
    private string _versionName = "", _status = "";
    private long _target;
    private bool _busy, _closed;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DocumentHistoryView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(VersionRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ChangeRow))]
    internal DocumentHistoryView(WorksDocumentClient client, Guid documentId, string name, CancellationToken token)
    {
        _client = client;
        _documentId = documentId;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Name = name;
        Refresh = Action(RefreshAsync, () => true, "正在读取版本历史…");
        Earlier = Action(LoadEarlierAsync, () => _history?.NextBeforeRevision is not null, "正在读取较早版本…");
        SaveName = Action(SaveNameAsync, () => CanEdit && Selected is { } current && VersionName.Trim() != (current.Label ?? ""),
            "正在保存版本名称…");
        SetTarget = new(() =>
        {
            _target = Selected!.Revision;
            _comparison = null;
            SetStatus($"已将修订 {_target} 设为对照版本。");
            UpdateState();
        }, () => Available && Selected is { } row && row.Revision != _target);
        Compare = Action(CompareAsync, () => Selected is { } row && row.Revision != _target, "正在比较版本…");
        CompareSource = Action(CompareSourceAsync, () => Selected is not null && _history?.ConflictSource is not null, "正在比较原文档…");
        PrepareRestore = new(() =>
        {
            _restore = new(_history!.HeadRevision, Selected!.Revision, Guid.NewGuid());
            UpdateState();
        }, () => Available && CanEdit && _history is { } history && Selected is { } row && row.Revision != history.HeadRevision);
        ConfirmRestore = Action(RestoreAsync, () => CanEdit && _restore is not null, "正在恢复版本…");
        CancelRestore = new(() =>
        {
            _restore = null;
            UpdateState();
        }, () => Available && _restore is not null);
        _actions = [Refresh, Earlier, SaveName, SetTarget, Compare, CompareSource, PrepareRestore, ConfirmRestore, CancelRestore];
    }

    internal RemoteDocumentVersion? Selected { get; private set; }
    internal bool RestoreRequested { get; private set; }
    private bool Available => !_busy && !_closed;
    private bool CanEdit => _history?.Role is RemoteDocumentRole.Owner or RemoteDocumentRole.Editor && Selected is not null;
    public bool CanOpen => Available && Selected is not null;
    public bool FieldsEnabled => Available && CanEdit;
    public string Name { get; }
    public string Headline => _history is { } history ? $"当前修订 {history.HeadRevision} · {Permission(history.Role)}" : "";
    public VersionRow[] Rows { get; private set; } = [];
    public ChangeRow[] ChangeRows { get; private set; } = [];
    public string VersionName
    {
        get => _versionName;
        set { if (Set(ref _versionName, value ?? "")) SaveName.Requery(); }
    }
    public string Status => _status;
    public Visibility StatusVisible => UiState.Visible(Status.Length > 0);
    public Visibility EarlierVisible => UiState.Visible(_history?.NextBeforeRevision is not null);
    public Visibility SelectionVisible => UiState.Visible(Selected is not null);
    public Visibility EditorVisible => UiState.Visible(CanEdit);
    public Visibility RestoreVisible => UiState.Visible(_restore is not null);
    public Visibility CompareVisible => UiState.Visible(_comparison is not null);
    public Visibility ConflictVisible => UiState.Visible(_history?.ConflictSource is not null);
    public Visibility RestoreOriginVisible => UiState.Visible(Selected?.RestoredFrom is not null);
    public string SelectedHeading => Selected is { } version ? VersionHeading(version, _history?.HeadRevision) : "";
    public string SelectedTime => Selected is { } version ? TimeLabel(version) : "";
    public string RestoreOrigin => Selected is { RestoredFrom: { } source } version ? version.RestoredOverRevision is { } oldHead
        ? $"恢复自修订 {source} · 恢复前快照为修订 {oldHead}" : $"恢复自修订 {source}" : "";
    public string TargetHeading => $"对照版本 · 修订 {_target}";
    public string RestorePrompt => _restore is { } request
        ? $"从修订 {request.SourceRevision} 创建新的当前版本。修订 {request.BaseRevision} 将保留为恢复前快照，可再次恢复。" : "";
    public string ComparisonBefore => _comparison is { } comparison ? ComparedTitle(comparison.Before) : "";
    public string ComparisonAfter => _comparison is { } comparison ? ComparedTitle(comparison.After) : "";
    public string ComparisonSummary
    {
        get
        {
            if (_comparison is not { } comparison) return "";
            var differences = comparison.Comparison;
            if (comparison.SameArtifact) return "两版文件完全一致";
            return $"新增 {differences.Added} · 删除 {differences.Removed} · 修改 {differences.Modified} · 移动 {differences.Moved}" +
                (differences.DetailsTruncated ? $" · 显示前 {differences.Changes.Length} 项" : "");
        }
    }

    public WorksCommand Refresh { get; }
    public WorksCommand Earlier { get; }
    public WorksCommand SaveName { get; }
    public WorksCommand SetTarget { get; }
    public WorksCommand Compare { get; }
    public WorksCommand CompareSource { get; }
    public WorksCommand PrepareRestore { get; }
    public WorksCommand ConfirmRestore { get; }
    public WorksCommand CancelRestore { get; }

    private WorksCommand Action(Func<CancellationToken, Task> operation, Func<bool> enabled, string progress) =>
        new(() => _pending = RunAsync(operation, progress), () => Available && enabled());

    private async Task RunAsync(Func<CancellationToken, Task> operation, string progress)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        _busy = true;
        SetStatus(progress);
        UpdateState();
        try
        {
            await operation(timeout.Token);
            if (Status == progress) SetStatus("");
        }
        catch (WorksSdkException error) when (!_lifetime.IsCancellationRequested) { SetStatus(error.Diagnostic.Message); }
        catch (OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested) SetStatus("操作超时。可以再次尝试。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException)
        {
            if (!_lifetime.IsCancellationRequested) SetStatus("暂时无法完成版本操作，请检查服务连接后重试。");
        }
        finally
        {
            _busy = false;
            if (!_closed) UpdateState();
        }
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        var page = await _client.ListRecentVersionsAsync(_documentId, token: token);
        token.ThrowIfCancellationRequested();
        _history = page;
        _versions.Clear();
        _versions.AddRange(page.Versions);
        _target = page.HeadRevision;
        Rebuild(_versions.FirstOrDefault());
    }

    private async Task LoadEarlierAsync(CancellationToken token)
    {
        var page = await _client.ListRecentVersionsAsync(_documentId, _history!.NextBeforeRevision, token: token);
        token.ThrowIfCancellationRequested();
        bool advanced = page.HeadRevision != _history.HeadRevision;
        _history = page;
        _versions.AddRange(page.Versions);
        Rebuild(Selected, keepDraft: true);
        if (advanced) SetStatus("有更新的修订。刷新可查看较新版本。");
    }

    private async Task SaveNameAsync(CancellationToken token)
    {
        var selection = Selected!;
        string draft = VersionName;
        try
        {
            var updated = await _client.SetVersionLabelAsync(_documentId, selection.Revision,
                new(draft, selection.Label), token);
            token.ThrowIfCancellationRequested();
            ReplaceVersion(updated);
            SetStatus(updated.Label is null ? "已清除版本名称。" : "已保存版本名称。");
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "VERSION_LABEL_CONFLICT")
        {
            var page = await _client.ListRecentVersionsAsync(_documentId, selection.Revision + 1, 1, token);
            token.ThrowIfCancellationRequested();
            if (page.Versions is [var latest] && latest.Revision == selection.Revision)
            {
                ReplaceVersion(latest);
                VersionName = draft;
                SetStatus(latest.Label is { } label ? $"当前版本名称已改为「{label}」。请核对后再保存。"
                    : "当前版本名称已清除。请核对后再保存。");
            }
            else throw;
        }
    }

    private async Task CompareAsync(CancellationToken token) =>
        await CompareAsync(new(_documentId, Selected!.Revision), new(_documentId, _target), token);

    private async Task CompareSourceAsync(CancellationToken token)
    {
        var source = _history!.ConflictSource!;
        var original = await _client.GetAsync(source.DocumentId, token);
        await CompareAsync(new(source.DocumentId, original.CurrentVersion.Revision), new(_documentId, Selected!.Revision), token);
    }

    private async Task CompareAsync(RemoteRevisionReference before, RemoteRevisionReference after, CancellationToken token)
    {
        _comparison = null;
        ChangeRows = [];
        UpdateState();
        var result = await _client.CompareVersionsAsync(new(before, after), token);
        token.ThrowIfCancellationRequested();
        _comparison = result;
        ChangeRows = result.Comparison.Changes.Select(change => new ChangeRow(change)).ToArray();
        _restore = null;
        UpdateState();
    }

    private async Task RestoreAsync(CancellationToken token)
    {
        var request = _restore!;
        RestoreRequested = true;
        try
        {
            var restored = await _client.RestoreAsync(_documentId, request, token);
            token.ThrowIfCancellationRequested();
            _history = _history! with { HeadRevision = restored.Revision };
            _versions.Insert(0, restored);
            _target = restored.Revision;
            Rebuild(restored);
            SetStatus($"已恢复为修订 {restored.Revision}。修订 {request.BaseRevision} 已保留。");
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "REVISION_CONFLICT")
        {
            _restore = null;
            await RefreshAsync(token);
            SetStatus("服务中已有新修订。请核对当前版本后再确认恢复。");
        }
    }

    private void ReplaceVersion(RemoteDocumentVersion version)
    {
        _versions[_versions.FindIndex(item => item.Revision == version.Revision)] = version;
        Rebuild(version);
    }

    private void Rebuild(RemoteDocumentVersion? selection, bool keepDraft = false)
    {
        Rows = _versions.Select(version => new VersionRow(version, _history?.HeadRevision, Select, () => Available)).ToArray();
        Select(selection, keepDraft);
    }

    private void Select(RemoteDocumentVersion version) => Select(version, keepDraft: false);

    private void Select(RemoteDocumentVersion? selection, bool keepDraft)
    {
        if (!keepDraft)
        {
            _comparison = null;
            ChangeRows = [];
            _restore = null;
        }
        Selected = selection;
        if (!keepDraft) VersionName = selection?.Label ?? "";
        foreach (var row in Rows) row.IsCurrent = row.Version.Revision == selection?.Revision;
        UpdateState();
    }

    private void SetStatus(string text)
    {
        if (Set(ref _status, text, nameof(Status))) Notify(nameof(StatusVisible));
    }

    private void UpdateState()
    {
        foreach (string name in new[] { nameof(Headline), nameof(Rows), nameof(ChangeRows), nameof(EarlierVisible),
            nameof(SelectionVisible), nameof(EditorVisible), nameof(RestoreVisible), nameof(CompareVisible), nameof(ConflictVisible),
            nameof(SelectedHeading), nameof(SelectedTime), nameof(RestoreOrigin), nameof(RestoreOriginVisible), nameof(TargetHeading),
            nameof(RestorePrompt), nameof(ComparisonBefore), nameof(ComparisonAfter), nameof(ComparisonSummary),
            nameof(FieldsEnabled), nameof(CanOpen) })
            Notify(name);
        foreach (var command in _actions) command.Requery();
        foreach (var row in Rows) row.Open.Requery();
    }

    internal async Task StopAsync()
    {
        if (_closed) return;
        _closed = true;
        _lifetime.Cancel();
        await _pending;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _lifetime.Dispose();
    }

    private static string TimeLabel(RemoteDocumentVersion version) => version.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    private static string VersionHeading(RemoteDocumentVersion version, long? head) =>
        $"修订 {version.Revision}" + (head == version.Revision ? " · 当前" : "") + (version.Label is { } label ? $" · {label}" : "");

    private string ComparedTitle(RemoteComparedVersion version) =>
        $"{(version.DocumentId == _documentId ? Name : version.DocumentName)} · {VersionHeading(version.Version, null)}";

    private static string Permission(RemoteDocumentRole role) => role switch
    {
        RemoteDocumentRole.Owner => "所有者", RemoteDocumentRole.Editor => "可编辑", _ => "只读权限"
    };

    internal sealed class VersionRow(RemoteDocumentVersion version, long? head, Action<RemoteDocumentVersion> select, Func<bool> canSelect) : Bindable
    {
        private bool _current;
        internal RemoteDocumentVersion Version => version;
        public string Title => version.Label ?? $"修订 {version.Revision}";
        public string Detail => (version.Label is not null ? $"修订 {version.Revision} · " : "") + TimeLabel(version);
        public string AccessibleName => "选择" + VersionHeading(version, head);
        public string Badge => version.Revision == head ? "当前" : version.RestoredFrom is not null ? "恢复" : "";
        public Visibility BadgeVisible => UiState.Visible(Badge.Length > 0);
        public bool IsCurrent { get => _current; internal set => Set(ref _current, value); }
        public WorksCommand Open { get; } = new(() => select(version), canSelect);
    }

    internal sealed class ChangeRow(DocumentChange change)
    {
        public string Action => change.Kind switch
        {
            DocumentChangeKind.Added => "新增", DocumentChangeKind.Removed => "删除", DocumentChangeKind.Moved => "移动", _ => "修改"
        };
        public string Location => change.Location;
        public string Detail => change.Detail ?? "";
        public Visibility DetailVisible => UiState.Visible(change.Detail is not null);
        public string Before => change.Before ?? "—";
        public string After => change.After ?? "—";
        public Visibility ValuesVisible => UiState.Visible(change.Before is not null || change.After is not null);
    }
}
