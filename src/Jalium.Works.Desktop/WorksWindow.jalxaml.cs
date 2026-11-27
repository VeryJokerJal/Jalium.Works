using System.ComponentModel;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Desktop;

public partial class WorksWindow : Window
{
    private readonly WorkspaceModel _model;
    private bool _approvedClose;
    private bool _closing;

    public WorksWindow()
    {
        InitializeComponent();
        _model = new WorkspaceModel(this);
        DataContext = _model;
        if (Workspace is null)
            throw new InvalidOperationException("工作区窗口布局缺少 Workspace。");
        Workspace.DragRequested += (_, _) => DragMove();
        Workspace.MaximizeRequested += (_, _) => ToggleMaximize();
        StateChanged += (_, _) => _model.WindowStateChanged();
        Shown += InitializeWorkspace;
        Closing += OnClosing;
        SystemParameters.StaticPropertyChanged += SystemAppearanceChanged;
        Closed += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= SystemAppearanceChanged;
            _model.Dispose();
        };
        PreviewKeyDown += RouteShortcut;
    }

    private async void InitializeWorkspace(object? sender, EventArgs e)
    {
        Shown -= InitializeWorkspace;
        await _model.Run(_model.InitializeAsync);
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_approvedClose)
            return;
        e.Cancel = true;
        if (_closing)
            return;
        _closing = true;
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

    internal void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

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
        var modifiers = Keyboard.Modifiers;
        if ((modifiers & ModifierKeys.Control) == 0)
            return;
        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        if (_model.InProductWorkspace && e.Key is Key.S or Key.N or Key.F or Key.Z or Key.Y or Key.P or Key.W)
            return;
        switch (e.Key)
        {
            case Key.S: _model.SaveActive(shift); break;
            case Key.O: _model.OpenCommand.Execute(null); break;
            case Key.N: _model.NewTextCommand.Execute(null); break;
            case Key.OemComma: _model.ShowAppearanceSettings(); break;
            case Key.F when _model.ActiveTab is not null: _model.ActiveTab.Editor.Find(); break;
            case Key.F or Key.K:
                _model.GoHome();
                if (Workspace is { } workspace)
                    Dispatcher.BeginInvoke(workspace.FocusSearch);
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
}
