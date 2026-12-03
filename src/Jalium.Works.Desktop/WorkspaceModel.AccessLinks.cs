using Jalium.Works.Engine;
using Microsoft.Win32;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private async Task OpenSharedEditorAsync(SharedDocumentStorage storage, CancellationToken token)
    {
        using var input = new MemoryStream();
        await storage.DownloadAsync(input, token);
        input.Position = 0;
        var session = await DocumentStore.OpenAsync(input, "shared.jwork", cancellationToken: token);
        token.ThrowIfCancellationRequested();
        if (_group.Quitting || _group.Restoring || _window.IsClosingWorkspace)
            throw new InvalidOperationException("工作区暂时无法打开共享文档。");
        var document = new WorkspaceDocument(session, Path.GetFileNameWithoutExtension(storage.Document.Name),
            Storage.RecoveryPath(Guid.NewGuid())) { SharedStorage = storage };
        AddSession(document, activate: true);
    }

    private async Task OpenSharedPreviewAsync(Stream input, string name, SharedReviewWorkspace? review, CancellationToken token)
    {
        var session = await DocumentStore.OpenAsync(input, "preview.pdf", readOnly: true, cancellationToken: token);
        token.ThrowIfCancellationRequested();
        if (_group.Quitting || _group.Restoring || _window.IsClosingWorkspace)
            throw new InvalidOperationException("工作区暂时无法打开共享预览。");
        string title = Path.GetFileNameWithoutExtension(name) + (review is null ? " · 共享预览" : " · 共享审阅");
        var document = new WorkspaceDocument(session, title, Storage.RecoveryPath(Guid.NewGuid())) { SharedReview = review };
        AddSession(document, activate: true);
    }

    private async Task<bool> SaveSharedCopyAsync(DocumentTab tab)
    {
        var picker = new SaveFileDialog
        {
            Title = "保存共享编辑副本", FileName = tab.Title + ".jwork",
            DefaultExt = ".jwork", Filter = "Works 文件|*.jwork"
        };
        if (picker.ShowDialog(_window) != true) return false;
        string target = Path.GetFullPath(picker.FileName);
        if (Path.GetExtension(target).Length == 0) target += ".jwork";
        if (!Path.GetExtension(target).Equals(".jwork", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("共享编辑副本使用 .jwork 扩展名。");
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
