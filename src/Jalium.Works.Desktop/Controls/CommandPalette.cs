using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;

namespace Jalium.Works.Desktop;

[TemplatePart(Name = "PART_CommandQuery", Type = typeof(TextBox))]
[TemplatePart(Name = "PART_ShortcutField", Type = typeof(FrameworkElement))]
public sealed class CommandPalette : Control
{
    internal TextBox? QueryBox { get; private set; }

    static CommandPalette() => DefaultStyleKeyProperty.OverrideMetadata(typeof(CommandPalette),
        new FrameworkPropertyMetadata(typeof(CommandPalette)));

    public override void OnApplyTemplate()
    {
        if (QueryBox is not null) QueryBox.TextChanged -= QueryChanged;
        base.OnApplyTemplate();
        QueryBox = GetTemplateChild("PART_CommandQuery") as TextBox;
        if (QueryBox is null) return;
        if (DataContext is CommandPaletteModel model) QueryBox.Text = model.Query;
        QueryBox.TextChanged += QueryChanged;
    }

    private void QueryChanged(object? sender, TextChangedEventArgs args)
    {
        if (sender is TextBox field && DataContext is CommandPaletteModel { IsOpen: true, Recording: false } model)
            model.Query = field.Text;
    }

    internal void FocusSearch()
    {
        ApplyTemplate();
        if (QueryBox is not { } search || DataContext is not CommandPaletteModel model) return;
        if (search.Text != model.Query) search.Text = model.Query;
        search.Focus();
    }

    internal void FocusRecorder() => (GetTemplateChild("PART_ShortcutField") as FrameworkElement)?.Focus();

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (!e.Handled && DataContext is CommandPaletteModel { IsOpen: true } model && e.Delta != 0)
        {
            model.Page(e.Delta > 0 ? -1 : 1);
            e.Handled = true;
        }
        base.OnMouseWheel(e);
    }
}

