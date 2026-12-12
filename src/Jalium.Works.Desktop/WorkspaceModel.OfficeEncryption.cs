using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Threading;
using Jalium.Works.Engine;

namespace Jalium.Works.Desktop;

internal sealed partial class WorkspaceModel
{
    private async Task<DocumentSession?> OpenOfficeSessionAsync(string path, bool allowPrompt, bool autoShow = false)
    {
        // The layout may restore the launch file before the command line is processed.
        autoShow |= _group.Restoring && Application.Current is WorksApplication { InitialFiles: [var launch] } &&
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(launch),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        Task<DocumentSession> Open(string? password) =>
            DocumentStore.OpenFileAsync(path, password, _lifetime.Token, readOnlySlideShows: autoShow);
        try { return await Open(null); }
        catch (OfficePasswordRequiredException)
        {
            if (!allowPrompt)
            {
                Inform("请从最近文件重新打开受密码保护的文档。");
                return null;
            }
        }

        string error = "";
        while (await RequestOfficePasswordAsync("打开受保护的文档", Path.GetFileName(path), error, confirm: false) is { } password)
        {
            try { return await Open(password); }
            catch (OfficePasswordIncorrectException rejected) { error = rejected.Message; }
        }
        return null;
    }

    private async Task<string?> RequestOfficePasswordAsync(string title, string message, string error, bool confirm)
    {
        var content = new OfficePasswordPrompt
        {
            Message = message, Error = error, RequiresConfirmation = confirm, MaximumLength = confirm ? 255 : 1024
        };
        var dialog = new ContentDialog
        {
            Title = title, Content = content, PrimaryButtonText = confirm ? "继续保存" : "打开",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        string? password = null;
        dialog.Opened += (_, _) => _ = dialog.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (dialog.IsVisible) content.FocusPassword();
        });
        dialog.PrimaryButtonClick += (_, e) => e.Cancel = !content.TryReadPassword(out password);
        try { return await _window.ShowContentDialogAsync(dialog) == ContentDialogResult.Primary ? password : null; }
        finally { content.Clear(); }
    }

    private async Task SaveProtectedDocumentAsync(WorkspaceDocument document, string path, string password, SaveOptions options)
    {
        await _group.RecoveryGate.WaitAsync(_lifetime.Token);
        try
        {
            await DocumentStore.SaveProtectedFileAsync(document.Session, path, password,
                options with { PlaintextRecoveryPath = document.RecoveryPath }, _lifetime.Token);
        }
        finally
        {
            if (!File.Exists(document.RecoveryPath))
            {
                document.RecoveryRevision = -1;
                document.RecoveryWorkbookView = null;
            }
            _group.RecoveryGate.Release();
        }
    }
}
