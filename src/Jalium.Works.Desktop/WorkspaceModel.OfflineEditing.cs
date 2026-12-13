using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class OfflineDocumentStorage(WorksOfflineFileCache cache, WorksOfflineEditSession editor, WorksOfflineEditStatus? status)
{
    internal WorksOfflineEditSession Editor { get; } = editor;
    internal WorksOfflineEditStatus? Status { get; private set; } = status;

    internal void Update(WorksOfflineEditStatus? current)
    {
        if (current?.CheckoutId == Editor.CheckoutId) Status = current;
    }

    internal async Task SaveAsync(CancellationToken token) => Status = await cache.SaveEditingAsync(Editor, token);

    internal string Label => Editor.Document.IsDirty ? "有未保存的修改" : Status switch
    {
        { HasPendingChanges: true, WriteAccessUnavailable: true } => "写入权限不可用 · 已保留本机修改",
        { HasPendingChanges: true, IsConflictCopy: true } => "冲突副本 · 离线待同步",
        { HasPendingChanges: true } => "本机已保存 · 离线待同步",
        { IsConflictCopy: true } => "已保存为冲突副本",
        { IsSynchronized: true } => "已同步",
        _ => "离线编辑副本"
    };
}

internal sealed partial class WorkspaceModel
{
    private async Task OpenOfflineEditingAsync(WorksOfflineFileCache cache, WorksOfflineFile file, CancellationToken token)
    {
        if (FocusOfflineEditor(file.Id)) return;
        if (_group.IsChangingWindows || _window.IsClosingWorkspace)
            throw new InvalidOperationException("工作区暂时无法打开离线编辑副本。");

        var opened = await cache.OpenEditingAsync(file.Id, token);
        token.ThrowIfCancellationRequested();
        if (_group.IsChangingWindows || _window.IsClosingWorkspace)
            throw new InvalidOperationException("工作区暂时无法打开离线编辑副本。");
        if (FocusOfflineEditor(file.Id)) return;

        string title = Path.GetFileNameWithoutExtension(file.Name) + " · 离线编辑";
        var document = new WorkspaceDocument(opened.Document, title, Storage.RecoveryPath(Guid.NewGuid()))
        {
            OfflineStorage = new(cache, opened, file.Editing),
            Origin = new(FileOriginKind.Offline, file.Name, file.Account.ServiceAddress.Authority, file.Version?.Revision)
        };
        AddSession(document, activate: true);
    }

    private bool FocusOfflineEditor(Guid pin)
    {
        if (_group.Tabs.FirstOrDefault(tab => tab.Document.OfflineStorage?.Editor.PinId == pin) is not { } opened)
            return false;
        if (opened.Busy || opened.Workspace.Window.IsClosingWorkspace)
            throw new InvalidOperationException("离线文档正在保存或关闭，请稍后重试。");
        opened.Workspace.SelectTab(opened);
        opened.Workspace.Window.Activate();
        return true;
    }

    private void ApplyOfflineCatalog(WorksOfflineCatalog catalog)
    {
        foreach (var document in _group.Tabs.Select(tab => tab.Document).Distinct())
        {
            if (document.OfflineStorage is not { } offline) continue;
            offline.Update(catalog.Files.FirstOrDefault(file => file.Id == offline.Editor.PinId)?.Editing);
            document.RefreshStorageViews();
        }
    }

    private async Task<bool> ConfirmOfflineRemovalAsync(WorksOfflineFile file)
    {
        if (_group.Tabs.Any(tab => tab.Document.OfflineStorage?.Editor.PinId == file.Id))
        {
            Inform("请先关闭正在编辑的离线标签。");
            return false;
        }
        if (file.Editing?.HasPendingChanges != true) return true;
        return await Prompt("移除离线副本", $"「{file.Name}」还有本机修改等待同步。", null, "移除并放弃本机修改", "保留副本",
            "如需保留内容，请打开编辑副本后使用另存副本。") == ContentDialogResult.Secondary;
    }

    private async Task SaveOfflineEditorAsync(DocumentTab tab, OfflineDocumentStorage offline, bool report, bool reportFailure = false)
    {
        if (!tab.Session.IsDirty) return;
        var document = tab.Document;
        document.CaptureWorkbookBounds();
        try
        {
            await offline.SaveAsync(_lifetime.Token);
            document.LocalSaveFailed = false;
            if (report) Inform("已保存到此设备。重新连接后可在离线文件中同步。");
            foreach (var workspace in _group.Windows)
                workspace._remoteFiles?.ReloadOfflineCatalog();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorksSdkException or CompatibilityException)
        {
            document.LocalSaveFailed = true;
            if (report || reportFailure) throw;
        }
        finally { document.RefreshStorageViews(); }
    }
}
