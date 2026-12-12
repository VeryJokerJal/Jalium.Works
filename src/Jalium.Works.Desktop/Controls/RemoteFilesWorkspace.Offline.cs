using Jalium.UI;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class RemoteFilesWorkspace
{
    private sealed record OfflineRow(string Title, string Detail, string Icon, string OpenName, string EditName, string EditCaption, string RemoveName,
        Visibility EditVisible, WorksCommand Open, WorksCommand Edit, WorksCommand Remove);

    private sealed partial class View
    {
        private readonly WorksOfflineFileCache _offlineCache;
        private readonly Func<Stream, WorksOfflineFile, CancellationToken, Task> _openOffline;
        private readonly Func<WorksOfflineFileCache, WorksOfflineFile, CancellationToken, Task> _openOfflineEditing;
        private readonly Action<WorksOfflineCatalog> _applyOfflineCatalog;
        private readonly Func<WorksOfflineFile, Task<bool>> _confirmOfflineRemoval;
        private bool _showOffline;
        private WorksDownloadProgress? _transferProgress;

        public WorksCommand ToggleOffline { get; }
        public WorksCommand SaveOffline { get; }
        public WorksCommand SyncOffline { get; }
        public OfflineRow[] OfflineRows { get; private set; } = [];
        public string FileSpaceTitle => _showOffline ? "离线文件" : "文件空间";
        public string OfflineToggleLabel => _showOffline ? "返回文件空间" : "离线文件";
        public string OfflineUsage { get; private set; } = "";
        public double OfflineUsagePercent { get; private set; }
        public Visibility OfflineVisible => UiState.Visible(_showOffline);
        public Visibility OfflineEmpty => UiState.Visible(OfflineRows.Length == 0);
        public Visibility OfflineSyncVisible => UiState.Visible(_showOffline && _files is not null && OfflineRows.Length != 0);

        internal void ReloadOfflineCatalog()
        {
            if (_showOffline && _operation is null) _ = RunAsync(LoadOfflineAsync);
        }

        private async Task ToggleOfflineAsync(CancellationToken token)
        {
            if (!_showOffline) await LoadOfflineAsync(token);
            _showOffline = !_showOffline;
            BindSearch();
            foreach (string property in new[] { nameof(FileSpaceTitle), nameof(OfflineToggleLabel), nameof(LoginVisible), nameof(BrowserVisible),
                nameof(TitleActions), nameof(OfflineVisible), nameof(OfflineSyncVisible), nameof(FolderSelected), nameof(ReceivedDelegationsVisibility) })
                Notify(property);
        }

        private async Task LoadOfflineAsync(CancellationToken token)
        {
            var catalog = await _offlineCache.InspectAsync(token);
            _applyOfflineCatalog(catalog);
            OfflineRows = [.. catalog.Files.OrderBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(file => file.Id).Select(CreateOfflineRow)];
            OfflineUsage = $"{LocalBytes(catalog.UsedBytes)} / {LocalBytes(catalog.MaximumBytes)}";
            OfflineUsagePercent = Math.Clamp(catalog.UsedBytes * 100d / catalog.MaximumBytes, 0, 100);
            foreach (string property in new[] { nameof(OfflineRows), nameof(OfflineEmpty), nameof(OfflineUsage),
                nameof(OfflineUsagePercent), nameof(OfflineSyncVisible) })
                Notify(property);
        }

        private OfflineRow CreateOfflineRow(WorksOfflineFile file)
        {
            string label = file.Version is { } saved ? $"修订 {saved.Revision} · {LocalBytes(saved.Bytes)}" : "等待下载";
            if (file.Version is not null && file.PendingVersion is not null) label += " · 更新待继续";
            string status = file.Editing switch
            {
                { HasPendingChanges: true, WriteAccessUnavailable: true } => " · 已保留本机修改",
                { HasPendingChanges: true } => " · 离线待同步",
                { IsConflictCopy: true } => " · 已保存冲突副本",
                _ => ""
            };
            bool edit = file.Editing is not null || WorksOfflineFileCache.CanStartEdit(file);
            return new(file.Name, $"{label}{status} · {file.Account.ServiceAddress.Host}", Glyph(file.Kind),
                $"打开离线文件 {file.Name}", $"编辑离线文件 {file.Name}", file.Editing?.IsConflictCopy == true ? "编辑冲突副本" : "编辑",
                $"移除离线文件 {file.Name}", UiState.Visible(edit),
                Command(async token =>
                {
                    var copy = await _offlineCache.OpenReadAsync(file.Id, token);
                    await using var input = copy.Content;
                    await _openOffline(input, copy.File, token);
                    Status = "已打开离线副本。";
                }, () => file.Version is not null),
                Command(token => _openOfflineEditing(_offlineCache, file, token), () => edit),
                Command(async token =>
                {
                    if (!await _confirmOfflineRemoval(file)) return;
                    await _offlineCache.RemoveAsync(file.Id, discardEdits: file.Editing?.HasPendingChanges == true, token);
                    await LoadOfflineAsync(token);
                    Status = "已移除本机离线副本。";
                }, () => true));
        }

        private async Task PinOfflineAsync(CancellationToken token)
        {
            if (_selected is not { TrashedAt: null } file || _files is not { } remote) return;
            var pinned = await _offlineCache.PinAsync(remote, file.DocumentId, TransferProgress(), token);
            Status = $"已保存「{pinned.Name}」的离线副本。";
        }

        private async Task SyncOfflineAsync(CancellationToken token)
        {
            if (_files is not { } remote) return;
            var result = await _offlineCache.SynchronizeEditingAsync(remote, TransferProgress(), UploadProgress(), token);
            await LoadOfflineAsync(token);
            if (result.ConflictCopies != 0 || result.Uploaded != 0) await RefreshAsync(token);
            Status = $"已更新 {result.Updated} 个文件，{result.Current} 个文件已是最新。" +
                (result.Uploaded == 0 ? "" : $" 已提交 {result.Uploaded} 个离线修订。") +
                (result.ConflictCopies == 0 ? "" : $" 已保留 {result.ConflictCopies} 个冲突副本。") +
                (result.PendingEdits == 0 ? "" : $" {result.PendingEdits} 份本机修改待同步。") +
                (result.Unavailable == 0 ? "" : $" {result.Unavailable} 个原文件当前不可访问。");
        }

        private IProgress<WorksDownloadProgress> TransferProgress()
        {
            var operation = _operation;
            return new Progress<WorksDownloadProgress>(progress =>
            {
                if (operation is null || !ReferenceEquals(operation, _operation)) return;
                _uploading = false;
                ReportTransfer(operation, progress);
            });
        }

        private void ReportTransfer(CancellationTokenSource? operation, WorksDownloadProgress progress)
        {
            if (operation is null || !ReferenceEquals(operation, _operation)) return;
            if (_uploading && progress.CompletedBytes > _transferProgress.GetValueOrDefault().CompletedBytes)
                operation.CancelAfter(OperationTimeout);
            _transferProgress = progress;
            NotifyTransferState();
        }

        private void FinishTransfer()
        {
            _uploading = false;
            if (_transferProgress is null) return;
            _transferProgress = null;
            NotifyTransferState();
        }

        private void NotifyTransferState()
        {
            Notify(nameof(TransferText));
            Notify(nameof(TransferPercent));
            Notify(nameof(TransferVisible));
        }

        public string TransferText => _transferProgress is { } step
            ? $"{(_uploading ? "上传" : "下载")} {LocalBytes(step.CompletedBytes)} / {LocalBytes(step.TotalBytes)}" : "";
        public Visibility TransferVisible => UiState.Visible(_transferProgress is not null);
        public double TransferPercent => _transferProgress is { TotalBytes: > 0 } step ? step.CompletedBytes * 100d / step.TotalBytes : 0;

        private static string LocalBytes(long bytes) => bytes == 0 ? "0 KB" : Bytes(bytes);
    }
}
