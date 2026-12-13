using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    internal static WorkspaceDocumentKey? StoredKey(DocumentTab tab, bool keepRecovery)
    {
        var path = tab.Session.Path;
        bool recoverable = tab.Document.SharedStorage is { } shared
            ? shared.Draft.StoredWorkingRevision.HasValue
            : tab.Session.IsDirty && !tab.Session.IsReadOnly && !tab.Session.IsPasswordProtected;
        var recoveryId = keepRecovery && recoverable && File.Exists(tab.Document.RecoveryPath)
            ? WorkspaceDocumentKey.ReadRecoveryId(tab) : null;
        return path is not null || recoveryId is not null ? new(path, recoveryId) : null;
    }

    internal StoredWorkspaceWindow CaptureWindow(bool keepRecovery)
    {
        var tabs = new List<StoredWorkspaceTab>();
        int activeIndex = -1;
        foreach (var tab in Tabs)
        {
            if (StoredKey(tab, keepRecovery) is not { } key) continue;
            if (ReferenceEquals(tab, ActiveTab)) activeIndex = tabs.Count;

            if (tab.Session.Snapshot.Document is WorkbookDocument workbook)
            {
                var windows = tab.Session.GetWorkbookWindows();
                var id = tab.ScopedWorkbookWindowId ?? workbook.PrimaryWindowId;
                int index = windows.IndexOf(windows.FirstOrDefault(view => view.Id == id)!);
                tabs.Add(new(key, index, WorkspaceEditorView.Capture(tab)));
            }
            else tabs.Add(new(key));
        }
        return new(_window.CaptureWorkspacePlacement(), tabs, activeIndex);
    }

    private async Task<WorkspaceModel> RestoreWindowLayoutAsync(StoredWorkspaceLayout layout, HashSet<string> restoredRecovery)
    {
        WorkspaceModel activeWindow = this;
        for (int index = 0; index < layout.Windows.Count; index++)
        {
            if (layout.Windows[index] is not { Tabs: not null } saved) continue;
            bool primary = index == 0;
            var window = primary ? _window : new WorksWindow(_group);
            var workspace = window.Model;
            DocumentTab? activeTab = null;
            try
            {
                for (int slot = 0; slot < Math.Min(saved.Tabs.Count, MaximumTabs); slot++)
                {
                    if (saved.Tabs[slot] is not { Key: not null } savedTab) continue;
                    DocumentTab? tab = null;
                    await workspace.Run(async () => tab = await workspace.RestoreWindowTabAsync(savedTab, restoredRecovery));
                    if (slot == saved.ActiveTabIndex) activeTab = tab;
                }
                if (!primary && workspace.Tabs.Count == 0)
                {
                    window.CloseApproved();
                    continue;
                }
                if (saved.Placement is { } placement) window.PlaceWorkspaceWindow(placement);
                if (saved.ActiveTabIndex >= 0 && (activeTab ?? workspace.Tabs.FirstOrDefault()) is { } selected)
                    workspace.SelectTab(selected);
                if (!primary) window.Show();
                if (index == layout.ActiveWindowIndex) activeWindow = workspace;
            }
            catch (Exception error) when (!primary)
            {
                foreach (var tab in workspace.Tabs) restoredRecovery.Remove(tab.Document.RecoveryPath);
                window.CloseApproved();
                Inform($"无法恢复工作区窗口。{error.Message}");
            }
        }
        return activeWindow;
    }

    private async Task<DocumentTab?> RestoreWindowTabAsync(StoredWorkspaceTab saved, HashSet<string> restoredRecovery)
    {
        WorkspaceDocument? document = null;
        string? recoveryPath = null;
        if (saved.Key.RecoveryId is { } id && id != Guid.Empty)
        {
            var path = Storage.FindRecoveryPath(id);
            document = _group.CompletedSaveRecoveries.GetValueOrDefault(path) ??
                _group.Tabs.FirstOrDefault(tab => PathComparer.Equals(tab.Document.RecoveryPath, path))?.Document;
            if (document is null && File.Exists(path)) await Run(async () => document = await RecoverDocumentAsync(path));
            if (document is not null) recoveryPath = path;
        }
        if (document is null && saved.Key.Path is { } file && Path.IsPathFullyQualified(file) && File.Exists(file))
        {
            document = FindOpenTab(file)?.Document;
            if (document is null)
            {
                if (await OpenOfficeSessionAsync(file, allowPrompt: false) is not { } session) return null;
                document = new(session, Path.GetFileNameWithoutExtension(file), Storage.RecoveryPath(Guid.NewGuid()))
                { Origin = RecentOrigin(file) };
            }
        }
        if (document is null) return null;

        Guid? windowId = null;
        if (document.Session.Snapshot.Document is WorkbookDocument workbook)
        {
            var windows = document.Session.GetWorkbookWindows();
            int index = saved.WorkbookWindowIndex ?? 0;
            var used = document.Views.Select(tab => tab.ScopedWorkbookWindowId ?? workbook.PrimaryWindowId).ToHashSet();
            var view = index >= 0 && index < windows.Length ? windows[index] : null;
            if (view is null || used.Contains(view.Id))
            {
                if (windows.Length >= WorkbookWindowViews.MaximumWindows) return null;
                view = document.Session.CreateWorkbookWindow(document.Views.FirstOrDefault()?.ScopedWorkbookWindowId);
            }
            windowId = view.Id;
        }
        else if (document.Views.Any()) return null;

        var restored = new DocumentTab(this, document, windowId);
        if (saved.WorkbookView is { } workbookView) workbookView.Restore(restored);
        else _group.ApplyEditorView(restored, recoveryPath is not null);
        Tabs.Add(restored);
        Notify(nameof(TabVisibility));
        if (recoveryPath is not null) restoredRecovery.Add(recoveryPath);
        return restored;
    }

    private async Task<WorkspaceDocument> RecoverDocumentAsync(string path)
    {
        if (Path.GetExtension(path) == ".shared")
        {
            var (draft, working) = await WorksSharedDraft.OpenAsync(path, _lifetime.Token);
            return new(working, Path.GetFileNameWithoutExtension(draft.Name), path)
            {
                SharedStorage = new SharedDocumentStorage(draft)
            };
        }
        var recovery = await DocumentStore.RecoverSaveAsync(path, _lifetime.Token);
        var session = recovery.Session;
        if (recovery.DestinationCommitted && session.Path is { } destination)
        {
            var saved = FindOpenTab(destination)?.Document ?? new WorkspaceDocument(session, Path.GetFileNameWithoutExtension(destination), path)
            { Origin = RecentOrigin(destination) };
            _group.CompletedSaveRecoveries[path] = saved;
            return saved;
        }
        string title = session.DisplayName ?? "未命名";
        if (!title.EndsWith("（恢复）", StringComparison.Ordinal)) title += "（恢复）";
        return new(session, title, path);
    }
}
