using Jalium.UI;

namespace Jalium.Works.Desktop;

internal sealed class WorkspaceGroup
{
    private const int MaximumStoredViews = 96;
    private readonly List<WorkspaceModel> _workspaces = [];
    private readonly List<StoredEditorView> _editorViews = [];
    private WorkspacePreferences _preferences = new();
    private WorkspaceDocumentKey? _savedSelection;
    private long _viewVersion, _savedViewVersion;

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

    internal void LoadPreferences(WorkspacePreferences settings)
    {
        _editorViews.Clear();
        foreach (var entry in (settings.EditorViews ?? []).Take(MaximumStoredViews))
            if (entry is { View: not null } && entry.Key is { } key &&
                (key.Path is { Length: > 0 } && System.IO.Path.IsPathFullyQualified(key.Path) || key is { Path: null, RecoveryId: not null }))
                _editorViews.Add(entry);
        _savedSelection = settings.ActiveDocument;
        Preferences = settings;
    }

    internal void ApplyEditorView(DocumentTab tab, bool recovery)
    {
        WorkspaceDocumentKey? key = recovery && WorkspaceDocumentKey.ReadRecoveryId(tab) is { } id ? new(RecoveryId: id) :
            tab.Session.Path is { } path ? new(Path: path) : null;
        if (key is not null)
            _editorViews.FirstOrDefault(entry => SameKey(entry.Key, key))?.View.Restore(tab);
    }

    internal void CaptureFileView(DocumentTab tab)
    {
        if (tab.Session.Path is { } path && tab.Document.IsPrimaryView(tab) && WorkspaceEditorView.Capture(tab) is { } view)
            SaveView(new(Path: path), view);
    }

    internal void CaptureRecoveryView(DocumentTab tab, WorkspaceEditorView? view)
    {
        if (view is not null && tab.Document.IsPrimaryView(tab) && WorkspaceDocumentKey.ReadRecoveryId(tab) is { } id)
            SaveView(new(RecoveryId: id), view);
    }

    private void SaveView(WorkspaceDocumentKey key, WorkspaceEditorView view)
    {
        int index = _editorViews.FindIndex(entry => SameKey(entry.Key, key));
        if (index >= 0)
        {
            if (view.SameAs(_editorViews[index].View)) return;
            _editorViews.RemoveAt(index);
        }
        _editorViews.Insert(0, new(key, view));
        if (_editorViews.Count > MaximumStoredViews) _editorViews.RemoveAt(_editorViews.Count - 1);
        _viewVersion++;
    }

    private static bool SameKey(WorkspaceDocumentKey? left, WorkspaceDocumentKey? right) =>
        left is null || right is null ? left == right :
        left.RecoveryId == right.RecoveryId && WorkspaceModel.PathComparer.Equals(left.Path, right.Path);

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

    internal async Task PersistAsync(WorkspaceModel? closing = null, bool onlyViewChanges = false)
    {
        foreach (var tab in Tabs) CaptureFileView(tab);

        var workspaces = _workspaces.Where(workspace => !workspace.CloseCommitted && !ReferenceEquals(workspace, closing)).ToArray();
        if (workspaces.Length == 0 && closing is not null) workspaces = [closing];
        var active = (workspaces.FirstOrDefault(workspace => workspace.Window.IsActive) ?? workspaces.FirstOrDefault())?.ActiveTab;
        var selection = active is null ? null :
            new WorkspaceDocumentKey(active.Session.Path,
                active.Session.IsDirty ? WorkspaceDocumentKey.ReadRecoveryId(active) : null);
        long version = _viewVersion;
        if (onlyViewChanges && version == _savedViewVersion && SameKey(selection, _savedSelection)) return;

        var paths = workspaces.SelectMany(workspace => workspace.Tabs)
            .Select(tab => tab.Session.Path).OfType<string>().Distinct(WorkspaceModel.PathComparer).ToList();
        await Storage.SaveAsync(Preferences with { OpenPaths = paths, ActiveDocument = selection, EditorViews = [.. _editorViews] });
        _savedViewVersion = version;
        _savedSelection = selection;
    }
}
