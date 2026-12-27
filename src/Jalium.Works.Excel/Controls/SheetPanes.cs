using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

[TemplatePart(Name = "PART_PaneLayout", Type = typeof(Grid))]
[TemplatePart(Name = "PART_UpperLeft", Type = typeof(WorksheetViewport))]
[TemplatePart(Name = "PART_UpperRight", Type = typeof(WorksheetViewport))]
[TemplatePart(Name = "PART_LowerLeft", Type = typeof(WorksheetViewport))]
[TemplatePart(Name = "PART_LowerRight", Type = typeof(WorksheetViewport))]
[TemplatePart(Name = "PART_ColumnDivider", Type = typeof(Thumb))]
[TemplatePart(Name = "PART_RowDivider", Type = typeof(Thumb))]
public partial class ExcelEditor
{
    private const double TwipsPerDip = 15;
    private static readonly string[] PaneParts = ["PART_UpperLeft", "PART_UpperRight", "PART_LowerLeft", "PART_LowerRight"];
    private static readonly string[] PaneNames = ["左上窗格", "右上窗格", "左下窗格", "右下窗格"];
    private readonly List<Pane> _panes = [];
    private Grid? _paneLayout;
    private Thumb? _columnDivider, _rowDivider;
    private double _columnPosition, _rowPosition;
    private WorksheetSplitView? _boundSplit;
    private bool _updatingPanes;
    private DividerDrag? _dividerDrag;

    private void BindPaneParts()
    {
        _paneLayout = GetTemplateChild("PART_PaneLayout") as Grid;
        if (_paneLayout is not null) _paneLayout.SizeChanged += PaneLayoutResized;
        _columnDivider = GetTemplateChild("PART_ColumnDivider") as Thumb;
        _rowDivider = GetTemplateChild("PART_RowDivider") as Thumb;
        WireDivider(_columnDivider);
        WireDivider(_rowDivider);

        for (int index = 0; index < PaneParts.Length; index++)
        {
            if (GetTemplateChild(PaneParts[index]) is not WorksheetViewport viewport) continue;
            viewport.ApplyTemplate();
            if (viewport.Grid is { } grid)
                AddPane(new((WorksheetPane)index, grid, viewport.Objects, viewport.Notes, viewport));
        }
        if (_panes.Count == 0 && GetTemplateChild("PART_SheetGrid") is CellGrid legacy)
            AddPane(new(WorksheetPane.TopLeft, legacy, GetTemplateChild("PART_ChartOverlay") as Canvas,
                GetTemplateChild("PART_NoteMarkers") as WorksheetNoteMarkers, null));
    }

    private void AddPane(Pane pane)
    {
        _panes.Add(pane);
        var grid = pane.Grid;
        grid.EditHost = this;
        grid.FormulaPresenter = (formula, address) => PresentFormula(formula, address);
        grid.DrawingPicker = point => HitWorksheetDrawing(grid, point);
        grid.ViewportChanged += PaneViewportChanged;
        grid.PreviewMouseLeftButtonDown += PanePointerDown;
        grid.PreviewMouseMove += _tools.PageBreaks.PointerMove;
        grid.PreviewMouseLeftButtonUp += _tools.PageBreaks.PointerUp;
        grid.LostMouseCapture += _tools.PageBreaks.CaptureLost;
        grid.PreviewKeyDown += _tools.PageBreaks.PreviewKey;
        grid.PreviewGotKeyboardFocus += PaneReceivingFocus;
        grid.Selected += SelectionChanged;
        grid.SelectionRejected += ReportSelectionError;
        grid.CellEdited += InputCell;
        grid.CopyRequested += Copy;
        grid.CutRequested += Cut;
        grid.PasteRequested += Paste;
        grid.RangeDragCompleted += GridRangeDragged;
        grid.DimensionChanged += ChangeWorksheetDimension;
        grid.PreviewKeyDown += ClipboardShortcut;
        grid.PreviewKeyDown += QuickFillShortcut;
        grid.DragOver += PictureDragOver;
        grid.Drop += PictureDrop;
        grid.ClearRequested += Clear;
        grid.FilterRequested += OpenGridFilter;
        if (pane.Notes is not null) pane.Notes.Grid = grid;
        if (_grid is null && pane.Kind == WorksheetPane.TopLeft) _grid = grid;
    }

