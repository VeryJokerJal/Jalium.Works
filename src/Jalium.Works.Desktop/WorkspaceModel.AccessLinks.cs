using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Microsoft.Win32;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private Task OpenOfflineFileAsync(Stream input, WorksOfflineFile file, CancellationToken token)
    {
        var version = file.Version ?? throw new InvalidOperationException("离线文件尚未下载完成。");
        return OpenReadOnlySnapshotAsync(input, version.Name, Path.GetFileNameWithoutExtension(file.Name) + " · 离线",
            new(FileOriginKind.Offline, file.Name, file.Account.ServiceAddress.Authority, version.Revision), token);
    }

    private Task OpenHistorySnapshotAsync(Stream input, string name, RemoteDocumentVersion version, CancellationToken token) =>
        OpenReadOnlySnapshotAsync(input, version.Name, $"{Path.GetFileNameWithoutExtension(name)} · 修订 {version.Revision}",
            new(FileOriginKind.History, name, Revision: version.Revision), token);

    internal Task OpenOrganizationSnapshotAsync(Stream input, RemoteDocument document, Uri? service, CancellationToken token)
    {
        var version = document.CurrentVersion;
        return OpenReadOnlySnapshotAsync(input, version.Name, Path.GetFileNameWithoutExtension(document.Name),
            new(FileOriginKind.Organization, document.Name, service?.Authority, version.Revision), token);
    }

    private async Task OpenConflictCopyAsync(Stream input, string name, RemoteDocumentVersion version, CancellationToken token)
    {
        var session = await DocumentStore.OpenAsync(input, version.Name, cancellationToken: token);
        token.ThrowIfCancellationRequested();
        if (_group.Quitting || _group.Restoring || _group.IsChangingWindows || _window.IsClosingWorkspace)
            throw new InvalidOperationException("工作区暂时无法打开冲突副本。");
        string title = $"{Path.GetFileNameWithoutExtension(name)} · 本地副本";
        AddSession(new WorkspaceDocument(session, title, Storage.RecoveryPath(Guid.NewGuid()))
        { Origin = new(FileOriginKind.Conflict, name, Revision: version.Revision) }, activate: true);
    }

    private async Task OpenReadOnlySnapshotAsync(Stream input, string fileName, string title, WorkspaceFileOrigin origin, CancellationToken token)
    {
        var session = await DocumentStore.OpenAsync(input, fileName, readOnly: true, cancellationToken: token);
        token.ThrowIfCancellationRequested();
        if (_group.Quitting || _group.Restoring || _window.IsClosingWorkspace)
            throw new InvalidOperationException("工作区暂时无法打开只读快照。");
        AddSession(new WorkspaceDocument(session, title, Storage.RecoveryPath(Guid.NewGuid()))
        { Origin = origin }, activate: true);
    }

    internal async Task OpenSearchSnapshotAsync(RemoteFilesWorkspace source, Stream input, RemoteDocument document,
        RemoteSearchNavigation navigation, CancellationToken token, Uri? service = null)
    {
        var version = document.CurrentVersion;
        var session = await DocumentStore.OpenAsync(input, version.Name, readOnly: true, cancellationToken: token);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(CurrentContent, source) || _group.IsChangingWindows || _window.IsClosingWorkspace) return;
        var title = $"{Path.GetFileNameWithoutExtension(document.Name)} · 修订 {version.Revision}";
        AddSession(new WorkspaceDocument(session, title, Storage.RecoveryPath(Guid.NewGuid()))
        {
            Origin = new(FileOriginKind.Organization, document.Name, service?.Authority, version.Revision),
            SearchLocationLabel = WorksDocumentSearch.LocationLabel(navigation.Location)
        }, activate: true);
        if (navigation.Location.Kind == RemoteSearchLocationKind.DocumentName) return;
        _ = _window.Dispatcher.BeginInvoke(() =>
        {
            if (ActiveTab is not { } tab || !ReferenceEquals(tab.Session, session)) return;
            bool located = (tab.Editor, navigation.Location.Kind) switch
            {
                (Word.WordEditor word, RemoteSearchLocationKind.TextComment) => word.SelectCommentSearchResult(navigation),
                (Excel.ExcelEditor excel, RemoteSearchLocationKind.WorksheetComment) => excel.SelectCommentSearchResult(navigation),
                (PowerPoint.PowerPointEditor deck, RemoteSearchLocationKind.SlideComment) => deck.SelectCommentSearchResult(navigation),
                (Pdf.PdfReader pdf, RemoteSearchLocationKind.PdfPageText or RemoteSearchLocationKind.PdfAnnotation) => pdf.SelectSearchResult(navigation),
                _ => (tab.Editor, navigation.ToEditorLocation()) switch
                {
                    (Word.WordEditor word, RemoteTextPresence range) => word.SelectSearchResult(range),
                    (Excel.ExcelEditor excel, RemoteCellPresence cell) => excel.SelectSearchResult(cell),
                    (PowerPoint.PowerPointEditor deck, RemoteSlidePresence slide) => deck.SelectSearchResult(slide),
                    (IWorksPresenceSurface editor, { } spot) => editor.LocatePresence(spot),
                    _ => false
                }
            };
            if (!located)
                Inform("已打开只读快照。此位置无法自动跳转，可在文档内查找。");
        });
    }

    private async Task OpenSharedEditorAsync(SharedDocumentConnection connection, CancellationToken token)
    {
        if (_group.Quitting || _group.Restoring || _window.IsClosingWorkspace)
            throw new InvalidOperationException("工作区暂时无法打开共享文档。");
        var authorized = connection.Session;
        if (TryConnectOpenSharedDocument(connection)) return;
        using var input = new MemoryStream();
        await authorized.DownloadEditingSnapshotAsync(authorized.Document.Version.Revision, input, token);
        input.Position = 0;
        var session = await DocumentStore.OpenAsync(input, "shared.jwork", cancellationToken: token);
        token.ThrowIfCancellationRequested();
        if (_group.IsChangingWindows || _window.IsClosingWorkspace)
            throw new InvalidOperationException("工作区暂时无法打开共享文档。");
        if (TryConnectOpenSharedDocument(connection)) return;
        var draft = WorksSharedDraft.Create(Storage.SharedRecoveryPath(Guid.NewGuid()), authorized);
        var storage = new SharedDocumentStorage(draft, connection);
        try
        {
            AddSession(new WorkspaceDocument(session, Path.GetFileNameWithoutExtension(authorized.Document.Name), draft.Path)
            { SharedStorage = storage }, activate: true);
        }
        catch { storage.Dispose(); throw; }
    }

    private bool TryConnectOpenSharedDocument(SharedDocumentConnection connection)
    {
        if (_group.Tabs.FirstOrDefault(tab => tab.Document.SharedStorage?.Draft.Matches(connection.Session) == true) is not { } opened)
            return false;
        if (opened.Busy || opened.Workspace.Window.IsClosingWorkspace)
            throw new InvalidOperationException("共享文档正在保存或关闭，请稍后重试。");
        opened.Document.SharedStorage!.Connect(connection);
        opened.Workspace.SelectTab(opened);
        opened.Workspace.Window.Activate();
        opened.Document.RefreshStorageViews();
        return true;
    }

    private async Task<bool> ConfirmSharedDraftCloseAsync(DocumentTab tab, SharedDocumentStorage shared)
    {
        shared.DiscardOnClose = false;
        if (!shared.HasChanges(tab.Session))
        {
            shared.DiscardOnClose = true;
            shared.CloseRevision = tab.Session.Snapshot.Revision;
            return true;
        }
        var answer = await Prompt("关闭共享文档", $"「{tab.Title}」还有待同步的修改。", "保留本地草稿", "放弃草稿", "继续编辑",
            "保留的草稿可从此设备重新打开。");
        if (answer == ContentDialogResult.Secondary)
        {
            shared.DiscardOnClose = true;
            shared.CloseRevision = tab.Session.Snapshot.Revision;
            return true;
        }
        if (answer != ContentDialogResult.Primary) return false;
        await _group.RecoveryGate.WaitAsync(_lifetime.Token);
        try
        {
            tab.Document.CaptureWorkbookBounds();
            await shared.CheckpointAsync(tab.Session, _lifetime.Token);
            shared.CloseRevision = shared.Draft.StoredWorkingRevision;
            _group.CaptureRecoveryView(tab, WorkspaceEditorView.Capture(tab));
            return true;
        }
        finally
        {
            _group.RecoveryGate.Release();
            tab.Document.RefreshStorageViews();
        }
    }

    private bool SharedDraftCloseReady(DocumentTab tab)
    {
        if (tab.Document.SharedStorage is not { } shared ||
            tab.Document.TryCommitInput() && shared.CloseRevision == tab.Session.Snapshot.Revision)
            return true;
        Inform("关闭确认后有新修改，请检查后再关闭共享文档。");
        return false;
    }

    internal bool CanSynchronizeSharedTab(DocumentTab tab) =>
        _initialized && !_group.IsChangingWindows && !_window.IsClosingWorkspace && !tab.Busy &&
        !_closingTabs.Contains(tab) && Tabs.Contains(tab);


    private async Task CheckpointSharedDraftAsync(DocumentTab tab, SharedDocumentStorage shared, bool reportFailure = false)
    {
        var document = tab.Document;
        bool dirty = shared.HasChanges(tab.Session);
        bool stored = shared.Draft.StoredWorkingRevision.HasValue;
        if (!dirty && !stored) return;
        document.CaptureWorkbookBounds();
        var record = DocumentStore.CaptureRecovery(tab.Session, tab.Title);
        var workbook = record.Document as WorkbookDocument;
        if (dirty && shared.Draft.StoredWorkingRevision == record.Revision && File.Exists(shared.Draft.Path) &&
            SameRecoveryView(workbook, document.RecoveryWorkbookView))
        {
            _group.CaptureRecoveryView(tab, WorkspaceEditorView.Capture(tab));
            return;
        }
        try
        {
            await shared.CheckpointAsync(tab.Session, _lifetime.Token);
            document.RecoveryWorkbookView = workbook;
            if (shared.Draft.StoredWorkingRevision.HasValue)
                _group.CaptureRecoveryView(tab, WorkspaceEditorView.Capture(tab));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The editor reports the local failure and continues to offer an editable copy.
            if (reportFailure) throw;
        }
        finally { document.RefreshStorageViews(); }
    }

    private async Task OpenSharedPreviewAsync(Stream input, string name, SharedDocumentPreview preview, CancellationToken token)
    {
        var session = await DocumentStore.OpenAsync(input, "preview.pdf", readOnly: true, cancellationToken: token);
        token.ThrowIfCancellationRequested();
        if (_group.Quitting || _group.Restoring || _window.IsClosingWorkspace)
            throw new InvalidOperationException("工作区暂时无法打开共享预览。");
        string title = Path.GetFileNameWithoutExtension(name) + (preview.Review is null ? " · 共享预览" : " · 共享审阅");
        var document = new WorkspaceDocument(session, title, Storage.RecoveryPath(Guid.NewGuid()))
        {
            SharedPreview = preview,
            Origin = new(FileOriginKind.SharedLink, name, preview.Connection.Session.ServiceAddress.Authority, preview.Revision)
        };
        AddSession(document, activate: true);
    }

    private async Task<bool> SaveEditingCopyAsync(DocumentTab tab, string title, bool conflict)
    {
        var picker = new SaveFileDialog
        {
            Title = title,
            FileName = tab.Title + (conflict ? "（冲突副本）" : "") + ".jwork",
            DefaultExt = ".jwork", Filter = "Works 文件|*.jwork"
        };
        if (picker.ShowDialog(_window) != true) return false;
        string target = Path.GetFullPath(picker.FileName);
        if (Path.GetExtension(target).Length == 0) target += ".jwork";
        if (!Path.GetExtension(target).Equals(".jwork", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("编辑副本使用 .jwork 扩展名。");
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await DocumentStore.WriteCopyAsync(tab.Session, stream, DocumentFormat.Works, allowLoss: false, _lifetime.Token);
                stream.Flush(flushToDisk: true);
            }
            _lifetime.Token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
            Inform("已保存本地编辑副本。");
            return true;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
