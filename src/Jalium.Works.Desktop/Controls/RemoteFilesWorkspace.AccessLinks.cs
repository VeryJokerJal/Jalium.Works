using System.Net.Http;
using System.Security.Cryptography;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Threading;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Microsoft.Win32;

namespace Jalium.Works.Desktop;

internal sealed partial class RemoteFilesWorkspace
{
    private readonly Func<SharedDocumentStorage, CancellationToken, Task> _openSharedEditor;
    private readonly Func<Stream, string, CancellationToken, Task> _openSharedPreview;

    private Task<ContentDialogResult> ShowLinkDialogAsync(ContentDialog dialog) =>
        Window.GetWindow(this) is WorksWindow window
            ? window.ShowContentDialogAsync(dialog) : Task.FromResult(ContentDialogResult.None);

    private async Task<(Uri Link, string? Password)?> ReadLinkAsync()
    {
        var form = new OpenAccessLinkPrompt();
        var dialog = new ContentDialog
        {
            Title = "打开共享链接", Content = form, PrimaryButtonText = "打开",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        Uri? link = null;
        string? password = null;
        dialog.Opened += (_, _) => _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (dialog.IsVisible) form.FocusAddress();
        });
        dialog.PrimaryButtonClick += (_, e) => e.Cancel = !form.TryRead(out link, out password);
        try { return await ShowLinkDialogAsync(dialog) == ContentDialogResult.Primary && link is not null ? (link, password) : null; }
        finally { form.Clear(); }
    }

    private sealed partial class View
    {
        private WorksServiceCredentials? _shareCredentials;
        public WorksCommand ManageLinks { get; }
        public WorksCommand OpenLink { get; }

        private async Task ManageLinksAsync(CancellationToken token)
        {
            if (_selected is not { } file || _documents is not { } client || _http?.BaseAddress is not { } service) return;
            using var form = new AccessLinkManager(client, service, file, token);
            var dialog = new ContentDialog { Title = "共享链接", Content = form, CloseButtonText = "完成" };
            dialog.Opened += (_, _) => _ = form.LoadAsync();
            await _owner.ShowLinkDialogAsync(dialog);
        }

        private async Task OpenLinkAsync(CancellationToken token)
        {
            if (await _owner.ReadLinkAsync() is not { } input ||
                !WorksSharedDocumentClient.TryGetServiceAddress(input.Link, out var endpoint)) return;
            var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(65) };
            bool editorOwnsConnection = false;
            try
            {
                var client = new WorksSharedDocumentClient(http, endpoint == _http?.BaseAddress ? _shareCredentials : null);
                var shared = await client.OpenAsync(input.Link, input.Password, token);
                var file = shared.Document;
                bool canEdit = file.Access == RemoteLinkAccess.Edit;
                string action = canEdit ? "编辑" : "查看预览";
                string permission = canEdit ? "可编辑" : file.Access == RemoteLinkAccess.Comment ? "可查看和通过 SDK 评论" : "可查看";
                var dialog = new ContentDialog
                {
                    Title = file.Name, Content = $"{permission} · 当前修订 {file.Version.Revision}",
                    PrimaryButtonText = action,
                    SecondaryButtonText = file.CanDownload ? "下载文件" : canEdit ? "查看预览" : "",
                    CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Primary
                };
                var choice = await _owner.ShowLinkDialogAsync(dialog);
                if (choice is not (ContentDialogResult.Primary or ContentDialogResult.Secondary)) return;
                if (choice == ContentDialogResult.Secondary && file.CanDownload)
                {
                    await SaveSharedDownloadAsync(shared, token);
                    return;
                }
                if (choice == ContentDialogResult.Primary && canEdit)
                {
                    var storage = new SharedDocumentStorage(http, shared, ct => client.OpenAsync(input.Link, input.Password, ct));
                    try { await _owner._openSharedEditor(storage, token); editorOwnsConnection = true; }
                    finally { if (!editorOwnsConnection) storage.Dispose(); }
                    return;
                }
                await OpenSharedPreviewAsync(shared, token);
            }
            finally { if (!editorOwnsConnection) http.Dispose(); }
        }

        private async Task OpenSharedPreviewAsync(WorksSharedDocumentSession shared, CancellationToken token)
        {
            Status = "正在准备共享预览…";
            while (true)
            {
                var result = await shared.PreparePreviewAsync(token);
                if (result.State is WorksJobState.Failed or WorksJobState.Cancelled)
                    throw new InvalidOperationException(result.Error?.Message ?? "无法生成共享预览。");
                if (result.State is WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings)
                {
                    using var preview = new MemoryStream();
                    using var limited = new DownloadLimit(preview, 96L * 1024 * 1024);
                    await shared.DownloadPreviewAsync(result.Revision, limited, token);
                    preview.Position = 0;
                    await _owner._openSharedPreview(preview, shared.Document.Name, token);
                    Status = $"已打开修订 {result.Revision} 的共享预览。";
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
        }

        private async Task SaveSharedDownloadAsync(WorksSharedDocumentSession shared, CancellationToken token)
        {
            if (Window.GetWindow(_owner) is not { } window) return;
            var version = (await shared.GetAsync(token)).Version;
            var extension = DocumentStore.Extension(version.Format);
            var dialog = new SaveFileDialog
            {
                Title = "下载共享文件", DefaultExt = extension, FileName = SafeCopyName(version.Name, extension),
                Filter = $"文档文件|*{extension}"
            };
            if (dialog.ShowDialog(window) != true) return;
            string target = dialog.FileName;
            string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65_536, useAsync: true))
                {
                    using var bounded = new DownloadLimit(output, version.Bytes);
                    await shared.DownloadAsync(bounded, token);
                    output.Position = 0;
                    var digest = await SHA256.HashDataAsync(output, token);
                    if (version.Bytes != output.Length || !Convert.ToHexString(digest).Equals(version.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("共享文件在下载期间发生变化，请重新下载。");
                    output.Flush(flushToDisk: true);
                }
                token.ThrowIfCancellationRequested();
                File.Move(temporary, target, overwrite: true);
                Status = "已校验并保存共享文件。";
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