    private void UnbindPaneParts()
    {
        if (_paneLayout is not null) _paneLayout.SizeChanged -= PaneLayoutResized;
        UnwireDivider(_columnDivider);
        UnwireDivider(_rowDivider);
        _dividerDrag = null;
        _paneLayout = null;
        _columnDivider = _rowDivider = null;
        _tools.PageBreaks.Close();
        foreach (var pane in _panes)
        {
            var grid = pane.Grid;
            grid.CancelEditor();
            grid.EditHost = null;
            grid.FormulaPresenter = null;
            grid.DrawingPicker = null;
            grid.ViewportChanged -= PaneViewportChanged;
            grid.PreviewMouseLeftButtonDown -= PanePointerDown;
            grid.PreviewMouseMove -= _tools.PageBreaks.PointerMove;
            grid.PreviewMouseLeftButtonUp -= _tools.PageBreaks.PointerUp;
            grid.LostMouseCapture -= _tools.PageBreaks.CaptureLost;
            grid.PreviewKeyDown -= _tools.PageBreaks.PreviewKey;
            grid.PreviewGotKeyboardFocus -= PaneReceivingFocus;
            grid.Selected -= SelectionChanged;
            grid.SelectionRejected -= ReportSelectionError;
            grid.CellEdited -= InputCell;
            grid.CopyRequested -= Copy;
            grid.CutRequested -= Cut;
            grid.PasteRequested -= Paste;
            grid.RangeDragCompleted -= GridRangeDragged;
            grid.DimensionChanged -= ChangeWorksheetDimension;
            grid.PreviewKeyDown -= ClipboardShortcut;
            grid.PreviewKeyDown -= QuickFillShortcut;
            grid.DragOver -= PictureDragOver;
            grid.Drop -= PictureDrop;
            grid.ClearRequested -= Clear;
            grid.FilterRequested -= OpenGridFilter;
            if (pane.Notes is not null) pane.Notes.Grid = null;
            ClearPaneObjects(pane);
        }
        _panes.Clear();
        _boundSplit = null;
        _grid = null;
    }

    private bool HasSplitTemplate => _paneLayout is { ColumnDefinitions.Count: 3, RowDefinitions.Count: 3 } &&
        _panes.Count == PaneParts.Length;