internal sealed class CommandPaletteModel : Bindable
{
    private const int PageSize = 6;
    private const ModifierKeys ChordModifiers = ModifierKeys.Control | ModifierKeys.Shift;
    private readonly WorkspaceModel _workspace;
    private WorkspaceAction[] _items = [];
    private WorkspaceAction[] _matches = [];
    private CommandRow[] _rows = [];
    private int _index;
    private string _query = "";
    private UIElement? _returnFocus;
    private WorkspaceAction? _editing;
    private string _candidate = "";
    private string _feedback = "";
    private bool _canSave;
    private bool _saving;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CommandPaletteModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CommandRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(CommandPalette))]
    internal CommandPaletteModel(WorkspaceModel workspace)
    {
        _workspace = workspace;
        Open = new(Show);
        Dismiss = new(() => Close());
        Previous = new(() => Page(-1), () => _index >= PageSize);
        Next = new(() => Page(1), () => Start + PageSize < _matches.Length);
        Cancel = new(CancelEdit, () => !_saving);
        Save = new(() => _ = SaveAsync(), () => _canSave && !_saving);
        Clear = new(ClearShortcut, () => !_saving && Existing.Length > 0);
        ResetSearch = new(() => { Query = ""; FocusSearch(); });
    }

    public WorksCommand Open { get; }
    public WorksCommand Dismiss { get; }
    public WorksCommand Previous { get; }
    public WorksCommand Next { get; }
    public WorksCommand Cancel { get; }
    public WorksCommand Save { get; }
    public WorksCommand Clear { get; }
    public WorksCommand ResetSearch { get; }
    internal bool IsOpen { get; private set; }
    internal bool Recording => _editing is not null;
    private int Start => _index / PageSize * PageSize;
    private string Existing => _editing is null ? "" : WorkspaceShortcuts.For(_workspace.Shortcuts, _editing.Id);

    public Visibility PanelVisibility => UiState.Visible(IsOpen);
    public Visibility SearchVisibility => UiState.Visible(!Recording);
    public Visibility EditVisibility => UiState.Visible(Recording);
    public Visibility EmptyVisibility => UiState.Visible(_matches.Length == 0);
    public Visibility PagesVisibility => UiState.Visible(_matches.Length > PageSize);
    public string Context => _workspace.ActiveTab?.ViewTitle ?? "工作区";
    public string Count => _matches.Length == 0 ? "无匹配" : $"{Start + 1} – {Start + _rows.Length}  /  {_matches.Length}";
    public string SelectedLabel => _matches.Length == 0 ? "" : _matches[_index].Title;
    public string EditTitle => _editing is null ? "" : $"{_editing.Group}  ·  {_editing.Title}";
    public string KeyDisplay => _candidate.Length != 0 ? _candidate : _canSave ? "移除快捷键" : "请按下组合键";
    public string Feedback => _feedback;
    public CommandRow[] Rows => _rows;
    public string Query
    {
        get => _query;
        set { if (Set(ref _query, value ?? "") && IsOpen && !Recording) Filter(); }
    }

    private void Show()
    {
        if (IsOpen || !_workspace.CanRunCommands || InputMethod.IsComposing) return;
        _returnFocus = Keyboard.FocusedElement as UIElement;
        _workspace.Window.WorkspaceView.CancelTabDrag();
        _workspace.DismissTabMenu();
        if (_workspace.Window.WorkspaceView.Palette is not { } palette) return;
        palette.DataContext = this;
        Query = "";
        _items = _workspace.Actions().ToArray();
        IsOpen = true;
        Notify(nameof(Context));
        Notify(nameof(PanelVisibility));
        Filter();
        FocusSearch();
    }

    private void FocusSearch() => _workspace.Window.Dispatcher.BeginInvoke(() =>
    {
        if (IsOpen && !Recording) _workspace.Window.WorkspaceView.Palette?.FocusSearch();
    });

    internal void Close(bool restoreFocus = true)
    {
        if (!IsOpen) return;
        IsOpen = false;
        Notify(nameof(PanelVisibility));
        _editing = null;
        _items = _matches = [];
        _rows = [];
        _index = 0;
        Notify(nameof(Rows));
        NotifyMode();
        Query = "";
        var prior = _returnFocus;
        _returnFocus = null;
        if (!restoreFocus) return;
        if (prior is { IsVisible: true, IsEnabled: true } && prior.Focus()) return;
        _workspace.ActiveTab?.Editor.Activate();
    }

    private void Filter()
    {
        _matches = WorkspaceCommandSearch.Find(_items, Query, _workspace.Shortcuts);
        _index = 0;
        ShowPage();
    }

    private void ShowPage()
    {
        _rows = _matches.Skip(Start).Take(PageSize).Select((item, offset) =>
            new CommandRow(this, item, offset == _index - Start, WorkspaceShortcuts.For(_workspace.Shortcuts, item.Id))).ToArray();
        Notify(nameof(Rows));
        Notify(nameof(SelectedLabel));
        Notify(nameof(Count));
        Notify(nameof(EmptyVisibility));
        Notify(nameof(PagesVisibility));
        Previous.Requery();
        Next.Requery();
    }

    private void Select(int at)
    {
        if (_matches.Length == 0) return;
        int previous = _index;
        _index = Math.Clamp(at, 0, _matches.Length - 1);
        if (previous / PageSize != _index / PageSize) ShowPage();
        else if (previous != _index)
        {
            _rows[previous - Start].Selected = false;
            _rows[_index - Start].Selected = true;
            Notify(nameof(SelectedLabel));
        }
    }

    internal void Page(int offset)
    {
        if (!Recording && (offset > 0 ? Start + PageSize < _matches.Length : Start > 0))
            Select(Start + offset * PageSize);
    }

    internal void Invoke(WorkspaceAction action)
    {
        if (!IsOpen || Recording || !_workspace.CanRunCommands || !action.Available()) return;
        Close();
        Run(action);
    }

    private void Run(WorkspaceAction action)
    {
        try
        {
            if (!action.Available()) { _workspace.Inform("当前文档暂时无法执行此命令。"); return; }
            var previous = _workspace.ActiveTab;
            action.Invoke();
            if (_workspace.ActiveTab is { } opened && opened != previous && !opened.Editor.IsKeyboardFocusWithin)
                _workspace.Window.Dispatcher.BeginInvoke(() =>
                {
                    if (IsOpen || _workspace.ActiveTab != opened || !_workspace.CanRunCommands) return;
                    opened.Frame.UpdateLayout();
                    if (!opened.Editor.IsKeyboardFocusWithin) opened.Editor.Activate();
                });
        }
        catch (Exception error) when (error is not OutOfMemoryException) { _workspace.Inform(error.Message); }
    }

    internal void Edit(WorkspaceAction item)
    {
        if (!item.CanAssign || _saving || !IsOpen || Recording) return;
        _editing = item;
        NotifyMode();
        _workspace.Window.WorkspaceView.Palette?.FocusRecorder();
        SetCandidate(Existing, Existing.Length == 0 ? "按下组合键后，可在这里确认。" : "按下新组合键即可更改，原有默认键仍可使用。");
    }

    internal void ShortcutsChanged()
    {
        if (!IsOpen) return;
        if (!Recording) Filter();
        else if (!_saving) Validate(_candidate);
    }

    private void NotifyMode()
    {
        Notify(nameof(EditVisibility));
        Notify(nameof(SearchVisibility));
        Notify(nameof(EditTitle));
    }

    private void SetCandidate(string chord, string message, bool save = false)
    {
        _candidate = chord;
        _canSave = save;
        _feedback = message;
        Notify(nameof(KeyDisplay));
        Notify(nameof(Feedback));
        Save.Requery();
        Clear.Requery();
        Cancel.Requery();
    }

    private void Validate(string chord)
    {
        if (!WorkspaceShortcuts.IsAllowed(chord))
        {
            SetCandidate("", "该按键已保留或不适用，请换一个组合。");
            return;
        }
        var other = WorkspaceShortcuts.Owner(_workspace.Shortcuts, chord);
        if (other is not null && other != _editing?.Id)
        {
            string title = _items.FirstOrDefault(item => item.Id == other)?.Title ?? other;
            SetCandidate(chord, $"已用于「{title}」，请先移除原快捷键或换一个组合。");
        }
        else SetCandidate(chord, other is null ? "可以使用，按 Enter 保存到本机。" : "这是当前快捷键。", other is null);
    }

    private void ClearShortcut() => SetCandidate("", "按 Enter 移除自定义快捷键，默认快捷键仍可使用。", true);

    private void CancelEdit()
    {
        if (_saving) return;
        _editing = null;
        NotifyMode();
        FocusSearch();
    }

    private async Task SaveAsync()
    {
        if (_editing is not { } item || !_canSave || _saving) return;
        _saving = true;
        string chord = _candidate;
        SetCandidate(chord, "正在保存…");
        try
        {
            await _workspace.ChangeShortcutAsync(item.Id, chord);
            _saving = false;
            if (!ReferenceEquals(_editing, item)) return;
            CancelEdit();
            Filter();
            Select(Array.IndexOf(_matches, item));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _saving = false;
            if (ReferenceEquals(_editing, item))
                SetCandidate(chord, $"快捷键未保存。{error.Message}", true);
        }
    }

    // Intercept workspace shortcuts while the palette has focus, but leave text entry and IME
    // candidate navigation with Jalium. Modifier keys must never become recorded actions.
    internal bool Route(KeyEventArgs e)
    {
        if (InputMethod.IsComposing) return true;
        var modifiers = e.KeyboardModifiers;
        if (IsOpen)
        {
            if (Recording)
            {
                e.Handled = true;
                if (_saving || e.IsRepeat || e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift) return true;
                if (e.Key == Key.Escape) CancelEdit();
                else if (modifiers == ModifierKeys.None && e.Key == Key.Enter) Save.Execute(null);
                else if (modifiers == ModifierKeys.None && e.Key is Key.Back or Key.Delete) Clear.Execute(null);
                else Validate(Chord(e));
                return true;
            }
            if (e.Key == Key.Escape || e.Key == Key.P && modifiers == ChordModifiers)
            {
                if (!e.IsRepeat) Close();
            }
            else if (e.Key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift)
                Select(_index + (modifiers == ModifierKeys.None ? 1 : -1));
            else if (modifiers != ModifierKeys.None) return true;
            else switch (e.Key)
            {
                case Key.Up: Select(_index - 1); break;
                case Key.Down: Select(_index + 1); break;
                case Key.PageDown: Page(1); break;
                case Key.PageUp: Page(-1); break;
                case Key.Enter:
                    if (!e.IsRepeat && _matches.Length > 0) Invoke(_matches[_index]);
                    break;
                case Key.F2:
                    if (_matches.Length > 0) Edit(_matches[_index]);
                    break;
                default: return true;
            }
        }
        else
        {
            if (modifiers != ChordModifiers || !_workspace.CanRunCommands) return false;
            if (e.Key == Key.P)
            {
                if (!e.IsRepeat) Show();
            }
            else
            {
                var chord = Chord(e);
                if (!WorkspaceShortcuts.IsAllowed(chord) ||
                    WorkspaceShortcuts.Owner(_workspace.Shortcuts, chord) is not { } owner) return false;
                var item = _workspace.Actions().FirstOrDefault(action => action.CanAssign && action.Id == owner);
                if (item is null) return false;
                if (!e.IsRepeat) Run(item);
            }
        }
        e.Handled = true;
        return true;
    }

    private static string Chord(KeyEventArgs e)
    {
        if (e.KeyboardModifiers != ChordModifiers) return "";
        return WorkspaceShortcuts.Prefix + (e.Key switch
        {
            >= Key.A and <= Key.Z => ((char)('A' + (e.Key - Key.A))).ToString(),
            >= Key.D0 and <= Key.D9 => ((char)('0' + (e.Key - Key.D0))).ToString(),
            >= Key.F1 and <= Key.F12 => "F" + (e.Key - Key.F1 + 1),
            _ => ""
        });
    }
}

