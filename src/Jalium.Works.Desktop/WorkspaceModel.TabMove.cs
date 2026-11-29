using Jalium.UI;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    internal bool CanMoveTab(DocumentTab tab) => _initialized && !_group.IsChangingWindows && !_window.IsClosingWorkspace &&
        !tab.Busy && !_closingTabs.Contains(tab) && Tabs.Contains(tab);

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

    internal Task DetachTabAsync(DocumentTab tab, Point? windowPosition)
    {
        if (!CanMoveTab(tab) || !tab.Editor.TryCommitPendingInput())
            return Task.CompletedTask;

        int source = Tabs.IndexOf(tab);
        var previousPage = _page;
        var previousTab = _active;
        var destination = new WorksWindow(_group);
        var target = destination.Model;
        try
        {
            destination.PlaceDetachedWindow(_window, windowPosition);
            RemoveTab(tab);
            tab.TransferTo(target);
            target.Tabs.Add(tab);
            target.SelectTab(tab);
            // Present the remaining workspace before activating the new window.
            _window.ForceRenderFrame();
            destination.Show();
            destination.Activate();
            tab.Editor.Activate();
            // The editor's retained drawing commands belong to its previous window.
            destination.RequestFullInvalidation();
            tab.Frame.RefreshTransferredVisuals();
        }
        catch
        {
            target.RemoveTab(tab);
            tab.TransferTo(this);
            if (!Tabs.Contains(tab)) Tabs.Insert(source, tab);
            _page = previousPage;
            _active = previousTab;
            RefreshRoute();
            destination.CloseApproved();
            throw;
        }
        return PersistAsync();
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