    private void BindWorksheetPanes(Worksheet? sheet, bool reset)
    {
        var previous = _grid?.Capture();
        _tools.Filters.Project(sheet);
        var state = sheet is not null ? WorksheetView(sheet) : WorksheetWindowState.Default;
        bool secondary = ScopedWorkbookWindowId is not null;
        var layout = HasSplitTemplate ? secondary ? state.SplitView : sheet?.SplitView : null;
        var priorSplit = _boundSplit;
        bool restore = reset || (secondary
            ? priorSplit?.ColumnSplitTwips != layout?.ColumnSplitTwips || priorSplit?.RowSplitTwips != layout?.RowSplitTwips
            : !ReferenceEquals(priorSplit, layout));
        _boundSplit = layout;
        var view = layout is not null && restore ? state.SplitView : layout;
        if (restore)
        {
            var active = view?.ActivePane ?? WorksheetPane.TopLeft;
            _grid = _panes.FirstOrDefault(pane => pane.Kind == active)?.Grid;
        }

        _updatingPanes = true;
        try
        {
            UpdatePaneLayout();
            foreach (var pane in _panes)
            {
                bool open = view?.Panes.Contains(pane.Kind) ?? pane.Kind == WorksheetPane.TopLeft;
                pane.Visible = open;
                if (pane.Viewport is not null) pane.Viewport.Visibility = UiState.Visible(open);
                var grid = pane.Grid;
                if (!open)
                {
                    if (grid.Sheet is not null) grid.SetSheet(null, null, true);
                    ClearPaneObjects(pane);
                    continue;
                }
                bool right = WorksheetSplitView.UsesRightColumns(pane.Kind), bottom = WorksheetSplitView.UsesLowerRows(pane.Kind);
                grid.SetPaneHeadings(!right, !bottom);
                grid.ShowVerticalScrollBar = view is not { ColumnSplitTwips: > 0 } || right;
                grid.ShowHorizontalScrollBar = view is not { RowSplitTwips: > 0 } || bottom;
                grid.Zoom = Zoom;
                grid.ShowFormulas = ShowFormulas;
                grid.ReferenceStyle = ReferenceStyle;
                grid.SetSheet(_tools.Filters.ProjectedSheet ?? sheet, _calculation, !CanEdit, frozenPane: state.FrozenPane,
                    viewRows: _tools.Filters.ProjectedRows);
                if (restore)
                {
                    if (view is not null) grid.Restore(PaneSelection(view, pane.Kind));
                    else if (reset)
                    {
                        if (_views.TryGetValue(_selectedSheet, out var local)) grid.Restore(local);
                        else if (state.Viewport is { } saved) grid.Restore(RestoreSelection(saved.Origin, saved.ActiveCell, saved.SelectedAreas));
                        else grid.Restore(default);
                    }
                    else if (priorSplit is not null && previous is { } prior) grid.Restore(prior);
                }
                pane.Origin = grid.ViewportOrigin;
            }
        }
        finally { _updatingPanes = false; }
        RefreshPaneFocus();
        RefreshChartOverlay();
    }

    private static SheetViewState PaneSelection(WorksheetSplitView view, WorksheetPane pane)
    {
        var origin = view.Origin(pane);
        if (view.Selections.FirstOrDefault(selection => selection.Pane == pane) is not { } selection)
            return new(origin, origin, origin.Row, origin.Column);
        return RestoreSelection(origin, selection.ActiveCell, selection.Areas);
    }

    private static SheetViewState RestoreSelection(CellAddress origin, CellAddress anchor, ImmutableArray<CellRange> areas)
    {
        if (areas.IsEmpty) return new(anchor, anchor, origin.Row, origin.Column);
        int active = 0;
        while (!areas[active].Contains(anchor)) active++;
        var range = areas[active];
        var edge = anchor == range.End ? range.Start : range.End;
        return new(anchor, edge, origin.Row, origin.Column, AdditionalAreas: areas.RemoveAt(active), ExplicitArea: range);
    }

    private void PaneViewportChanged(object? sender, EventArgs e)
    {
        if (_updatingPanes || sender is not CellGrid grid ||
            _panes.FirstOrDefault(pane => pane.Grid == grid && pane.Visible) is not { } source) return;
        var origin = source.Grid.ViewportOrigin;
        if (source.Origin == origin)
        {
            RefreshPaneObjects(source);
            _tools.PageBreaks.Draw(source);
            return;
        }

        var (rows, columns) = grid.ViewportDeltaFrom(source.Origin);
        source.Origin = origin;
        if (_boundSplit is not null)
        {
            _updatingPanes = true;
            try
            {
                foreach (var pane in _panes)
                {
                    if (!pane.Visible || pane == source) continue;
                    bool row = WorksheetSplitView.UsesLowerRows(pane.Kind) == WorksheetSplitView.UsesLowerRows(source.Kind);
                    bool column = WorksheetSplitView.UsesRightColumns(pane.Kind) == WorksheetSplitView.UsesRightColumns(source.Kind);
                    pane.Grid.SetViewportOrigin(new(row ? origin.Row : pane.Origin.Row, column ? origin.Column : pane.Origin.Column));
                    pane.Origin = pane.Grid.ViewportOrigin;
                }
            }
            finally { _updatingPanes = false; }
        }
        RecordWorkbookViewport();
        RefreshChartOverlay();
        _tools.PageBreaks.DrawAll();
        if (!_scrollingWorkbookWindow && (rows != 0 || columns != 0))
            WorkbookViewportScrolled?.Invoke(this, new(rows, columns));
    }

