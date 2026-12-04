using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Microsoft.Win32;

namespace Jalium.Works.Desktop;

internal sealed record PendingWorkspaceUpload(string Path, RemoteBeginDocumentUpload Request, Guid? TeamId, Guid? FolderId, DateTimeOffset StartedAt);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PendingWorkspaceUpload))]
internal sealed partial class PendingWorkspaceUploadsJson : JsonSerializerContext;

internal sealed partial class RemoteFilesWorkspace
{
    private sealed record UploadRow(string Title, string Detail, string ContinueName, string DiscardName, WorksCommand Continue, WorksCommand Discard);

    private sealed partial class View
    {
        private readonly string _uploadDirectory;
        private PendingWorkspaceUpload[] _pendingUploads = [];
        private bool _uploading;

        public UploadRow[] UploadRows { get; private set; } = [];
        public Visibility UploadQueueVisible => UiState.Visible(UploadRows.Length != 0);

        private RemoteUploadAccount? UploadAccount => _snapshot is { } snapshot && snapshot.TenantId != Guid.Empty && snapshot.SubjectId != Guid.Empty
            ? new(snapshot.TenantId, snapshot.SubjectId) : null;

        private string? UploadAccountDirectory()
        {
            if (_http?.BaseAddress is not { } address || UploadAccount is not { } account) return null;
            var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{address.AbsoluteUri}\n{account.TenantId:D}\n{account.SubjectId:D}")));
            return Path.Combine(_uploadDirectory, identity);
        }

