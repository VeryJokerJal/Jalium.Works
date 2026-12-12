using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.UI.Threading;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class PresencePane : Control
{
    static PresencePane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PresencePane),
        new FrameworkPropertyMetadata(typeof(PresencePane)));
}

internal sealed partial class DocumentPresenceWorkspace : Bindable
{
    private readonly DocumentTab _tab;
    private readonly IWorksPresenceSurface? _surface;
    private readonly DispatcherTimer _clock;
    private readonly CancellationTokenSource _lifetime = new();
    private SharedDocumentConnection? _connection;
    private Task _exchange = Task.CompletedTask;
    private Guid _connectionId = Guid.NewGuid();
    private long _sequence;
    private bool _shareSelection, _closed;
    private RemotePresenceSnapshot? _snapshot;
    private WorksServiceCircuit _presenceRecovery = new();
    private WorksCircuitState _lastSyncState;
    private string _status = "正在连接…";
    private PresenceRow[] _rows = [];

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DocumentPresenceWorkspace))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PresenceRow))]
    internal DocumentPresenceWorkspace(DocumentTab tab)
    {
        _tab = tab;
        _surface = tab.Editor as IWorksPresenceSurface;
        _shareSelection = tab.Document.SharedStorage is not null || tab.Document.SharedReview is not null;
        ToggleMode = new(() =>
        {
            _shareSelection = !_shareSelection;
            Notify(nameof(ModeAction));
            Notify(nameof(CurrentMode));
            Tick(null, EventArgs.Empty);
        }, () => !Offline && Access is (RemoteLinkAccess.Comment or RemoteLinkAccess.Edit));
        RetryPresence = new(() =>
        {
            _presenceRecovery.Resume();
            Clear("正在重新加入…");
            Tick(null, EventArgs.Empty);
        }, () => !Offline && _presenceRecovery.Snapshot.State == WorksCircuitState.Paused);
        ToggleOffline = new(SetOffline, () => _tab.Document.SharedStorage is { IsConnected: true, IsTransferring: false });
        ToggleSynchronization = new(SetSynchronization, () => _tab.Document.SharedStorage is { Offline: false } storage &&
            (storage.AutomaticSynchronization || storage.IsConnected && !storage.Draft.HasConflict));
        _clock = new DispatcherTimer(DispatcherPriority.Background, tab.Frame.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += Tick;
        _clock.Start();
    }

    public string Header => _snapshot is { } snapshot ? $"协作 · {snapshot.Participants.Length}" : "协作";
    public string Status
    {
        get => _status;
        private set
        {
            if (Set(ref _status, value)) Notify(nameof(StatusVisibility));
        }
    }
    public Visibility StatusVisibility => UiState.Visible(Status.Length != 0);
    public string PanelTitle => Offline ? "离线编辑" : "在线协作者";
    public string CurrentMode => Offline ? "仅在此设备保存草稿" : IsPublishing ? "共享选区" : "观看模式";
    public string ModeAction => IsPublishing ? "切换到观看" : "共享我的选区";
    public Visibility ModeVisibility => UiState.Visible(!Offline && Access is (RemoteLinkAccess.Comment or RemoteLinkAccess.Edit));
    public PresenceRow[] Rows
    {
        get => _rows;
        private set => Set(ref _rows, value);
    }
    public WorksCommand ToggleMode { get; }
    public WorksCommand RetryPresence { get; }
    public Visibility RetryPresenceVisibility => UiState.Visible(RetryPresence.CanExecute(null));
    private bool Offline => _tab.Document.SharedStorage?.Offline == true;

    private RemoteLinkAccess? Access => _tab.Document.PresenceConnection?.Session.Document.Access;
    private bool IsPublishing => _shareSelection && Access is RemoteLinkAccess.Edit or RemoteLinkAccess.Comment;

    private void Tick(object? sender, EventArgs args)
    {
        if (_closed) return;
        ScheduleSynchronization();
        var state = _tab.Document.SharedStorage?.SyncState.State ?? WorksCircuitState.Ready;
        if (_lastSyncState != state)
        {
            _lastSyncState = state;
            _tab.RefreshStorageState();
        }
        var connection = Offline ? null : _tab.Document.PresenceConnection;
        if (!ReferenceEquals(connection, _connection))
        {
            _connection = connection;
            _presenceRecovery = new();
            _connectionId = Guid.NewGuid();
            _sequence = 0;
            Clear(Offline ? "选区共享已暂停" : connection is null ? "协作未连接" : "正在连接…");
        }
        if (connection is null || !_exchange.IsCompleted || !_presenceRecovery.Snapshot.CanAttempt) return;

        var (revision, location) = Capture();
        _exchange = ExchangeAsync(connection, new(_connectionId, _sequence,
            IsPublishing ? RemotePresenceMode.Active : RemotePresenceMode.Watching, revision, location));
    }

    private (long? Revision, RemotePresenceLocation? Location) Capture()
    {
        if (!IsPublishing || !_tab.Editor.IsVisible) return default;
        if (_tab.Document.SharedStorage is { } storage)
        {
            if (storage.HasChanges(_tab.Session) || storage.Draft.HasConflict) return default;
            return (storage.Draft.BaseRevision, _surface?.CapturePresenceLocation());
        }
        return _tab.Document.SharedReview is { } review ? review.PresencePosition() : default;
    }

    private async Task ExchangeAsync(SharedDocumentConnection connection, RemotePresencePulse pulse)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        request.CancelAfter(TimeSpan.FromSeconds(5));
        RemotePresenceSnapshot? snapshot = null;
        string? code = null;
        try
        {
            snapshot = await _presenceRecovery.ExecuteAsync(_ => connection.UseAsync((session, token) => session.PulsePresenceAsync(
                session.Document.IsCapacityReadOnly
                    ? pulse with { Mode = RemotePresenceMode.Watching, Revision = null, Location = null }
                    : pulse, token),
                request.Token), _lifetime.Token).ConfigureAwait(false);
        }
        catch (WorksSdkException error) { code = error.Diagnostic.Code; }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            code = "DISCONNECTED";
        }

        if (_lifetime.IsCancellationRequested) return;
        try
        {
            await _tab.Frame.Dispatcher.InvokeAsync(() =>
            {
                if (_closed || Offline || pulse.ConnectionId != _connectionId ||
                    !ReferenceEquals(connection, _tab.Document.PresenceConnection)) return;
                if (snapshot is not null)
                {
                    _sequence++;
                    Show(snapshot);
                }
                else if (code == "PRESENCE_EXPIRED")
                {
                    _connectionId = Guid.NewGuid();
                    _sequence = 0;
                    Clear(_presenceRecovery.Snapshot.State == WorksCircuitState.Paused ? "协作会话已暂停" : "正在重新加入…");
                }
                else
                {
                    if (_presenceRecovery.Snapshot.CanAttempt) _presenceRecovery.Pause();
                    Clear(code switch
                    {
                        "SHARE_UNAVAILABLE" or "SHARE_PERMISSION_DENIED" => "协作权限已失效",
                        "SHARE_CAPACITY_FULL" => "可用协作名额已满 · 等待重新加入",
                        "PRESENCE_FULL" => "协作面板人数已达上限",
                        _ => _presenceRecovery.Snapshot.State == WorksCircuitState.Paused
                            ? "在线状态已暂停，文档仍可编辑。" : "协作连接暂不可用，稍后将重试。"
                    });
                }
            });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private void Show(RemotePresenceSnapshot snapshot)
    {
        _snapshot = snapshot;
        var peers = snapshot.Participants.Where(peer => peer.Id != snapshot.SelfId).ToArray();
        bool canLocate = PreviewMatches(snapshot.Revision);
        var rows = peers.Select(peer =>
        {
            var spot = canLocate ? peer.Location : null;
            var target = spot is not null ? _surface?.DescribePresenceLocation(spot) : null;
            return new PresenceRow(peer.Id, peer.Label, ModeText(peer), PresenceVisual.Ink(peer.Color),
                target ?? DescribePreviewLocation(spot), target is not null, new(() => Locate(peer), () => target is not null));
        }).ToArray();
        if (!SameRows(Rows, rows)) Rows = rows;
        Status = _tab.Document.PresenceConnection?.Session.Document.IsCapacityReadOnly == true
            ? "当前协作名额已满 · 只读访问"
            : CurrentRevision is { } revision && revision < snapshot.Revision
                ? $"服务已有修订 {snapshot.Revision}" : snapshot.Participants.Length <= 1 ? "暂无其他协作者" : "";
        NotifyState();
        RefreshSurface();
    }

    internal void RefreshSurface()
    {
        if (_closed || _surface is null) return;
        var snapshot = _snapshot;
        _surface.ShowPresencePeers(snapshot is not null && PreviewMatches(snapshot.Revision)
            ? snapshot.Participants.Where(peer => peer.Id != snapshot.SelfId && peer.Location is not null).ToArray()
            : []);
    }

    private void Locate(RemotePresenceParticipant selected)
    {
        if (_snapshot is { } state && PreviewMatches(state.Revision) &&
            state.Participants.FirstOrDefault(peer => peer.Id == selected.Id)?.Location is { } location)
            _surface?.LocatePresence(location);
    }

    private long? CurrentRevision =>
        _tab.Document.SharedStorage?.Draft.BaseRevision ?? _tab.Document.SharedPreview?.Revision;

    private bool PreviewMatches(long revision) => CurrentRevision == revision &&
        (_tab.Document.SharedStorage is not { } storage || !storage.HasChanges(_tab.Session));

    private void Clear(string status)
    {
        _snapshot = null;
        if (Rows.Length != 0) Rows = [];
        Status = status;
        NotifyState();
        RefreshSurface();
    }

    private void NotifyState()
    {
        Notify(nameof(Header));
        Notify(nameof(PanelTitle));
        Notify(nameof(CurrentMode));
        Notify(nameof(ModeAction));
        Notify(nameof(ModeVisibility));
        Notify(nameof(RetryPresenceVisibility));
        RetryPresence.Requery();
        ToggleMode.Requery();
        NotifySynchronizationState();
    }

    private static string? DescribePreviewLocation(RemotePresenceLocation? location) => location switch
    {
        RemoteTextPresence text when text.StartParagraph == text.EndParagraph && text.StartOffset == text.EndOffset =>
            $"文字光标 · 字符 {text.CaretOffset + 1}",
        RemoteTextPresence text when text.StartParagraph == text.EndParagraph => $"文字选区 · {text.EndOffset - text.StartOffset} 字符",
        RemoteTextPresence => "跨段落选区",
        RemoteCellPresence cells when cells.HasValidBounds() => cells.Top == cells.Bottom && cells.Left == cells.Right
            ? $"{new CellAddress(cells.Top, cells.Left)}"
            : $"{new CellAddress(cells.Top, cells.Left)}:{new CellAddress(cells.Bottom, cells.Right)}",
        RemoteSlidePresence slide => slide.ObjectIds.Length == 0 ? "幻灯片" : $"幻灯片 · {slide.ObjectIds.Length} 个对象",
        RemotePagePresence page => $"第 {page.PageNumber} 页",
        _ => null
    };

    private static string ModeText(RemotePresenceParticipant peer) => peer.Mode == RemotePresenceMode.Watching ? "观看"
        : peer.Access == RemoteLinkAccess.Comment ? "审阅" : "编辑";

    private static bool SameRows(PresenceRow[] left, PresenceRow[] right) => left.Length == right.Length &&
        left.Zip(right).All(pair => pair.First.Id == pair.Second.Id && pair.First.Mode == pair.Second.Mode &&
            pair.First.LocationLabel == pair.Second.LocationLabel && pair.First.CanLocate == pair.Second.CanLocate);

    internal async Task CloseAsync()
    {
        if (_closed) return;
        _closed = true;
        _clock.Stop();
        _clock.Tick -= Tick;
        _lifetime.Cancel();
        _surface?.ShowPresencePeers([]);
        try
        {
            await Task.WhenAll(_exchange, _synchronization).ConfigureAwait(false);
            if (_connection is { } connection)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await connection.Session.LeavePresenceAsync(_connectionId, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is WorksSdkException or HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException) { }
        finally { _lifetime.Dispose(); }
    }

    internal sealed record PresenceRow(Guid Id, string Label, string Mode, Brush Color, string? LocationLabel,
        bool CanLocate, WorksCommand Locate)
    {
        public Visibility LocationVisibility => UiState.Visible(LocationLabel is not null);
        public Visibility LocateVisibility => UiState.Visible(CanLocate);
    }
}