internal sealed class CommandRow : Bindable
{
    private bool _selected;

    internal CommandRow(CommandPaletteModel owner, WorkspaceAction item, bool selected, string custom)
    {
        _selected = selected;
        Title = item.Title;
        Group = item.Group;
        Icon = item.Icon;
        bool enabled = item.Available();
        Shortcut = enabled ? custom.Length > 0 ? custom : item.Shortcut : "暂不可用";
        ShortcutVisibility = UiState.Visible(Shortcut.Length > 0);
        AssignVisibility = UiState.Visible(item.CanAssign);
        Run = new(() => owner.Invoke(item), () => enabled);
        Edit = new(() => owner.Edit(item));
    }

    public string Title { get; }
    public string Group { get; }
    public string Icon { get; }
    public string Shortcut { get; }
    public string AccessibleName => $"{Group}，{Title}，{Shortcut}";
    public string EditLabel => $"设置「{Title}」的快捷键";
    public bool Selected
    {
        get => _selected;
        internal set { if (Set(ref _selected, value)) Notify(nameof(SelectionVisibility)); }
    }
    public Visibility SelectionVisibility => UiState.Visible(Selected);
    public Visibility ShortcutVisibility { get; }
    public Visibility AssignVisibility { get; }
    public WorksCommand Run { get; }
    public WorksCommand Edit { get; }
}
