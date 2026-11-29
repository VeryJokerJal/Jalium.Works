using Jalium.UI;

namespace Jalium.Works.Desktop;

internal sealed class WorkspaceGroup
{
    private readonly List<WorkspaceModel> _workspaces = [];
    private WorkspacePreferences _preferences = new();

    internal WorkspaceStorage Storage { get; } = new();
    internal SemaphoreSlim CloseGate { get; } = new(1, 1);
    internal SemaphoreSlim RecoveryGate { get; } = new(1, 1);
    internal HashSet<string> PendingPaths { get; } = new(WorkspaceModel.PathComparer);
    internal WorkspaceModel? Primary => _workspaces.FirstOrDefault();
    internal IEnumerable<DocumentTab> Tabs => _workspaces.SelectMany(workspace => workspace.Tabs);

    internal WorkspacePreferences Preferences
    {
        get => _preferences;
        set
        {
            var previous = _preferences;
            _preferences = value;
            foreach (var workspace in _workspaces)
                workspace.PreferencesChanged(previous);
        }
    }

    internal void Register(WorkspaceModel workspace) => _workspaces.Add(workspace);

    internal void Unregister(WorkspaceModel workspace)
    {
        if (!_workspaces.Remove(workspace)) return;
        if (Primary is { } primary)
        {
            if (Application.Current is { } application && ReferenceEquals(application.MainWindow, workspace.Window))
                application.MainWindow = primary.Window;
            primary.UpdateReminderHost();
        }
    }

    internal Task PersistAsync(WorkspaceModel? closing = null)
    {
        var workspaces = _workspaces.Where(workspace => !workspace.CloseCommitted && !ReferenceEquals(workspace, closing)).ToArray();
        if (workspaces.Length == 0 && closing is not null) workspaces = [closing];
        var paths = workspaces.SelectMany(workspace => workspace.Tabs)
            .Select(tab => tab.Session.Path).OfType<string>().Distinct(WorkspaceModel.PathComparer).ToList();
        return Storage.SaveAsync(Preferences with { OpenPaths = paths });
    }
}
