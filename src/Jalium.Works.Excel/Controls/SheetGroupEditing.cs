using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private DocumentSession? _tabSession;
    private EventHandler<WorksheetTabSelection>? _tabsChangedHandler;
    private EventHandler<Guid>? _windowChangedHandler;
    private WorksheetTabSelection? _tabSelection;
    private Guid _groupAnchor;
    private bool _searchTabNavigation;
    private SheetTabPress? _sheetTabPress;

    private bool HasSheetGroup => _tabSelection is { SelectedSheetIds.Length: > 1 };
    private bool HasGridGroup => HasSheetGroup && _workbook is { } book &&
        book.Sheets.Count(sheet => !sheet.IsChartSheet && _tabSelection!.SelectedSheetIds.Contains(sheet.Id)) > 1;

    private void ObserveWorksheetTabs()
    {
        StopObservingWorksheetTabs();
        _tabSession = Session;
        if (_tabSession is not null)
        {
            var binding = CaptureSessionBinding();
            _tabsChangedHandler = (sender, _) => OnWorksheetViewChanged(sender, binding, null);
            _windowChangedHandler = (sender, windowId) => OnWorksheetViewChanged(sender, binding, windowId);
            _tabSession.WorksheetTabsChanged += _tabsChangedHandler;
            _tabSession.WorkbookWindowChanged += _windowChangedHandler;
        }
        _tabSelection = null;
        _selectedSheet = Guid.Empty;
        _groupAnchor = Guid.Empty;
        _sheetTabPress = null;
        _views.Clear();
    }

    private void StopObservingWorksheetTabs()
    {
        if (_tabSession is null) return;
        _tabSession.WorksheetTabsChanged -= _tabsChangedHandler;
        _tabSession.WorkbookWindowChanged -= _windowChangedHandler;
        _tabsChangedHandler = null;
        _windowChangedHandler = null;
        _tabSession = null;
    }

    private void OnWorksheetViewChanged(object? sender, object? binding, Guid? windowId)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnWorksheetViewChanged(sender, binding, windowId));
            return;
        }
        if (!IsCurrentSessionBinding(binding) || !ReferenceEquals(sender, _tabSession) || _workbook is not { } workbook)
            return;
        bool relevant = windowId is { } window
            ? window == (ScopedWorkbookWindowId ?? workbook.PrimaryWindowId)
            : ScopedWorkbookWindowId is null;
        if (relevant) RefreshWindowTabs(viewChanged: windowId is not null);
    }

    private void RefreshWindowTabs(bool viewChanged)
    {
        if (_tabSession is not { } session || _workbook is null) return;
        var latest = session.GetWorksheetTabs(ScopedWorkbookWindowId);
        if (WorksheetTabs.Equal(_tabSelection, latest))
        {
            if (viewChanged)
            {
                _views.Remove(_selectedSheet);
                BindGrid(resetView: true);
                _tools.RefreshSheets(_workbook.Sheets, _selectedSheet);
            }
            return;
        }
        bool changingSheet = _selectedSheet != latest.ActiveSheetId;
        if (HasSheetGroup != (latest.SelectedSheetIds.Length > 1) ||
            _tabSelection?.SelectedSheetIds.SequenceEqual(latest.SelectedSheetIds) != true)
        {
            CancelCut();
            _tools.Validation.DismissReview(restoreFocus: false);
            _tools.PasteSpecial.Close();
        }
        _tabSelection = latest;
        if (changingSheet)
            ActivateWorksheet(latest.ActiveSheetId, _searchTabNavigation);
        else
        {
            _tools.RefreshSheets(_workbook.Sheets, _selectedSheet);
            UpdateSelection();
        }
    }

    private void SelectWorksheetTabs(Guid active, ImmutableArray<Guid> selected, bool fromSearch = false)
    {
        if (Session is not { } session || !TryCommitPendingInput()) return;
        _searchTabNavigation = fromSearch;
        try
        {
            session.SelectWorksheetTabs(active, selected, ScopedWorkbookWindowId);
            if (!fromSearch) FocusCurrentSheet();
        }
        catch (ArgumentException error) { Report?.Invoke(error.Message); }
        finally { _searchTabNavigation = false; }
    }

    private const ModifierKeys GroupModifiers = ModifierKeys.Control | ModifierKeys.Shift;

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        _sheetTabPress = !e.Handled && (e.KeyboardModifiers & GroupModifiers) != 0 && SheetTabFromSource(e.OriginalSource) is { } tab
            ? new(tab.Id, e.KeyboardModifiers) : null;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (_sheetTabPress is not { } press) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(_sheetTabPress, press)) _sheetTabPress = null;
        });
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && e.Key == Key.F9 && e.KeyboardModifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            var command = e.KeyboardModifiers == ModifierKeys.Shift ? _tools.Calculation.RecalculateSheet : _tools.Calculation.RecalculateWorkbook;
            if (command.CanExecute(null))
            {
                command.Execute(null);
                e.Handled = true;
                return;
            }
        }
        if (HandleNavigationShortcut(e) || HandlePaneShortcut(e)) return;
        if (e.Handled || e.Key is not (Key.Space or Key.Enter) || (e.KeyboardModifiers & GroupModifiers) == 0 ||
            SheetTabFromSource(e.OriginalSource) is not { } tab) return;
        _sheetTabPress = null;
        SelectSheetTab(tab.Id, e.KeyboardModifiers);
        e.Handled = true;
    }

    private SheetTab? SheetTabFromSource(object? source)
    {
        for (var visual = source as Visual; visual is not null && !ReferenceEquals(visual, this);
            visual = VisualTreeHelper.GetParent(visual) as Visual)
            if (visual is WorkButton { DataContext: SheetTab tab }) return tab;
        return null;
    }

    private sealed record SheetTabPress(Guid SheetId, ModifierKeys Modifiers);

    private void ClickSheetTab(Guid target)
    {
        var modifiers = _sheetTabPress is { } press && press.SheetId == target ? press.Modifiers : ModifierKeys.None;
        _sheetTabPress = null;
        SelectSheetTab(target, modifiers);
    }

    private void SelectSheetTab(Guid target, ModifierKeys modifiers)
    {
        if (_workbook is not { } workbook || _tabSelection is not { } view) return;
        var visible = workbook.Sheets.Where(sheet => sheet.IsVisible).Select(sheet => sheet.Id).ToImmutableArray();
        int clicked = visible.IndexOf(target);
        if (clicked < 0) return;
        bool control = (modifiers & ModifierKeys.Control) != 0;
        var selected = view.SelectedSheetIds;
        if ((modifiers & ModifierKeys.Shift) != 0)
        {
            int start = visible.IndexOf(_groupAnchor);
            if (start < 0) start = visible.IndexOf(view.ActiveSheetId);
            if (start < 0) return;
            var interval = visible.Skip(Math.Min(start, clicked)).Take(Math.Abs(start - clicked) + 1);
            var membership = (control ? selected.Concat(interval) : interval).ToHashSet();
            SelectWorksheetTabs(membership.Contains(view.ActiveSheetId) ? view.ActiveSheetId : visible[start], [.. visible.Where(membership.Contains)]);
            return;
        }
        if (control)
        {
            if (selected.Contains(target) && selected.Length == 1) return;
            var updated = selected.Contains(target) ? selected.Remove(target) : selected.Add(target);
            Guid active = updated.Contains(view.ActiveSheetId) ? view.ActiveSheetId :
                visible.Skip(clicked).FirstOrDefault(updated.Contains, updated[0]);
            if (_groupAnchor == Guid.Empty || !updated.Contains(_groupAnchor)) _groupAnchor = active;
            SelectWorksheetTabs(active, updated);
            return;
        }
        _groupAnchor = target;
        SelectWorksheetTabs(target, selected.Contains(target) && selected.Length < visible.Length ? selected : [target]);
    }

    private void GroupAllWorksheets()
    {
        if (_workbook is not { } workbook || ActiveTab is not { } sheet) return;
        _groupAnchor = sheet.Id;
        SelectWorksheetTabs(sheet.Id, [.. workbook.Sheets.Where(item => item.IsVisible).Select(item => item.Id)]);
    }

    private void UngroupWorksheets()
    {
        if (ActiveTab is not { } sheet) return;
        _groupAnchor = sheet.Id;
        SelectWorksheetTabs(sheet.Id, [sheet.Id]);
    }

    private bool RequireSingleWorksheet()
    {
        if (!HasSheetGroup) return true;
        const string message = "请先取消工作表编组，再执行此操作。";
        Report?.Invoke(message);
        SetStatus(message);
        return false;
    }

    private new bool Execute(DocumentEdit edit, string? undoGroup = null)
        => RequireSingleWorksheet() && base.Execute(edit, undoGroup);

    private ImmutableArray<Worksheet> GroupSheets(WorkbookDocument workbook) =>
        WorksheetTabs.SelectedGrids(workbook, _tabSelection?.SelectedSheetIds ?? [_selectedSheet]);

    private void ApplyGroupCells(long estimate, Func<WorkbookDocument, Worksheet, SetCells> makeEdit, Action? afterCommit = null)
    {
        if (!CanEdit || Session?.Snapshot is not { Document: WorkbookDocument book } snapshot) return;
        ApplyGroupPlan(snapshot, targets =>
        {
            ExcelSdk.CheckGroupCellBudget(estimate, targets.Length);
            return new SetWorkbookCells([.. targets.Select(sheet => makeEdit(book, sheet))]);
        }, afterCommit);
    }

    private void ApplyGroupEdits(Func<Worksheet, IEnumerable<DocumentEdit>> makeEdits)
    {
        if (!CanEdit || Session?.Snapshot is not { Document: WorkbookDocument } snapshot) return;
        ApplyGroupPlan(snapshot, targets => new EditBatch([.. targets.SelectMany(makeEdits)]));
    }

    private void ApplyGroupPlan(DocumentSnapshot snapshot, Func<ImmutableArray<Worksheet>, DocumentEdit> prepare, Action? afterCommit = null)
    {
        try
        {
            var targets = GroupSheets(WorksheetManagement.Workbook(snapshot.Document));
            SubmitValidatedInput(prepare(targets), afterCommit, snapshot, groupEdit: true);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Report?.Invoke(error.Message);
            SetStatus(error.Message);
        }
    }

    private void ApplyAcrossWorksheets(WorksheetCellPasteMode mode)
    {
        if (!CanEdit || !HasGridGroup || _grid is not { } grid || ActiveSheet is not { } sheet || !TryCommitPendingInput() ||
            Session?.Snapshot is not { Document: WorkbookDocument } source || !RequireSingleArea()) return;
        var range = grid.Selection;
        ApplyGroupPlan(source, targets => ExcelSdk.PlanFillAcross(source, targets, sheet.Id, range, mode),
            () => SetStatus($"已将 {range} 填充到其余组内工作表"));
    }

    private void ApplyGroupInput(ImmutableDictionary<CellAddress, WorksheetCellInput> values, Action? afterCommit = null)
    {
        if (Session?.Snapshot is not { Document: WorkbookDocument book } snapshot) return;
        ApplyGroupPlan(snapshot, targets => ExcelSdk.PlanGroupInput(book, targets, values, CultureInfo.CurrentCulture, _calculation), afterCommit);
    }

    private sealed partial class SheetTools
    {
        private int _acrossModeIndex;

        public WorksCommand GroupAllCommand { get; }
        public WorksCommand UngroupCommand { get; }
        public WorksCommand FillAcrossCommand { get; }
        public int GroupCount => _owner._tabSelection?.SelectedSheetIds.Length ?? 0;
        public string GroupStatus => $"编组 · {GroupCount} 张";
        public Visibility GroupVisibility => UiState.Visible(_owner.HasSheetGroup);
        public Visibility GroupAllVisibility => UiState.Visible(Sheets.Count > 1 && GroupCount < Sheets.Count);
        public Visibility FillAcrossVisibility => UiState.Visible(_owner.HasGridGroup && _owner.CanEdit && _owner.ActiveSheet is not null);
        public int AcrossModeIndex
        {
            get => _acrossModeIndex;
            set { if (value is >= 0 and <= 3) Set(ref _acrossModeIndex, value); }
        }

        private void RefreshGroup()
        {
            Notify(nameof(GroupCount));
            Notify(nameof(GroupStatus));
            Notify(nameof(GroupVisibility));
            Notify(nameof(GroupAllVisibility));
            Notify(nameof(FillAcrossVisibility));
        }
    }
}
