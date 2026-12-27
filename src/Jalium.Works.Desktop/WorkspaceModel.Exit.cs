using Jalium.Works.Engine;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private async Task ExitWorkspaceAsync()
    {
        if (!_initialized || _group.IsChangingWindows) return;
        DismissTabMenu();
        await _group.CloseGate.WaitAsync(_lifetime.Token);
        try
        {
            var workspaces = _group.Windows.ToArray();
            if (_group.PendingPaths.Count != 0 || workspaces.Any(workspace => workspace._window.IsClosingWorkspace ||
                workspace._closingTabs.Count != 0 || workspace.Tabs.Any(tab => tab.Busy)))
            {
                Inform("文件操作正在进行，请在完成后退出工作区。");
                return;
            }

            _group.Quitting = true;
            try { await ConfirmWorkspaceExitAsync(workspaces); }
            finally { _group.Quitting = false; }
        }
        finally { _group.CloseGate.Release(); }
    }

    private async Task ConfirmWorkspaceExitAsync(WorkspaceModel[] workspaces)
    {
        var tabs = workspaces.SelectMany(workspace => workspace.Tabs).DistinctBy(tab => tab.Document).ToArray();
        var confirmed = new Dictionary<DocumentSession, long>();
        foreach (var tab in tabs)
        {
            if (!tab.Document.TryCommitInput()) return;
            long revision = tab.Session.Snapshot.Revision;
            if (!await tab.Workspace.ConfirmClose(tab, lastView: true, confirmExit: true)) return;
            confirmed.Add(tab.Session, tab.Session.IsDirty ? revision : tab.Session.Snapshot.Revision);
        }
        foreach (var workspace in workspaces) await workspace.FlushPersonalWorkspacesAsync();
        var editions = new Dictionary<WorkspaceModel, Jalium.Works.Publisher.PublicationDraft?>();
        foreach (var workspace in workspaces)
        {
            if (!await workspace.ConfirmPublisherCloseAsync()) return;
            editions[workspace] = workspace._publisher?.Draft;
        }

        await _group.RecoveryGate.WaitAsync(_lifetime.Token);
        try
        {
            if (workspaces.Any(workspace => workspace._publisher?.IsSaving == true ||
                    !ReferenceEquals(editions[workspace], workspace._publisher?.Draft)) ||
                tabs.Any(tab => tab.Busy || !tab.Document.TryCommitInput() || tab.Session.Snapshot.Revision != confirmed[tab.Session]))
            {
                Inform("退出确认期间有文件发生更改，请检查后再次退出。");
                return;
            }
            foreach (var workspace in workspaces) workspace._window.SetWorkspaceInputEnabled(false);
            try
            {
                await _group.PersistAsync(exiting: this);
                foreach (var tab in tabs) tab.Document.FinishRecoveryOnClose();
            }
            catch
            {
                foreach (var workspace in workspaces) workspace._window.SetWorkspaceInputEnabled(true);
                foreach (var tab in tabs) tab.Document.RecoveryRevision = -1;
                throw;
            }
        }
        finally { _group.RecoveryGate.Release(); }

        foreach (var workspace in workspaces.Reverse()) workspace._window.CloseApproved();
    }

    private async Task FlushPersonalWorkspacesAsync()
    {
        if (_project is { HasUnappliedChanges: true } or { IsSaving: true })
        {
            Navigate(WorkspacePage.Project);
            throw new InvalidOperationException("项目计划正在保存或有未应用的编辑，请先完成或取消编辑。");
        }
        if (_visio is { HasUnappliedChanges: true } or { IsSaving: true })
        {
            Navigate(WorkspacePage.Visio);
            throw new InvalidOperationException("图示正在保存或有未应用的编辑，请先完成或取消编辑。");
        }
        if (_notes is not null)
        {
            try { await _notes.FlushAsync(_lifetime.Token); }
            catch (InvalidOperationException error) when (error is Jalium.Works.Notes.NotesConflictException || _notes.HasPendingRecording)
            {
                Navigate(WorkspacePage.Notes);
                throw;
            }
        }
        if (_mail is not null) await _mail.FlushAsync(_lifetime.Token);
    }
}
