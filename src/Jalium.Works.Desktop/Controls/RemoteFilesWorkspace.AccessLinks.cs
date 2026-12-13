using System.Net.Http;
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

    internal Task OpenLinkFromWorkspaceAsync(WorksWindow window) => _view.OpenLinkFromWorkspaceAsync(window);

    private async Task<(Uri Link, string? Password)?> ReadLinkAsync(WorksWindow? window,
        bool reconnect, string error, Uri? previous, CancellationToken token)
    {
        var form = new OpenAccessLinkPrompt { Error = error };
        var dialog = new ContentDialog
        {
            Title = reconnect ? "重新连接共享草稿" : "打开共享链接", Content = form,
            PrimaryButtonText = reconnect ? "连接" : "打开",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        Uri? link = null;
        string? password = null;
        dialog.Opened += (_, _) => _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (dialog.IsVisible) form.FocusInput(previous, retryPassword: previous is not null);
        });
        dialog.PrimaryButtonClick += (_, e) => e.Cancel = !form.TryRead(out link, out password);
        token.ThrowIfCancellationRequested();
        using var cancel = token.Register(() => _ = Dispatcher.BeginInvoke(dialog.Hide));
        try
        {
            var choice = await (window is null ? ShowLinkDialogAsync(dialog) : window.ShowContentDialogAsync(dialog));
            token.ThrowIfCancellationRequested();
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
        public Visibility ReceivedDelegationsVisibility => UiState.Visible(!_showOffline && _snapshot is { ReceivedLinkDelegations.IsDefaultOrEmpty: false });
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

        internal Task OpenLinkFromWorkspaceAsync(WorksWindow? window) =>
            RunAsync(token => OpenLinkAsync(token, null, window), useTimeout: false);

        internal async Task OpenLinkAsync(CancellationToken token, SharedDocumentStorage? resume, WorksWindow? window)
        {
            string error = "";
            Uri? previous = null;
            while (await _owner.ReadLinkAsync(window, resume is not null, error, previous, token) is { } input)
            {
                try
                {
                    await ResolveLinkAsync(input, resume, token);
                    return;
                }
                catch (WorksSdkException failure) when (LinkRecoveryMessage(failure.Diagnostic.Code) is { } retry)
                {
                    error = retry;
                    previous = failure.Diagnostic.Code == "SHARE_PASSWORD_REQUIRED" ? input.Link : null;
                }
            }
        }

        private static string? LinkRecoveryMessage(string code) => code switch
        {
            "SHARE_PASSWORD_REQUIRED" => "请向分享者确认密码，然后重新输入。",
            "SHARE_UNAVAILABLE" or "SHARE_PERMISSION_DENIED" or "SHARE_SESSION_REQUIRED" =>
                "此共享链接已失效或当前账户无权访问。请向分享者索取新链接，或连接受邀账户后重试。",
            _ => null
        };

        private async Task ResolveLinkAsync((Uri Link, string? Password) input, SharedDocumentStorage? resume, CancellationToken token)
        {
            bool isFolder = WorksSharedFolderClient.TryGetServiceAddress(input.Link, out var endpoint);
            if (!isFolder && !WorksSharedDocumentClient.TryGetServiceAddress(input.Link, out endpoint)) return;
            if (resume is not null && resume.Draft.ServiceAddress != endpoint)
                throw new InvalidOperationException("请使用草稿原来的文件空间地址。");
            var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(65) };
            bool editorOwnsConnection = false;
            WorksSharedDocumentSession? opened = null;
            try
            {
                var credentials = endpoint == _http?.BaseAddress ? _shareCredentials : null;
                if (isFolder)
                {
                    var folders = new WorksSharedFolderClient(http, credentials);
                    var folder = await folders.OpenAsync(input.Link, input.Password, token);
                    var selected = resume?.Draft.DocumentId ?? await ChooseSharedFileAsync(folder, token);
                    if (selected is not { } fileId) return;
                    opened = await folder.OpenFileAsync(fileId, token);
                    editorOwnsConnection = await OpenSharedFileAsync(http, opened, async ct =>
                    {
                        var refreshed = await folders.OpenAsync(input.Link, input.Password, ct);
                        return await refreshed.OpenFileAsync(fileId, ct);
                    }, token, resume);
                    return;
                }
                var documents = new WorksSharedDocumentClient(http, credentials);
                opened = await documents.OpenAsync(input.Link, input.Password, token);
                editorOwnsConnection = await OpenSharedFileAsync(http, opened, ct => documents.OpenAsync(input.Link, input.Password, ct), token, resume);
            }
            finally
            {
                if (!editorOwnsConnection)
                {
                    await SharedDocumentConnection.ReleaseCapacityAsync(opened, token);
                    http.Dispose();
                }
            }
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
                if (shared.Document.IsCapacityReadOnly)
                    throw new InvalidOperationException("编辑名额已满。本地草稿已保留，稍后可重新打开链接。");
                resume.Connect(new(http, shared, renew));
                return true;
            }
            var file = shared.Document;
            bool canEdit = file.Access == RemoteLinkAccess.Edit;
            bool canReview = file.Access != RemoteLinkAccess.View;
            string permission = canEdit ? "可编辑" : canReview ? "可查看与批注" : "可查看";
            string details = $"{permission} · 当前修订 {file.Version.Revision}";
            if (file.IsCapacityReadOnly)
                details += "\n当前协作名额已满，已获得只读访问。稍后可重新打开链接申请原权限。";
            var openMode = canEdit ? new SharedLinkOpenPrompt { Details = details } : null;
            var dialog = new ContentDialog
            {
                Title = file.Name, Content = (object?)openMode ?? details,
                PrimaryButtonText = canEdit ? "打开" : canReview ? "查看并批注" : "查看预览",
                SecondaryButtonText = file.CanDownload ? "下载文件" : "",
                CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Primary
            };
            var choice = await ShowSharedAccessAsync(dialog, shared, token);
            if (choice is not (ContentDialogResult.Primary or ContentDialogResult.Secondary)) return false;
            if (choice == ContentDialogResult.Secondary && file.CanDownload)
                await SaveSharedDownloadAsync(shared, token);
            else if (choice == ContentDialogResult.Primary && openMode is { ReviewSelected: false })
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

        private async Task<ContentDialogResult> ShowSharedAccessAsync(ContentDialog dialog, WorksSharedDocumentSession shared,
            CancellationToken token)
        {
            if (shared.Document.Capacity is not { } capacity) return await _owner.ShowLinkDialogAsync(dialog);
            using var prompt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var keepAlive = KeepAdmissionAsync();
            try { return await _owner.ShowLinkDialogAsync(dialog); }
            finally
            {
                prompt.Cancel();
                await keepAlive;
            }

            async Task KeepAdmissionAsync()
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(capacity.IdleSeconds / 2, 1, 15)));
                try
                {
                    while (await timer.WaitForNextTickAsync(prompt.Token))
                        await shared.GetAsync(prompt.Token);
                }
                catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or OperationCanceledException) { }
            }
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
                    Status = shared.Document.IsCapacityReadOnly
                        ? $"协作名额已满，已只读打开修订 {result.Revision}。"
                        : $"已打开修订 {result.Revision} 的共享预览。";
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
            var result = await shared.DownloadFileAsync(dialog.FileName, version.Revision, overwrite: true, TransferProgress(), token);
            Status = result.ReusedBytes > 0 ? "已续传、校验并保存共享文件。" : "已校验并保存共享文件。";
        }
    }
}
