using Jalium.UI;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    internal IReadOnlyList<WorkspaceModel> Windows => _group.Windows;

    internal bool CanMoveTab(DocumentTab tab) => _initialized && !_group.IsChangingWindows && !_window.IsClosingWorkspace &&
        !tab.Busy && !_closingTabs.Contains(tab) && Tabs.Contains(tab);

    internal bool CanReceiveTab => _initialized && !_group.IsChangingWindows && !_window.IsClosingWorkspace &&
        Tabs.Count < MaximumTabs;

    internal Task ReorderTabAsync(DocumentTab tab, int destination)
    {
        if (!CanMoveTab(tab) || destination < 0 || destination >= Tabs.Count)
            return Task.CompletedTask;
        int source = Tabs.IndexOf(tab);
        if (source == destination) return Task.CompletedTask;

        Tabs.Move(source, destination);
        DismissTabMenu();
        _window.RevealTab(tab, restoreFocus: true);
        return PersistAsync();
    }

    internal Task DetachTabAsync(DocumentTab tab, Point? windowPosition, Point? grabOffset = null)
    {
        if (!CanMoveTab(tab) || !tab.Editor.TryCommitPendingInput())
            return Task.CompletedTask;

        bool closeSource = IsLastTabInDetachedEditor(tab);
        var destination = new WorksWindow(_group);
        try
        {
            destination.PlaceDetachedWindow(_window, windowPosition, grabOffset);
            TransferTab(tab, destination.Model, 0, showWindow: true);
        }
        catch
        {
            destination.CloseApproved();
            throw;
        }
        if (closeSource) _window.Close();
        return PersistAsync();
    }

    internal Task MoveTabToWindowAsync(DocumentTab tab, WorkspaceModel target, int index)
    {
        if (!CanMoveTab(tab) || ReferenceEquals(this, target) || !ReferenceEquals(_group, target._group) ||
            !target.CanReceiveTab || index < 0 || index > target.Tabs.Count || !tab.Editor.TryCommitPendingInput())
            return Task.CompletedTask;

        bool closeSource = IsLastTabInDetachedEditor(tab);
        TransferTab(tab, target, index, showWindow: false);
        if (closeSource) _window.Close();
        return PersistAsync();
    }

    private bool IsLastTabInDetachedEditor(DocumentTab tab) =>
        ReferenceEquals(ActiveTab, tab) && Tabs.Count == 1 && !ReferenceEquals(this, _group.Primary);

    private void TransferTab(DocumentTab tab, WorkspaceModel target, int index, bool showWindow)
    {
        var sourceRoute = (_page, _active);
        var targetRoute = (target._page, target._active);
        int sourceIndex = Tabs.IndexOf(tab);
        var destination = target._window;
        try
        {
            RemoveTab(tab);
            tab.TransferTo(target);
            target.Tabs.Insert(index, tab);
            target.SelectTab(tab);
            // Present the remaining workspace before activating the destination.
            _window.ForceRenderFrame();
            if (showWindow) destination.Show();
            destination.Activate();
            tab.Editor.Activate();
            // The editor's retained drawing commands belong to its previous window.
            destination.RequestFullInvalidation();
            tab.Frame.RefreshTransferredVisuals();
        }
        catch
        {
            target.Tabs.Remove(tab);
            (target._page, target._active) = targetRoute;
            target.RefreshRoute();
            tab.TransferTo(this);
            if (!Tabs.Contains(tab)) Tabs.Insert(sourceIndex, tab);
            (_page, _active) = sourceRoute;
            RefreshRoute();
            throw;
        }
    }

    private void RemoveTab(DocumentTab tab)
    {
        int index = Tabs.IndexOf(tab);
        if (index < 0) return;
        Tabs.RemoveAt(index);
        if (ReferenceEquals(_active, tab))
        {
            _active = null;
            if (_page == WorkspacePage.Editor)
            {
                if (Tabs.Count != 0) SelectTab(Tabs[Math.Min(index, Tabs.Count - 1)]);
                else GoHome();
                return;
            }
        }
        Notify(nameof(TabVisibility));
    }
}
