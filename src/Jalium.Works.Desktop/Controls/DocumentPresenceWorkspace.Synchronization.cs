using System.Net.Http;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.UI.Threading;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class DocumentPresenceWorkspace
{
    private static readonly TimeSpan EditDelay = TimeSpan.FromMilliseconds(850);
    private Task _synchronization = Task.CompletedTask;
    private long _observedWorkingRevision = -1;
    private DateTimeOffset _lastEdit;
    private DateTimeOffset _nextSync;
    private bool _undoHistoryTrimmed;

    public WorksCommand ToggleSynchronization { get; }
    public Visibility SynchronizationVisibility => UiState.Visible(_tab.Document.SharedStorage is not null);
    public bool IsSynchronizingAutomatically => _tab.Document.SharedStorage?.AutomaticSynchronization == true;
    public string SynchronizationAction => IsSynchronizingAutomatically ? "暂停" : "开启";
    public string SynchronizationActionName => IsSynchronizingAutomatically ? "暂停实时同步" : "开启实时同步";
    public string SynchronizationStatus
    {
        get
        {
            if (_tab.Document.SharedStorage is not { } storage || !storage.AutomaticSynchronization) return "手动提交";
            if (storage.Draft.HasConflict) return "等待处理冲突";
            if (!storage.IsConnected) return "等待重新连接";
            if (storage.IsTransferring) return "正在同步修订…";
            if (storage.NeedsAttention) return "等待重试";
            return _undoHistoryTrimmed ? "已同步 · 部分旧撤销与新修订不兼容" : $"已开启 · 修订 {storage.Draft.BaseRevision}";
        }
    }

    private void SetSynchronization()
    {
        if (_tab.Document.SharedStorage is not { } storage) return;
        storage.AutomaticSynchronization = !storage.AutomaticSynchronization;
        _observedWorkingRevision = -1;
        _nextSync = default;
        _undoHistoryTrimmed = false;
        _tab.Document.RefreshStorageViews();
        Tick(null, EventArgs.Empty);
    }

    internal void NotifySynchronizationState()
    {
        Notify(nameof(IsSynchronizingAutomatically));
        Notify(nameof(SynchronizationAction));
        Notify(nameof(SynchronizationActionName));
        Notify(nameof(SynchronizationStatus));
        Notify(nameof(SynchronizationVisibility));
        ToggleSynchronization.Requery();
    }

    private bool CanExchangeEdits(SharedDocumentStorage storage) =>
        !_closed && storage.AutomaticSynchronization && !storage.Draft.HasConflict && storage.IsConnected &&
        _tab.Document.IsPrimaryView(_tab) && _tab.Workspace.CanSynchronizeSharedTab(_tab) &&
        !InputMethod.IsComposing && Mouse.Captured is null && _tab.Document.Views.All(view => !view.Editor.HasPendingInput);

    private void ScheduleSynchronization()
    {
        if (!_synchronization.IsCompleted || _tab.Document.SharedStorage is not { IsTransferring: false } storage ||
            !CanExchangeEdits(storage))
            return;

        var now = DateTimeOffset.UtcNow;
        long local = _tab.Session.Snapshot.Revision;
        if (local != _observedWorkingRevision)
        {
            _observedWorkingRevision = local;
            _lastEdit = now;
        }
        bool changed = storage.HasChanges(_tab.Session);
        bool remoteAdvanced = _snapshot is { } remote && remote.Revision > storage.Draft.BaseRevision;
        if (now < _nextSync || (changed ? now - _lastEdit < EditDelay : !remoteAdvanced && !storage.NeedsAttention))
            return;
        _synchronization = SynchronizeAsync(storage);
    }

    private async Task SynchronizeAsync(SharedDocumentStorage storage)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        request.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var result = await storage.SynchronizeAsync(_tab.Session, Adopt, _tab.Document.RefreshStorageViews, request.Token);
            if (result is { UndoHistoryTrimmed: true }) _undoHistoryTrimmed = true;
            _nextSync = default;
            if (result is not null) RefreshSurface();
        }
        catch (Exception error) when (error is WorksSdkException or HttpRequestException or IOException or
            OperationCanceledException or InvalidDataException or InvalidOperationException)
        {
            _nextSync = DateTimeOffset.UtcNow.AddSeconds(4);
        }
        finally
        {
            if (!_closed) NotifySynchronizationState();
        }

        async Task<bool?> Adopt(Func<bool> apply, CancellationToken token) =>
            await _tab.Frame.Dispatcher.InvokeAsync<bool?>(() => CanExchangeEdits(storage) ? apply() : null,
                DispatcherPriority.Background, token);
    }
}
