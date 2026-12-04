using System.ComponentModel;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed partial class RemoteFilesWorkspace
{
    private readonly Func<Stream, string, RemoteDocumentVersion, CancellationToken, Task> _openHistorySnapshot;

    private sealed partial class View
    {
        private async Task ShowHistoryAsync(CancellationToken token)
        {
            if (_documents is not { } client || _selected is not { TrashedAt: null } file ||
                Window.GetWindow(_owner) is not WorksWindow window)
                return;

            await using var history = new DocumentHistoryView(client, file.DocumentId, file.Name, token);
            var dialog = new ContentDialog
            {
                Title = "版本历史", Content = new DocumentHistoryPane { DataContext = history },
                Width = Math.Min(870, Math.Max(440, window.ActualWidth - 54)),
                PrimaryButtonText = "打开只读快照", CloseButtonText = "关闭",
                IsPrimaryButtonEnabled = false
            };
            history.PropertyChanged += UpdateSnapshotButton;
            dialog.Opened += (_, _) => history.Refresh.Execute(null);
            using var closeWithWorkspace = token.Register(() => _ = _owner.Dispatcher.BeginInvoke(dialog.Hide));
            ContentDialogResult result;
            try { result = await window.ShowContentDialogAsync(dialog); }
            finally
            {
                history.PropertyChanged -= UpdateSnapshotButton;
                await history.StopAsync();
            }

            token.ThrowIfCancellationRequested();
            if (history.RestoreRequested) await RefreshAsync(token);
            if (result != ContentDialogResult.Primary || history.Selected is not { } version) return;
            if (version.Bytes is < 1 or > 96L * 1024 * 1024 || version.Sha256 is not { Length: 64 })
                throw new InvalidDataException("版本文件大小或摘要无效。");

            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            readTimeout.CancelAfter(OperationTimeout);
            using var content = new MemoryStream((int)version.Bytes);
            await DownloadVerifiedAsync(client, file.DocumentId, version, content, readTimeout.Token);
            await _owner._openHistorySnapshot(content, file.Name, version, readTimeout.Token);

            void UpdateSnapshotButton(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(DocumentHistoryView.CanOpen))
                    dialog.IsPrimaryButtonEnabled = history.CanOpen;
            }
        }
    }
}
