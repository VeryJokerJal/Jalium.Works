using System.ComponentModel;
using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

public partial class WorksWindow : Window
{
    private readonly WorkspaceModel _model;
    private bool _approvedClose;
    private bool _closing;

    public WorksWindow() : this(new WorkspaceGroup(), restoreWorkspace: true) { }

    internal WorksWindow(WorkspaceGroup group, bool restoreWorkspace = false)
    {
        InitializeComponent();
        _model = new WorkspaceModel(this, group);
        DataContext = _model;
        if (Workspace is null)
            throw new InvalidOperationException("工作区窗口布局缺少 Workspace。");
        if (restoreWorkspace) Shown += InitializeWorkspace;
        else _model.InitializeDetachedWindow();
        Activated += (_, _) => group.WindowActivated(_model);
        Deactivated += (_, _) => Workspace.CancelLocalTabDragOnDeactivation();
        Closing += OnClosing;
        SystemParameters.StaticPropertyChanged += SystemAppearanceChanged;
        Closed += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= SystemAppearanceChanged;
            _model.Dispose();
        };
        PreviewKeyDown += RouteShortcut;
        KeyDown += ExitReadingOnEscape;
        StateChanged += ReadingWindowStateChanged;
        AllowDrop = true;
        WorkspaceControl.BindWaylandTabDrop(this);
        DragOver += FileDragOver;
        Drop += FileDrop;
    }

    internal WorkspaceModel Model => _model;
    internal WorkspaceControl WorkspaceView => Workspace;
    internal bool IsClosingWorkspace => _closing || _approvedClose;

    internal void CloseApproved()
    {
        _approvedClose = true;
        Close();
    }

    internal void SetWorkspaceInputEnabled(bool enabled)
    {
        if (!enabled) Workspace.CancelTabDrag();
        Workspace.IsEnabled = enabled;
    }

    internal Task<ContentDialogResult> ShowContentDialogAsync(ContentDialog dialog) =>
        ShowContentDialogAsync(this, dialog);

    internal static Task<ContentDialogResult> ShowContentDialogAsync(Window owner, ContentDialog dialog)
    {
        if (!owner.IsActive) owner.Activate();
        if (Application.Current is not { } application || ReferenceEquals(application.MainWindow, owner))
            return dialog.ShowAsync();

        // Jalium's popup host falls back to MainWindow on platforms without a native active-window handle.
        var previous = application.MainWindow;
        application.MainWindow = owner;
        try { return dialog.ShowAsync(); }
        finally { application.MainWindow = previous; }
    }

    private async void InitializeWorkspace(object? sender, EventArgs e)
    {
        Shown -= InitializeWorkspace;
        await _model.Run(_model.InitializeAsync);
#if WORKS_VERIFY_SERVICE_RECOVERY
        if (Environment.GetEnvironmentVariable("JALIUM_WORKS_VERIFY_SERVICE") == "1")
        {
            await VerifyServiceRecoveryAsync();
            return;
        }
#endif
#if WORKS_VERIFY_DISPLAY_RECOVERY
        if (Environment.GetEnvironmentVariable("JALIUM_WORKS_VERIFY_DISPLAY") is "reset" or "software")
        {
            await VerifyDisplayRecoveryAsync();
            return;
        }
#endif
#if WORKS_VERIFY_WORD_TYPOGRAPHY
        if (Environment.GetEnvironmentVariable("JALIUM_WORKS_VERIFY_WORD_TYPOGRAPHY") == "1")
            await VerifyWordTypographyAsync();
        if (Environment.GetEnvironmentVariable("JALIUM_WORKS_VERIFY_WORD_PARAGRAPH_TABS") == "1")
            await VerifyWordParagraphTabsAsync();
#endif
#if WORKS_VERIFY_EDITOR_LIFETIME
        if (Environment.GetEnvironmentVariable("JALIUM_WORKS_VERIFY_COMMANDS") is "configure" or "restart")
            await VerifyCommandsAsync();
        var suite = Environment.GetEnvironmentVariable("JALIUM_WORKS_VERIFY_EDITOR_LIFETIME");
        if (suite is "1" or "editors" or "workspace" or "charts" or "shapes" or "search")
            await VerifySdkEditorLifetimeAsync(suite);
#endif
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_approvedClose)
            return;
        e.Cancel = true;
        if (_closing)
            return;
        _closing = true;
        Workspace?.CancelTabDrag();
        try
        {
            if (await _model.CanCloseWindowAsync())
            {
                _approvedClose = true;
                _ = Dispatcher.BeginInvoke(Close);
            }
        }
        catch (Exception error)
        {
            _model.Inform(error.Message);
        }
        finally { _closing = false; }
    }

    internal void RevealTab(DocumentTab tab, bool restoreFocus = false) => Workspace?.RevealTab(tab, restoreFocus);

    internal bool ApplyAppearance(WorksAppearanceMode mode, bool reduceMotion)
    {
        WorksAppearance.SetReduceMotion(this, reduceMotion || !SystemParameters.ClientAreaAnimation);
        return Application.Current is WorksApplication app && app.ApplyAppearance(mode);
    }

    private void SystemAppearanceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(SystemParameters.HighContrast) or nameof(SystemParameters.ClientAreaAnimation))
            _ = Dispatcher.BeginInvoke(_model.ApplyAppearance);
    }

    private void RouteShortcut(object sender, KeyEventArgs e)
    {
        if (e.Handled)
            return;
        if (_model.CommandSearch.Route(e)) return;
        if (Workspace?.RouteTabKeys(_model, e) == true) return;
        if (e.Key == Key.Escape && (Workspace?.CancelTabDrag() == true || _model.DismissTabMenu()))
        {
            e.Handled = true;
            return;
        }
        var modifiers = e.KeyboardModifiers;
        if (e.Key == Key.F1 && modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            _model.HelpCommand.Execute(null);
            return;
        }
        if (e.Key == Key.F11 && modifiers == ModifierKeys.None && ToggleReadingFullScreen())
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F9 && (modifiers == ModifierKeys.None || modifiers == (ModifierKeys.Control | ModifierKeys.Alt)) &&
            _model.ActiveTab?.Editor is ExcelEditor excelEditor)
        {
            e.Handled = true;
            _model.RecalculateOpenWorkbooks(excelEditor);
            return;
        }
        if ((modifiers & ModifierKeys.Control) == 0)
            return;
        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        if (_model.InProductWorkspace && e.Key is Key.S or Key.N or Key.F or Key.H or Key.Z or Key.Y or Key.P or Key.W)
            return;
        switch (e.Key)
        {
            case Key.Q when modifiers == (ModifierKeys.Control | ModifierKeys.Shift): _model.ExitWorkspaceCommand.Execute(null); break;
            case Key.V when modifiers == ModifierKeys.Control && TryOpenClipboardFiles(): break;
            case Key.S when _model.ActiveTab is { } document:
                (shift ? document.SaveAsCommand : document.SaveCommand).Execute(null);
                break;
            case Key.O: _model.OpenCommand.Execute(null); break;
            case Key.N: _model.NewTextCommand.Execute(null); break;
            case Key.OemComma: _model.ShowAppearanceSettings(); break;
            case Key.F when _model.ActiveTab is { } find: find.FindCommand.Execute(null); break;
            case Key.H when _model.ActiveTab?.Editor is ExcelEditor excel: excel.FindAndReplace(); break;
            case Key.H when _model.ActiveTab?.Editor is PowerPointEditor slides: slides.FindAndReplace(); break;
            case Key.F or Key.K:
                if (!_model.TemplatesCurrent && !_model.OpenCenterCurrent) _model.GoHome();
                if (WorkspaceSearch is { } search)
                    Dispatcher.BeginInvoke(() =>
                    {
                        search.Focus();
                        search.SelectAll();
                    });
                break;
            case Key.Z when _model.ActiveTab is { } undo:
                if (shift) undo.Redo(); else undo.Undo();
                break;
            case Key.Y when _model.ActiveTab is { } redo: redo.Redo(); break;
            case Key.P when _model.ActiveTab is { } preview: preview.PreviewCommand.Execute(null); break;
            case Key.W when _model.ActiveTab is { } close: close.CloseCommand.Execute(null); break;
            default: return;
        }
        e.Handled = true;
    }

    private bool TryOpenClipboardFiles()
    {
        try
        {
            if (Clipboard.GetDataObject() is not { } data) return false;
            var paths = WorksClipboardHost.FilePaths(data);
            if (!paths.Any(IsWorkspaceFile)) return false;
            _ = _model.Run(() => OpenTransferredFilesAsync(paths));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _model.Inform(error.Message);
        }
        return true;
    }

    private void FileDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return;
        bool accepted = (e.AllowedEffects & DragDropEffects.Copy) != 0 && WorksClipboardHost.FilePaths(e.Data).Any(IsWorkspaceFile);
        e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        if (!accepted) return;
        e.Handled = true;
        e.SetDropDescription(DropImageType.Copy, "用 Jalium Works 打开文件", null);
    }

    private async void FileDrop(object sender, DragEventArgs e)
    {
        if ((e.AllowedEffects & DragDropEffects.Copy) == 0 || !e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false)) return;
        var paths = WorksClipboardHost.FilePaths(e.Data);
        if (!paths.Any(IsWorkspaceFile)) return;
        e.Handled = true;
        e.Effects = DragDropEffects.Copy;
        await _model.Run(() => OpenTransferredFilesAsync(paths));
    }

    private async Task OpenTransferredFilesAsync(ImmutableArray<string> paths)
    {
        const int maximumFiles = 12;
        var candidates = paths.Where(path => IsWorkspaceFile(path) && !Directory.Exists(path)).Distinct(WorkspaceModel.PathComparer).Take(maximumFiles).ToArray();
        int skipped = paths.Length - candidates.Length;
        var failures = new List<string>();
        foreach (var path in candidates)
        {
            try { await _model.OpenPathAsync(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or InvalidOperationException or ArgumentException)
            { failures.Add($"{Path.GetFileName(path)} · {error.Message}"); }
        }
        if (failures.Count != 0)
            _model.Inform($"有 {failures.Count} 个文件无法打开。{failures[0]}" + (skipped > 0 ? $"另有 {skipped} 个条目未打开。" : ""));
        else if (skipped > 0)
            _model.Inform($"已打开 {candidates.Length} 个文件，跳过 {skipped} 个条目。每次最多处理 12 个文件。");
    }

    private static bool IsWorkspaceFile(string path) => !string.IsNullOrWhiteSpace(path) && System.IO.Path.IsPathFullyQualified(path);
}