    private WorksheetSplitView? CaptureSplitViewport()
    {
        if (_boundSplit is not { } split) return null;
        var upper = _panes.First(pane => pane.Kind == WorksheetPane.TopLeft).Grid.ViewportOrigin;
        var lower = _panes.Last(pane => pane.Visible).Grid.ViewportOrigin;
        var selected = _panes.FirstOrDefault(pane => pane.Grid == _grid)?.Kind ?? WorksheetPane.TopLeft;
        return split with
        {
            UpperLeft = upper, LowerRight = lower, ActivePane = selected,
            Selections = [.. _panes.Where(pane => pane.Visible)
                .Select(pane => new WorksheetPaneSelection(pane.Kind, pane.Grid.Anchor, pane.Grid.SelectionSet.Areas))]
        };
    }

    private void PanePointerDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not CellGrid grid) return;
        if (!ActivatePane(grid) || _tools.PageBreaks.PointerDown(grid, e) ||
            e.ClickCount == 2 && e.KeyboardModifiers == ModifierKeys.None && grid.CellAtPointer(e) is { } address &&
            _tools.Pivots.ToggleGridBranch(grid, address))
            e.Handled = true;
    }

    private void PaneReceivingFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is CellGrid grid && !ActivatePane(grid)) e.Handled = true;
    }

    private bool ActivatePane(CellGrid grid)
    {
        if (_updatingPanes || _grid == grid || !_panes.Any(pane => pane.Visible && pane.Grid == grid)) return true;
        if (!TryCommitPendingInput()) return false;
        _grid = grid;
        RefreshPaneFocus();
        UpdateSelection();
        RecordWorkbookViewport();
        return true;
    }

    private void RefreshPaneFocus()
    {
        foreach (var pane in _panes)
        {
            if (pane.Viewport is not null) pane.Viewport.IsCurrentPane = _boundSplit is not null && pane.Grid == _grid;
            Jalium.UI.Automation.AutomationProperties.SetName(pane.Grid, _boundSplit is null ? "工作表网格" : PaneNames[(int)pane.Kind]);
        }
    }

    private bool HandlePaneShortcut(KeyEventArgs e)
    {
        if (e.Handled || _boundSplit is null || e.Key != Key.F6 ||
            (e.KeyboardModifiers & ~ModifierKeys.Shift) != ModifierKeys.None) return false;
        var open = _panes.Where(pane => pane.Visible).ToArray();
        int current = Array.FindIndex(open, pane => pane.Grid == _grid);
        int direction = e.KeyboardModifiers == ModifierKeys.Shift ? -1 : 1;
        var next = open[(current + direction + open.Length) % open.Length].Grid;
        if (ActivatePane(next)) next.Focus();
        e.Handled = true;
        return true;
    }

    private void SplitAtSelection(string axis)
    {
        if (!CanEdit || !HasSplitTemplate || ActiveSheet is not { } sheet || _grid is not { } grid || !TryCommitPendingInput()) return;
        var current = CaptureSplitViewport();
        if (axis == "Clear")
        {
            if (current is not null && ApplyWindowSplit(sheet.Id, null)) FocusCurrentSheet();
            return;
        }
        if (axis is not ("Rows" or "Columns" or "Both")) return;
        bool rows = axis is "Rows" or "Both", columns = axis is "Columns" or "Both";
        var anchor = grid.Anchor;
        var origin = grid.ViewportOrigin;
        var viewport = grid.ContentViewport;
        if (viewport.IsEmpty || viewport.Width < 1 || viewport.Height < 1) return;
        var cell = grid.BoundsFor(anchor);
        double x = columns ? ClampDivider(SplitPosition(cell.X, viewport.Left, viewport.Right), _paneLayout!.ActualWidth, true) : 0;
        double y = rows ? ClampDivider(SplitPosition(cell.Y, viewport.Top, viewport.Bottom), _paneLayout!.ActualHeight, false) : 0;
        var start = grid.ViewportCellAt(new(columns ? x + .5 : viewport.Left + .5, rows ? y + .5 : viewport.Top + .5));
        var secondary = new CellAddress(rows ? start.Row : origin.Row, columns ? start.Column : origin.Column);
        var active = rows && columns ? WorksheetPane.BottomRight : rows ? WorksheetPane.BottomLeft : WorksheetPane.TopRight;
        var split = new WorksheetSplitView(x * TwipsPerDip, y * TwipsPerDip)
        {
            UpperLeft = origin, LowerRight = secondary, ActivePane = active,
            Selections = [new(active, anchor, grid.SelectionSet.Areas)]
        };
        if (ApplyWindowSplit(sheet.Id, split)) FocusCurrentSheet();

        static double SplitPosition(double start, double first, double last) =>
            double.IsFinite(start) && start > first + 1 && start < last - 1 ? start : (first + last) * .5;
    }

    private void PaneLayoutResized(object sender, SizeChangedEventArgs e) => UpdatePaneLayout();

    private void UpdatePaneLayout()
    {
        double x = _boundSplit?.ColumnSplitTwips ?? 0, y = _boundSplit?.RowSplitTwips ?? 0;
        if (_dividerDrag is { } drag)
        {
            if (drag.IsColumn) x = drag.Position * TwipsPerDip;
            else y = drag.Position * TwipsPerDip;
        }
        _tools.SetPaneLayout(x > 0, y > 0);
        if (_paneLayout is not { ColumnDefinitions.Count: 3, RowDefinitions.Count: 3 } layout) return;
        _columnPosition = x == 0 ? 0 : ClampDivider(x / TwipsPerDip, layout.ActualWidth, true);
        _rowPosition = y == 0 ? 0 : ClampDivider(y / TwipsPerDip, layout.ActualHeight, false);
        layout.ColumnDefinitions[0].Width = x > 0 ? new(_columnPosition) : new(1, GridUnitType.Star);
        layout.ColumnDefinitions[2].Width = x > 0 ? new(1, GridUnitType.Star) : new(0);
        layout.RowDefinitions[0].Height = y > 0 ? new(_rowPosition) : new(1, GridUnitType.Star);
        layout.RowDefinitions[2].Height = y > 0 ? new(1, GridUnitType.Star) : new(0);
    }

    private static double ClampDivider(double position, double size, bool column)
    {
        double minimum = column ? 87 : 46;
        if (size <= 0) return Math.Clamp(position, 1, minimum * 2);
        minimum = Math.Min(minimum, size * .35);
        return Math.Clamp(position, minimum, Math.Max(minimum, size - minimum - 10));
    }

    private void WireDivider(Thumb? divider)
    {
        if (divider is null) return;
        divider.DragStarted += BeginDividerDrag;
        divider.DragDelta += MoveDivider;
        divider.DragCompleted += CompleteDividerDrag;
        divider.PreviewMouseLeftButtonDown += DividerPointerDown;
        divider.PreviewKeyDown += DividerKeyDown;
    }

    private void UnwireDivider(Thumb? divider)
    {
        if (divider is null) return;
        divider.DragStarted -= BeginDividerDrag;
        divider.DragDelta -= MoveDivider;
        divider.DragCompleted -= CompleteDividerDrag;
        divider.PreviewMouseLeftButtonDown -= DividerPointerDown;
        divider.PreviewKeyDown -= DividerKeyDown;
    }

    private void BeginDividerDrag(object sender, DragStartedEventArgs e)
    {
        if (!CanEdit || _boundSplit is not { } split || ActiveSheet is not { } sheet || !TryCommitPendingInput()) return;
        bool column = ReferenceEquals(sender, _columnDivider);
        _dividerDrag = new(sheet.Id, split, column, column ? _columnPosition : _rowPosition);
    }

    private void MoveDivider(object sender, DragDeltaEventArgs e)
    {
        if (_dividerDrag is not { } drag || _paneLayout is not { } layout) return;
        double change = drag.IsColumn ? e.HorizontalChange : e.VerticalChange;
        drag.Position = ClampDivider(drag.Position + change, drag.IsColumn ? layout.ActualWidth : layout.ActualHeight, drag.IsColumn);
        UpdatePaneLayout();
    }

    private void CompleteDividerDrag(object sender, DragCompletedEventArgs e)
    {
        if (_dividerDrag is not { } drag) return;
        _dividerDrag = null;
        UpdatePaneLayout();
        if (!e.Canceled && drag.Original != drag.Position && ReferenceEquals(_boundSplit, drag.Layout) &&
            ActiveSheet?.Id == drag.SheetId && CaptureSplitViewport() is { } view)
        {
            double twips = Math.Round(drag.Position * TwipsPerDip, 2);
            var updated = drag.IsColumn ? view with { ColumnSplitTwips = twips } : view with { RowSplitTwips = twips };
            ApplyWindowSplit(drag.SheetId, updated);
        }
        FocusCurrentSheet();
    }

    private void DividerPointerDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || !CanEdit || ActiveSheet is not { } sheet || !TryCommitPendingInput() ||
            CaptureSplitViewport() is not { } view) return;
        bool column = ReferenceEquals(sender, _columnDivider);
        var split = column
            ? view with { ColumnSplitTwips = 0, LowerRight = new(view.LowerRight.Row, view.UpperLeft.Column) }
            : view with { RowSplitTwips = 0, LowerRight = new(view.UpperLeft.Row, view.LowerRight.Column) };
        if (!split.Panes.IsEmpty)
        {
            var active = split.ActivePane;
            if (!split.Panes.Contains(active)) active = column && WorksheetSplitView.UsesLowerRows(active) ? WorksheetPane.BottomLeft :
                !column && WorksheetSplitView.UsesRightColumns(active) ? WorksheetPane.TopRight : WorksheetPane.TopLeft;
            var selection = view.Selections.FirstOrDefault(item => item.Pane == view.ActivePane);
            var remaining = split.Selections.Where(item => split.Panes.Contains(item.Pane) && (item.Pane != active || selection is null));
            split = split with { ActivePane = active, Selections = selection is null ? [.. remaining] : [.. remaining, selection with { Pane = active }] };
        }
        if (ApplyWindowSplit(sheet.Id, split.Panes.IsEmpty ? null : split)) FocusCurrentSheet();
        e.Handled = true;
    }

    private void DividerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || sender is not Thumb { IsDragging: true } divider) return;
        divider.CancelDrag();
        e.Handled = true;
    }

    private void ZoomWorksheetPanes()
    {
        _updatingPanes = true;
        try
        {
            foreach (var pane in _panes)
            {
                if (!pane.Visible) continue;
                var prior = pane.Grid.ViewportOrigin;
                pane.Grid.Zoom = Zoom;
                if (pane.Grid != _grid) pane.Grid.SetViewportOrigin(prior);
            }
        }
        finally { _updatingPanes = false; }
        if (_grid is not null) PaneViewportChanged(_grid, EventArgs.Empty);
        RefreshChartOverlay();
    }

    private void MarkInvalidCells(IEnumerable<CellAddress> cells)
    {
        var addresses = cells.ToImmutableHashSet();
        foreach (var pane in _panes)
            if (pane.Visible) pane.Grid.SetValidationMarks(addresses);
    }

    private sealed partial class SheetTools
    {
        private bool _splitOptionsOpen, _splitRows, _splitColumns;
        public bool ViewCurrent => _toolbar == "View";
        public Visibility ViewTools => UiState.Visible(ViewCurrent);
        public string SplitStatus => (_splitRows, _splitColumns) switch
        {
            (true, true) => "四窗格",
            (true, false) => "上下窗格",
            (false, true) => "左右窗格",
            _ => ""
        };
        public bool SplitOptionsOpen
        {
            get => _splitOptionsOpen;
            set { if (Set(ref _splitOptionsOpen, value)) Notify(nameof(SplitOptionsVisibility)); }
        }
        public Visibility SplitOptionsVisibility => UiState.Visible(ViewCurrent && SplitOptionsOpen);
        public Visibility ColumnDividerVisibility => UiState.Visible(_splitColumns);
        public Visibility RowDividerVisibility => UiState.Visible(_splitRows);
        public bool HasSplit => _splitRows || _splitColumns;
        public bool CanChangeSplit => _owner.CanEdit && _owner.HasSplitTemplate && _owner.ActiveSheet is not null;
        public WorksCommand ToggleSplitOptions { get; private set; } = null!;
        public WorksCommand SetSplitCommand { get; private set; } = null!;
        public WorksCommand ClearSplitCommand { get; private set; } = null!;

        private void InitializeSplitCommands()
        {
            ToggleSplitOptions = new(() => SplitOptionsOpen = !SplitOptionsOpen, () => CanChangeSplit);
            SetSplitCommand = new(value => { if (value is string axis) _owner.SplitAtSelection(axis); }, _ => CanChangeSplit);
            ClearSplitCommand = new(() => _owner.SplitAtSelection("Clear"), () => CanChangeSplit && HasSplit);
        }

        internal void SetPaneLayout(bool columns, bool rows)
        {
            bool columnsChanged = _splitColumns != columns, rowsChanged = _splitRows != rows;
            _splitColumns = columns;
            _splitRows = rows;
            if (columnsChanged) Notify(nameof(ColumnDividerVisibility));
            if (rowsChanged) Notify(nameof(RowDividerVisibility));
            if (rowsChanged || columnsChanged)
            {
                Notify(nameof(SplitStatus));
                Notify(nameof(HasSplit));
                ClearSplitCommand.Requery();
            }
        }

        internal void RefreshSplitCommands()
        {
            Notify(nameof(CanChangeSplit));
            ToggleSplitOptions.Requery();
            SetSplitCommand.Requery();
            ClearSplitCommand.Requery();
        }
    }

    private sealed class DividerDrag(Guid sheetId, WorksheetSplitView layout, bool column, double position)
    {
        internal Guid SheetId { get; } = sheetId;
        internal WorksheetSplitView Layout { get; } = layout;
        internal bool IsColumn { get; } = column;
        internal double Original { get; } = position;
        internal double Position { get; set; } = position;
    }

    private sealed class Pane(WorksheetPane kind, CellGrid grid, Canvas? overlay, WorksheetNoteMarkers? notes, WorksheetViewport? viewport)
    {
        internal List<PrintGuide> PrintGuides { get; } = [];
        internal WorksheetPane Kind { get; } = kind;
        internal CellGrid Grid { get; } = grid;
        internal Canvas? Overlay { get; } = overlay;
        internal WorksheetNoteMarkers? Notes { get; } = notes;
        internal WorksheetViewport? Viewport { get; } = viewport;
        internal bool Visible { get; set; }
        internal CellAddress Origin { get; set; }
        internal Dictionary<Guid, ChartPaneVisual> Charts { get; } = [];
        internal Dictionary<Guid, WorksheetDrawingView> Drawings { get; } = [];
        internal Dictionary<Guid, WorksheetEmbeddedObjectView> Embedded { get; } = [];
        internal Dictionary<Guid, WorksheetSlicerCard> SlicerCards { get; } = [];
    }
}
