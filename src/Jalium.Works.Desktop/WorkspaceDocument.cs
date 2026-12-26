using Jalium.Works.Engine;
using Jalium.Works.Excel;

namespace Jalium.Works.Desktop;

internal sealed record SharedDocumentPreview(SharedDocumentConnection Connection, long Revision, SharedReviewWorkspace? Review);

internal sealed class WorkspaceDocument(DocumentSession session, string title, string recoveryPath)
{
    private readonly List<DocumentTab> _views = [];
    private bool _busy, _scrollLinked;

    internal DocumentSession Session { get; } = session;
    internal WorkspaceFileOrigin? Origin { get; init; }
    // Store a short location label only. The result snippet and search query stay with the search surface.
    internal string? SearchLocationLabel { get; init; }
    internal SharedDocumentStorage? SharedStorage { get; init; }
    internal OfflineDocumentStorage? OfflineStorage { get; init; }
    internal SharedDocumentPreview? SharedPreview { get; init; }
    internal SharedReviewWorkspace? SharedReview => SharedPreview?.Review;
    internal SharedDocumentConnection? PresenceConnection => SharedStorage?.Connection ?? SharedPreview?.Connection;
    internal string Title { get; private set; } = title;
    internal string RecoveryPath { get; } = recoveryPath;
    internal bool LocalSaveFailed { get; set; }
    internal long RecoveryRevision { get; set; } = -1;
    internal WorkbookDocument? RecoveryWorkbookView { get; set; }
    internal IEnumerable<DocumentTab> Views => _views.Where(tab => !tab.Workspace.CloseCommitted);
    internal bool IsPrimaryView(DocumentTab tab) => ReferenceEquals(_views.FirstOrDefault(), tab);

    internal bool Busy
    {
        get => _busy;
        set
        {
            if (_busy == value) return;
            _busy = value;
            foreach (var tab in _views) tab.RefreshBusy();
        }
    }

    internal void Attach(DocumentTab tab)
    {
        _views.Add(tab);
        if (tab.Editor is ExcelEditor editor) editor.WorkbookViewportScrolled += ViewportScrolled;
        RefreshViews();
    }

    internal void Release(DocumentTab tab, Task leavePresence)
    {
        if (!_views.Remove(tab)) return;
        if (tab.Editor is ExcelEditor editor) editor.WorkbookViewportScrolled -= ViewportScrolled;
        if (_views.Count == 0)
        {
            Session.EndWorkbookMoves();
            SharedReview?.Dispose();
            if (SharedStorage is not null || SharedPreview is not null) _ = CloseSharedConnectionAsync(leavePresence);
        }
        RefreshViews();
    }

    private async Task CloseSharedConnectionAsync(Task leavePresence)
    {
        try { await leavePresence; }
        finally
        {
            SharedStorage?.Dispose();
            SharedPreview?.Connection.Dispose();
        }
    }

    internal string ViewTitle(DocumentTab tab)
    {
        var views = Views.ToList();
        int index = views.IndexOf(tab);
        return views.Count > 1 && index >= 0 ? $"{Title} · 窗口 {index + 1}" : Title;
    }

    internal void Rename(string title)
    {
        Title = title;
        RefreshViews();
    }

    internal bool TryCommitInput() => Views.ToArray().All(tab => tab.Editor.TryCommitPendingInput());

    internal void RefreshStorageViews()
    {
        foreach (var tab in Views) tab.RefreshStorageState();
    }

    internal void FinishRecoveryOnClose()
    {
        if (SharedStorage is null || SharedStorage.DiscardOnClose) File.Delete(RecoveryPath);
    }

    internal void CaptureWorkbookBounds()
    {
        if (Session.Snapshot.Document is not WorkbookDocument || !Views.Skip(1).Any()) return;
        foreach (var tab in Views)
            if (tab.Workspace.Window.CaptureWorkbookWindowBounds() is { } bounds)
                Session.SetWorkbookWindowBounds(tab.ScopedWorkbookWindowId, bounds);
    }

    internal void ToggleScrollLink()
    {
        if (!Views.Skip(1).Any()) return;
        _scrollLinked = !_scrollLinked;
        RefreshViews();
    }

    private void RefreshViews()
    {
        var views = Views.ToArray();
        if (views.Length < 2) _scrollLinked = false;
        foreach (var tab in views)
        {
            tab.RefreshViewTitle();
            if (tab.Editor is ExcelEditor editor)
                editor.SetWorkbookWindowCommands(tab.NewWorkbookWindowCommand, tab.LinkWorkbookScrollCommand, _scrollLinked);
            tab.RequeryWorkbookWindows();
        }
    }

    private void ViewportScrolled(object? sender, WorkbookScrollDelta delta)
    {
        if (!_scrollLinked) return;
        foreach (var tab in Views)
            if (tab.IsCurrent && tab.Editor is ExcelEditor editor && !ReferenceEquals(editor, sender))
                editor.ScrollWorkbookViewport(delta.Rows, delta.Columns);
    }
}
