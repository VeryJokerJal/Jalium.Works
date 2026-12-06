using Jalium.UI;
using Jalium.UI.Input;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private WorkspaceWindowPlacement? _readingWindowPlacement;

    internal bool IsReadingFullScreen => WindowState == WindowState.FullScreen;

    internal bool ToggleReadingFullScreen()
    {
        if (ExitReadingFullScreen()) return true;
        if (!IsEnabled || IsClosingWorkspace ||
            WindowState is not (WindowState.Normal or WindowState.Maximized) ||
            _model.ActiveTab is not { } tab)
            return false;
        if (tab.Editor.HasPendingInput && !tab.Editor.TryCommitPendingInput())
            return false;

        Workspace.CancelTabDrag();
        _model.DismissTabMenu();
        _readingWindowPlacement = CaptureWorkspacePlacement();
        ToggleFullScreen();
        if (!IsReadingFullScreen) return false;
        RestoreReadingFocus();
        return true;
    }

    internal bool ExitReadingFullScreen()
    {
        if (!IsReadingFullScreen) return false;
        ToggleFullScreen();
        RestoreReadingFocus();
        return true;
    }

    private void RestoreReadingFocus()
    {
        if (_model.ActiveTab?.Editor is { IsKeyboardFocusWithin: false } editor)
            editor.Activate();
    }

    private void ReadingWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState is WindowState.Normal or WindowState.Maximized)
            _readingWindowPlacement = null;
        _model.RefreshReadingView();
    }

    private void ExitReadingOnEscape(object sender, KeyEventArgs e)
    {
        if (!e.Handled && e.Key == Key.Escape && e.KeyboardModifiers == ModifierKeys.None && ExitReadingFullScreen())
            e.Handled = true;
    }
}