        private async Task LoadUploadQueueAsync(CancellationToken token)
        {
            string? directory = UploadAccountDirectory();
            if (directory is null || !Directory.Exists(directory))
            {
                SetUploadQueue([]);
                return;
            }

            var pending = new List<PendingWorkspaceUpload>();
            var account = UploadAccount;
            foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var key) || new FileInfo(path).LinkTarget is not null) continue;
                try
                {
                    await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
                    if (input.Length > 128 * 1024) continue;
                    var entry = await JsonSerializer.DeserializeAsync(input, PendingWorkspaceUploadsJson.Default.PendingWorkspaceUpload, token);
                    if (entry is { Path: { Length: > 0 } sourcePath, Request: { Account: { } saved, Source: not null } request } &&
                        saved == account && request.Key == key && Path.IsPathFullyQualified(sourcePath))
                        pending.Add(entry);
                }
                catch (FileNotFoundException) { }
                catch (JsonException) { }
            }
            SetUploadQueue([.. pending.OrderBy(item => item.StartedAt).ThenBy(item => item.Request.Key)]);
        }

        private void SetUploadQueue(PendingWorkspaceUpload[] pending)
        {
            _pendingUploads = pending;
            UploadRows = [.. pending.Select(entry =>
            {
                string name = entry.Request.Source.Name;
                return new UploadRow(name, Bytes(entry.Request.Source.Bytes), $"继续上传 {name}", $"移除待上传文件 {name}",
                    Command(token => ContinueUploadAsync(entry, token), () => _documents is not null),
                    Command(token => DiscardUploadAsync(entry, token), () => _documents is not null));
            })];
            Notify(nameof(UploadRows));
            Notify(nameof(UploadQueueVisible));
        }

        private async Task StartUploadAsync(string path, CancellationToken token)
        {
            var documents = _documents ?? throw NotConnected();
            if (UploadAccount is not { } account || UploadAccountDirectory() is not { } directory)
            {
                var legacy = await documents.ImportFileAsync(path, Guid.NewGuid(), token);
                await PresentUploadedAsync(legacy, _team, _folder, reused: 0, token);
                return;
            }

            await LoadUploadQueueAsync(token);
            path = Path.GetFullPath(path);
            var pending = _pendingUploads.FirstOrDefault(item => string.Equals(item.Path, path,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            if (pending is null)
            {
                var source = await WorksDocumentClient.InspectUploadFileAsync(path, token);
                pending = new(path, new(Guid.NewGuid(), source, account), _team, _folder, DateTimeOffset.UtcNow);
                Directory.CreateDirectory(directory);
                await AtomicFile.WriteAsync(UploadRecordPath(directory, pending),
                    JsonSerializer.SerializeToUtf8Bytes(pending, PendingWorkspaceUploadsJson.Default.PendingWorkspaceUpload), overwrite: false, token);
                await LoadUploadQueueAsync(token);
            }
            await UploadPendingAsync(pending, path, token);
        }

        private async Task ContinueUploadAsync(PendingWorkspaceUpload pending, CancellationToken token)
        {
            string path = pending.Path;
            try
            {
                await UploadPendingAsync(pending, path, token);
                return;
            }
            catch (IOException error) when ((error is FileNotFoundException or DirectoryNotFoundException) && !File.Exists(path)) { }

            if (Window.GetWindow(_owner) is not { } window) return;
            var dialog = new OpenFileDialog { Title = "选择待上传的原始文件", FileName = Path.GetFileName(path) };
            if (dialog.ShowDialog(window) == true)
                await UploadPendingAsync(pending, dialog.FileName, token);
        }

        private async Task UploadPendingAsync(PendingWorkspaceUpload pending, string path, CancellationToken token)
        {
            var documents = _documents ?? throw NotConnected();
            string directory = UploadAccountDirectory() ?? throw NotConnected();
            _uploading = true;
            WorksFileUploadResult result;
            try { result = await documents.UploadFileAsync(path, pending.Request, UploadProgress(), token); }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "SERVICE_404")
            {
                var current = await (_files ?? throw NotConnected()).GetAsync(token);
                if (pending.Request.Account != new RemoteUploadAccount(current.TenantId, current.SubjectId))
                    throw new InvalidOperationException("当前服务账户与待上传文件的账户不同。");
                if (await WorksDocumentClient.InspectUploadFileAsync(path, token) != pending.Request.Source)
                    throw new InvalidOperationException("原文件的内容或属性已改变。请使用原始文件继续。");
                result = new(await documents.ImportFileAsync(path, pending.Request.Key, token), 0);
            }
            await PresentUploadedAsync(result.Document, pending.TeamId, pending.FolderId, result.ReusedBytes, token);
            File.Delete(UploadRecordPath(directory, pending));
            await LoadUploadQueueAsync(token);
        }

        private async Task DiscardUploadAsync(PendingWorkspaceUpload pending, CancellationToken token)
        {
            var documents = _documents ?? throw NotConnected();
            string directory = UploadAccountDirectory() ?? throw NotConnected();
            try { await documents.CancelUploadAsync(new RemoteCancelDocumentUpload(pending.Request.Key, pending.Request.Account), token); }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "SERVICE_404") { }
            File.Delete(UploadRecordPath(directory, pending));
            await RefreshAsync(token);
            Status = "已移除待上传文件。";
        }

        private async Task PresentUploadedAsync(RemoteDocument document, Guid? team, Guid? folder, long reused, CancellationToken token)
        {
            await RefreshAsync(token);
            if ((team is not null || folder is not null) && _snapshot is { } snapshot &&
                snapshot.Files.FirstOrDefault(item => item.DocumentId == document.Id) is { TeamId: null, FolderId: null, TrashedAt: null })
            {
                if ((team is not null && !snapshot.Teams.Any(value => value.Id == team)) ||
                    (folder is not null && !snapshot.Folders.Any(value => value.Id == folder)))
                {
                Status = "文档已上传到个人文件。目标位置已不可用。";
                return;
            }
            try { await ChangeAsync(new MoveRemoteFile(document.Id, team, folder), token); }
            catch (WorksSdkException error) when (error.Diagnostic.Code is "FILE_NAME_CONFLICT" or "FILE_SPACE_REVISION_CONFLICT")
            {
                Status = "文档已上传到个人文件。刷新后可重新选择目标位置。";
                return;
                }
            }
            if (_snapshot?.Files.FirstOrDefault(value => value.DocumentId == document.Id) is { } file) Select(file);
            Status = reused > 0 ? "文档已续传并通过校验。" : "文档已上传。";
        }

        private IProgress<WorksUploadProgress> UploadProgress()
        {
            var operation = _operation;
            return new Progress<WorksUploadProgress>(progress =>
            {
                if (operation is null || !ReferenceEquals(operation, _operation)) return;
                _uploading = true;
                ReportTransfer(operation, new(progress.ConfirmedBytes, progress.TotalBytes));
            });
        }

        private static string UploadRecordPath(string directory, PendingWorkspaceUpload pending) =>
            Path.Combine(directory, pending.Request.Key.ToString("N") + ".json");
    }
}
