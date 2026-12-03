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
    private readonly Func<SharedDocumentConnection, CancellationToken, Task> _openSharedEditor;
    private readonly Func<Stream, string, SharedDocumentPreview, CancellationToken, Task> _openSharedPreview;

    private Task<ContentDialogResult> ShowLinkDialogAsync(ContentDialog dialog) =>
        Window.GetWindow(this) is WorksWindow window
            ? window.ShowContentDialogAsync(dialog) : Task.FromResult(ContentDialogResult.None);

    internal Task ReconnectAsync(SharedDocumentStorage draft, WorksWindow window, CancellationToken token) =>
        _view.OpenLinkAsync(token, draft, window);

    private async Task<(Uri Link, string? Password)?> ReadLinkAsync(WorksWindow? window)
    {
        var form = new OpenAccessLinkPrompt();
        var dialog = new ContentDialog
        {
            Title = window is null ? "打开共享链接" : "重新连接共享草稿", Content = form,
            PrimaryButtonText = window is null ? "打开" : "连接",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        Uri? link = null;
        string? password = null;
        dialog.Opened += (_, _) => _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (dialog.IsVisible) form.FocusAddress();
        });
        dialog.PrimaryButtonClick += (_, e) => e.Cancel = !form.TryRead(out link, out password);
        try
        {
            var choice = await (window is null ? ShowLinkDialogAsync(dialog) : window.ShowContentDialogAsync(dialog));
            return choice == ContentDialogResult.Primary && link is not null ? (link, password) : null;
        }
        finally { form.Clear(); }
    }

    private sealed partial class View
    {
        private WorksServiceCredentials? _shareCredentials;
        public WorksCommand ManageLinks { get; }
        public WorksCommand ManageFolderLinks { get; }
        public WorksCommand DelegateDocumentLinks { get; }
        public WorksCommand DelegateFolderLinks { get; }
        public WorksCommand ReceivedDelegations { get; }
        public Visibility ReceivedDelegationsVisibility => UiState.Visible(_snapshot is { ReceivedLinkDelegations.IsDefaultOrEmpty: false });
        public WorksCommand OpenLink { get; }

        private async Task ManageLinksAsync(CancellationToken token)
        {
            if (_selected is not { } file || _documents is not { } client || _http?.BaseAddress is not { } service) return;
            using var form = new AccessLinkManager(client, service, file, token);
            await ShowSharingDialogAsync("共享链接", form, form.LoadAsync);
        }

        private async Task ManageFolderLinksAsync(CancellationToken token)
        {
            if (CurrentFolder is not { CanManage: true } folder || _files is not { } client || _http?.BaseAddress is not { } service) return;
            using var form = new AccessLinkManager(client, service, folder, token);
            await ShowSharingDialogAsync("文件夹共享链接", form, form.LoadAsync);
            await RefreshAsync(token);
        }

        private async Task DelegateDocumentLinksAsync(CancellationToken token)
        {
            if (_selected is not { } file || _documents is not { } client) return;
            using var form = new LinkDelegationManager(client, file, token);
            await ShowSharingDialogAsync("委派文件分享权", form, form.LoadAsync);
        }

        private async Task DelegateFolderLinksAsync(CancellationToken token)
        {
            if (CurrentFolder is not { CanManage: true } folder || _files is not { } client) return;
            using var form = new LinkDelegationManager(client, folder, token);
            await ShowSharingDialogAsync("委派文件夹分享权", form, form.LoadAsync);
            await RefreshAsync(token);
        }

        private async Task OpenReceivedDelegationsAsync(CancellationToken token)
        {
            if (_files is not { } files || _documents is not { } documents || _http?.BaseAddress is not { } service) return;
            await RefreshAsync(token);
            if (_snapshot is not { ReceivedLinkDelegations.IsDefaultOrEmpty: false } snapshot)
            {
                Status = "当前没有有效的分享委派。";
                return;
            }
            var picker = new DelegatedTargetPicker(snapshot.ReceivedLinkDelegations);
            var dialog = new ContentDialog
            {
                Title = "收到的分享委派", Content = picker, PrimaryButtonText = "管理链接", CloseButtonText = "关闭",
                IsPrimaryButtonEnabled = false, DefaultButton = ContentDialogButton.Primary
            };
            picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.Selected is not null;
            if (await _owner.ShowLinkDialogAsync(dialog) != ContentDialogResult.Primary || picker.Selected is not { } target) return;
            using var form = new AccessLinkManager(documents, files, service, target, token);
            await ShowSharingDialogAsync("管理委派链接", form, form.LoadAsync);
            await RefreshAsync(token);
        }

        private Task<ContentDialogResult> ShowSharingDialogAsync(string title, Control form, Func<Task> load)
        {
            var dialog = new ContentDialog { Title = title, Content = form, CloseButtonText = "完成" };
            dialog.Opened += (_, _) => _ = load();
            return _owner.ShowLinkDialogAsync(dialog);
        }

        private Task OpenLinkAsync(CancellationToken token) => OpenLinkAsync(token, null, null);

        internal async Task OpenLinkAsync(CancellationToken token, SharedDocumentStorage? resume, WorksWindow? window)
        {
            if (await _owner.ReadLinkAsync(window) is not { } input) return;
            bool isFolder = WorksSharedFolderClient.TryGetServiceAddress(input.Link, out var endpoint);
            if (!isFolder && !WorksSharedDocumentClient.TryGetServiceAddress(input.Link, out endpoint)) return;
            if (resume is not null && resume.Draft.ServiceAddress != endpoint)
                throw new InvalidOperationException("请使用草稿原来的文件空间地址。");
            var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(65) };
            bool editorOwnsConnection = false;
            try
            {
                var credentials = endpoint == _http?.BaseAddress ? _shareCredentials : null;
                if (isFolder)
                {
                    var folders = new WorksSharedFolderClient(http, credentials);
                    var folder = await folders.OpenAsync(input.Link, input.Password, token);
                    var selected = resume?.Draft.DocumentId ?? await ChooseSharedFileAsync(folder, token);
                    if (selected is not { } fileId) return;
                    var shared = await folder.OpenFileAsync(fileId, token);
                    editorOwnsConnection = await OpenSharedFileAsync(http, shared, async ct =>
                    {
                        var refreshed = await folders.OpenAsync(input.Link, input.Password, ct);
                        return await refreshed.OpenFileAsync(fileId, ct);
                    }, token, resume);
                    return;
                }
                var documents = new WorksSharedDocumentClient(http, credentials);
                var document = await documents.OpenAsync(input.Link, input.Password, token);
                editorOwnsConnection = await OpenSharedFileAsync(http, document, ct => documents.OpenAsync(input.Link, input.Password, ct), token, resume);
            }
            finally { if (!editorOwnsConnection) http.Dispose(); }
        }

        private async Task<Guid?> ChooseSharedFileAsync(WorksSharedFolderSession folder, CancellationToken token)
        {
            var picker = new SharedFolderPicker(await folder.GetAsync(token), Glyph, Bytes);
            var dialog = new ContentDialog
            {
                Title = "共享文件夹", Content = picker, PrimaryButtonText = "继续",
                IsPrimaryButtonEnabled = false, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
            };
            picker.SelectionChanged += () => dialog.IsPrimaryButtonEnabled = picker.SelectedFileId.HasValue;
            return await _owner.ShowLinkDialogAsync(dialog) == ContentDialogResult.Primary ? picker.SelectedFileId : null;
        }

        private async Task<bool> OpenSharedFileAsync(HttpClient http, WorksSharedDocumentSession shared,
            Func<CancellationToken, Task<WorksSharedDocumentSession>> renew, CancellationToken token, SharedDocumentStorage? resume)
        {
            if (resume is not null)
            {
                resume.Connect(new(http, shared, renew));
                return true;
            }
            var file = shared.Document;
            bool canEdit = file.Access == RemoteLinkAccess.Edit;
            bool canReview = file.Access != RemoteLinkAccess.View;
            string permission = canEdit ? "可编辑" : canReview ? "可查看与批注" : "可查看";
            var dialog = new ContentDialog
            {
                Title = file.Name, Content = $"{permission} · 当前修订 {file.Version.Revision}",
                PrimaryButtonText = canEdit ? "编辑" : canReview ? "查看并批注" : "查看预览",
                SecondaryButtonText = file.CanDownload ? "下载文件" : canEdit ? "查看预览" : "",
                CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Primary
            };
            var choice = await _owner.ShowLinkDialogAsync(dialog);
            if (choice is not (ContentDialogResult.Primary or ContentDialogResult.Secondary)) return false;
            if (choice == ContentDialogResult.Secondary && file.CanDownload)
                await SaveSharedDownloadAsync(shared, token);
            else if (choice == ContentDialogResult.Primary && canEdit)
            {
                var connection = new SharedDocumentConnection(http, shared, renew);
                try { await _owner._openSharedEditor(connection, token); }
                catch { connection.Dispose(); throw; }
                return true;
            }
            else
                return await OpenSharedPreviewAsync(http, shared, renew, canReview, token);
            return false;
        }

        private async Task<bool> OpenSharedPreviewAsync(HttpClient http, WorksSharedDocumentSession shared,
            Func<CancellationToken, Task<WorksSharedDocumentSession>> renew, bool reviewEnabled, CancellationToken token)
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
                    var connection = new SharedDocumentConnection(http, shared, renew);
                    SharedReviewWorkspace? review = reviewEnabled
                        ? new(connection, await shared.ReadReviewAsync(token: token), result.Revision) : null;
                    try { await _owner._openSharedPreview(preview, shared.Document.Name, new(connection, result.Revision, review), token); }
                    catch { review?.Dispose(); throw; }
                    Status = $"已打开修订 {result.Revision} 的共享预览。";
                    return true;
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
