using Jalium.UI;

namespace Jalium.Works.Desktop;

internal sealed class WorkspaceGroup
{
    private readonly List<WorkspaceModel> _workspaces = [];
    private WorkspacePreferences _preferences = new();

    internal WorkspaceStorage Storage { get; } = new();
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
        var workspaces = closing is not null && _workspaces.Count > 1
            ? _workspaces.Where(workspace => !ReferenceEquals(workspace, closing)) : _workspaces;
        var paths = workspaces.SelectMany(workspace => workspace.Tabs)
            .Select(tab => tab.Session.Path).OfType<string>().Distinct(WorkspaceModel.PathComparer).ToList();
        return Storage.SaveAsync(Preferences with { OpenPaths = paths });
    }
}
