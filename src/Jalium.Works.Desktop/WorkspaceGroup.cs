using Jalium.UI;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class WorkspaceGroup
{
    private const int MaximumStoredViews = 96;
    private readonly List<WorkspaceModel> _workspaces = [];
    private readonly List<StoredEditorView> _editorViews = [];
    private WorkspacePreferences _preferences = new();
    private WorkspaceDocumentKey? _savedSelection;
    private StoredWorkspaceLayout? _savedLayout;
    private WorkspaceModel? _lastActive;
    private long _viewVersion, _savedViewVersion;

    internal WorkspaceStorage Storage { get; } = new();
    internal WorksDisplayProfile Display { get; private set; } = Program.DisplayProfile;
    private readonly SemaphoreSlim _displayWrites = new(1, 1);

    internal async Task UpdateDisplayAsync(Func<WorksDisplayProfile, WorksDisplayProfile> update)
    {
        await _displayWrites.WaitAsync();
        try
        {
            var next = update(Display);
            if (ReferenceEquals(next, Display)) return;
            await next.WriteAsync(Storage.DisplayPath);
            Display = next;
            foreach (var workspace in _workspaces.ToArray()) workspace.DisplaySettingsChanged();
        }
        finally { _displayWrites.Release(); }
    }
    internal SemaphoreSlim CloseGate { get; } = new(1, 1);
    internal SemaphoreSlim RecoveryGate { get; } = new(1, 1);
    internal HashSet<string> PendingPaths { get; } = new(WorkspaceModel.PathComparer);
    internal Dictionary<string, WorkspaceDocument> CompletedSaveRecoveries { get; } = new(WorkspaceModel.PathComparer);
    internal WorkspaceModel? Primary => _workspaces.FirstOrDefault();
    internal IReadOnlyList<WorkspaceModel> Windows => _workspaces;
    internal IEnumerable<DocumentTab> Tabs => _workspaces.SelectMany(workspace => workspace.Tabs);
    internal Task? WorkbookRecalculation { get; set; }
    internal bool Restoring { get; set; }
    internal bool Quitting { get; set; }
    internal bool IsChangingWindows => Restoring || Quitting;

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
    internal void WindowActivated(WorkspaceModel workspace) => _lastActive = workspace;

    internal void LoadPreferences(WorkspacePreferences settings)
    {
        _editorViews.Clear();
        foreach (var entry in (settings.EditorViews ?? []).Take(MaximumStoredViews))
            if (entry is { View: not null } && entry.Key is { } key &&
                (key.Path is { Length: > 0 } && System.IO.Path.IsPathFullyQualified(key.Path) || key is { Path: null, RecoveryId: not null }))
                _editorViews.Add(entry);
        _savedSelection = settings.ActiveDocument;
        _savedLayout = settings.Layout;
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

    internal static bool SameKey(WorkspaceDocumentKey? left, WorkspaceDocumentKey? right) =>
        left is null || right is null ? left == right :
        left.RecoveryId == right.RecoveryId && WorkspaceModel.PathComparer.Equals(left.Path, right.Path);

    internal void Unregister(WorkspaceModel workspace)
    {
        if (!_workspaces.Remove(workspace)) return;
        if (ReferenceEquals(_lastActive, workspace)) _lastActive = null;
        if (Primary is { } primary)
        {
            if (Application.Current is { } application && ReferenceEquals(application.MainWindow, workspace.Window))
                application.MainWindow = primary.Window;
            primary.UpdateReminderHost();
        }
    }

    internal async Task PersistAsync(WorkspaceModel? closing = null, bool onlyViewChanges = false, WorkspaceModel? exiting = null)
    {
        if (Restoring || Quitting && exiting is null) return;
        foreach (var tab in Tabs) CaptureFileView(tab);

        var workspaces = _workspaces.Where(workspace => !workspace.CloseCommitted && !ReferenceEquals(workspace, closing)).ToArray();
        bool keepRecovery = Preferences.RecoveryEnabled && exiting is null && (workspaces.Length > 0 || closing is null);
        if (workspaces.Length == 0 && closing is not null) workspaces = [closing];
        int activeIndex = Array.IndexOf(workspaces, exiting ?? _lastActive);
        if (activeIndex < 0) activeIndex = Math.Max(0, Array.FindIndex(workspaces, workspace => workspace.Window.IsActive));
        var layout = new StoredWorkspaceLayout(workspaces.Select(workspace => workspace.CaptureWindow(keepRecovery)).ToList(), activeIndex);
        var selected = workspaces.ElementAtOrDefault(activeIndex)?.ActiveTab;
        var selection = selected is null ? null : WorkspaceModel.StoredKey(selected, keepRecovery);
        long version = _viewVersion;
        if (onlyViewChanges && version == _savedViewVersion && SameKey(selection, _savedSelection) && layout.SameAs(_savedLayout))
            return;

        var paths = workspaces.SelectMany(workspace => workspace.Tabs)
            .Select(tab => tab.Session.Path).OfType<string>().Distinct(WorkspaceModel.PathComparer).ToList();
        await Storage.SaveAsync(Preferences with { OpenPaths = paths, ActiveDocument = selection, EditorViews = [.. _editorViews], Layout = layout });
        _savedViewVersion = version;
        _savedSelection = selection;
        _savedLayout = layout;

        // The recorded workspace must be able to reopen a completed save before its journal is retired.
        foreach (var (journal, document) in CompletedSaveRecoveries.ToArray())
        {
            if (document.Busy || document.Session.IsDirty || document.Session.Path is not { } saved ||
                !paths.Contains(saved, WorkspaceModel.PathComparer))
                continue;
            try
            {
                File.Delete(journal);
                CompletedSaveRecoveries.Remove(journal);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
