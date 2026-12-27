using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Controls;
using Jalium.UI.Controls.Primitives;
using Jalium.UI.Input;
using Jalium.UI.Interop;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk.UI;

internal readonly record struct SheetViewState(CellAddress Anchor, CellAddress Edge, int Row, int Column,
    GridSelectionAxis Axis = GridSelectionAxis.Cells, ImmutableArray<CellRange> AdditionalAreas = default, CellRange? ExplicitArea = null);
internal sealed record GridCellEdit(CellAddress Address, string Text);

public partial class CellGrid : Control
{
    private CellSurface? _surface;
    private ScrollBar? _vertical;
    private ScrollBar? _horizontal;
    private bool _syncing;
    private bool _dragging;
    private double _zoom = 1;
    private int _firstRow, _firstColumn;
    private CellAddress _anchor, _edge;
    private CellRange _selection;
    private bool _readOnly;
    private bool _showFormulas;
    private Worksheet? _sheet;
    private FrozenWorksheetPane _frozenPane;
    private WorkbookCalculation? _calculation;
    private WorksheetRowVisibility _rows = WorksheetRowVisibility.All;
    private WorksheetColumnVisibility _columns = WorksheetColumnVisibility.All;
    private WorksheetGridLayout? _layout;
    private double[]? _columnStops;
    private int _visibleRowCount = CellAddress.RowCount;
    private int _visibleColumnCount = CellAddress.ColumnCount;
    private CellGridAutomationPeer? _automation;
    private ImmutableHashSet<CellAddress> _validationMarks = [];
    private ILookup<int, WorksheetFilter>? _filterHeaders;

    static CellGrid() => DefaultStyleKeyProperty.OverrideMetadata(typeof(CellGrid), new FrameworkPropertyMetadata(typeof(CellGrid)));

    internal event EventHandler? Selected;
    internal event EventHandler<GridCellEdit>? CellEdited;
    internal event EventHandler? CopyRequested;
    internal event EventHandler? CutRequested;
    internal event EventHandler? PasteRequested;
    internal event EventHandler? ClearRequested;
    internal event EventHandler? ViewportChanged;
    internal event Action<CellAddress>? FilterRequested;
    internal bool CanEditCell(CellAddress address) => !_readOnly && _sheet is { } sheet &&
        WorksheetProtectionPolicy.CanWriteCell(sheet, MergeAnchor(address)) &&
        sheet.PivotAt(address) is null &&
        sheet.ArrayFormulaAt(address) is null &&
        sheet.DataTableAt(address) is null &&
        _calculation?.IsSpillDestination(sheet.Id, address) != true;
    public CellAddress Anchor => _anchor;
    public CellRange Selection => _selection;
    internal Worksheet? Sheet => _sheet;
    internal WorkbookCalculation? Calculation => _calculation;
    internal bool ClipCellText { get; private set; }
    internal Func<string, CellAddress, string>? FormulaPresenter { get; set; }
    private WorkbookReferenceStyle _referenceStyle;
    internal WorkbookReferenceStyle ReferenceStyle
    {
        get => _referenceStyle;
        set
        {
            if (_referenceStyle == value) return;
            _referenceStyle = value;
            RefreshFormulaPresentation();
        }
    }

    internal string ColumnCaption(int column) => WorkbookReferences.FormatColumnLabel(column, _referenceStyle);

    internal string AddressCaption(CellAddress address) => _referenceStyle == WorkbookReferenceStyle.R1C1
        ? WorkbookReferences.AbsoluteR1C1(address) : address.ToString();
    internal Func<Point, bool>? DrawingPicker { get; set; }
    internal bool HasValidationMarks => !_validationMarks.IsEmpty;
    internal bool IsValidationMarked(CellAddress address) => _validationMarks.Contains(address);

    internal bool TryFilterHeader(CellAddress address, out bool active)
    {
        active = false;
        if (_filterHeaders is null) return false;
        foreach (var filter in _filterHeaders[address.Row])
        {
            if (address.Column < filter.Range.Left || address.Column > filter.Range.Right) continue;
            active = filter.Columns.Any(column => column.Column == address.Column - filter.Range.Left);
            return true;
        }
        return false;
    }

    internal static Rect FilterButtonBounds(Rect cell)
    {
        if (cell.Width < 28 || cell.Height < 14) return Rect.Empty;
        double size = Math.Min(17, cell.Height - 2);
        return new Rect(cell.Right - size - 2, cell.Top + (cell.Height - size) / 2, size, size);
    }

    internal void SetValidationMarks(IEnumerable<CellAddress> addresses)
    {
        var marks = addresses.ToImmutableHashSet();
        if (_validationMarks.SetEquals(marks)) return;
        _validationMarks = marks;
        _surface?.InvalidateVisual();
        _automation?.InvalidatePeer();
    }

    internal void RefreshFormulaPresentation()
    {
        _surface?.InvalidateVisual();
        _automation?.InvalidatePeer();
    }

    internal bool ShowFormulas
    {
        get => _showFormulas;
        set
        {
            if (_showFormulas == value) return;
            _showFormulas = value;
            RefreshFormulaPresentation();
        }
    }

    internal int FrozenRows => Math.Min(_rows.CountBefore(Math.Min(_frozenPane.Rows, RowLimit)),
        Math.Max(0, RowsThatFit(0, DataHeight, includePartial: false) - 1));
    internal int FrozenColumns => Math.Min(_columns.CountBefore(Math.Min(_frozenPane.Columns, ColumnLimit)),
        Math.Max(0, (!HasVariableColumns ? UniformVisibleColumns : ColumnsThatFit(0, DataWidth, false)) - 1));
    internal double ColumnWidth => WorksheetGridLayout.ColumnWidth * _zoom;
    internal double HeaderHeight => _showColumnHeadings ? 28 * _zoom : 0;
    internal double RowHeaderWidth => _showRowHeadings ? 53 * _zoom : 0;
    internal int RowLimit { get; private set; } = CellAddress.RowCount;
    internal int ColumnLimit { get; private set; } = CellAddress.ColumnCount;
    internal int RealizedRows => _visibleRowCount == 0 ? 0 : VisibleRows;
    internal int RealizedColumns => VisibleColumns;
    internal int RemainingRows => _visibleRowCount - _firstRow + FrozenRows;
    internal int RemainingColumns => _visibleColumnCount - _firstColumn + FrozenColumns;
    internal WorksheetGridLayout? SheetLayout => _layout;
    internal Rect ContentViewport => _surface is { } surface
        ? new Rect(RowHeaderWidth, HeaderHeight, Math.Max(0, surface.ActualWidth - RowHeaderWidth),
            Math.Max(0, surface.ActualHeight - HeaderHeight)) : Rect.Empty;

    internal Rect ProjectSheetBounds(LogicalBounds bounds)
    {
        double left = bounds.X * _zoom, top = bounds.Y * _zoom;
        if (left >= FrozenColumnsWidth) left -= ColumnPosition(_firstColumn) - FrozenColumnsWidth;
        if (top >= RowPosition(FrozenRows)) top -= RowPosition(_firstRow) - RowPosition(FrozenRows);
        return bounds.Width > 0 && bounds.Height > 0
            ? new Rect(RowHeaderWidth + left, HeaderHeight + top, bounds.Width * _zoom, bounds.Height * _zoom) : Rect.Empty;
    }
    internal double Zoom
    {
        get => _zoom;
        set
        {
            if (_zoom == value) return;
            if (EditHost is null && !IsComposing) CommitEditor();
            _zoom = value;
            EnsureVisible(_editing ? _editAddress : _edge);
            RefreshViewport();
        }
    }

    public override void OnApplyTemplate()
    {
        CancelDimensionResize();
        CancelRangeGesture();
        if (_surface is not null)
        {
            _surface.SizeChanged -= SurfaceSizeChanged;
            _surface.Owner = null;
        }
        if (_vertical is not null) _vertical.ValueChanged -= VerticalChanged;
        if (_horizontal is not null) _horizontal.ValueChanged -= HorizontalChanged;
        UnbindInlineEditor();
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_GridSurface") as CellSurface;
        _vertical = GetTemplateChild("PART_Vertical") as ScrollBar;
        _horizontal = GetTemplateChild("PART_Horizontal") as ScrollBar;
        BindInlineEditor();
        BindDimensionParts();
        BindRangeAdorners();
        if (_surface is not null)
        {
            _surface.SizeChanged += SurfaceSizeChanged;
            _surface.Owner = this;
        }
        if (_vertical is not null) _vertical.ValueChanged += VerticalChanged;
        if (_horizontal is not null) _horizontal.ValueChanged += HorizontalChanged;
        RefreshViewport();
    }

    private void SurfaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RefreshViewport();
        _automation?.InvalidatePeer();
    }
    private void VerticalChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_syncing) MoveViewport((int)e.NewValue, _firstColumn);
    }
    private void HorizontalChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_syncing) MoveViewport(_firstRow, (int)e.NewValue);
    }

    internal void SetSheet(Worksheet? sheet, WorkbookCalculation? calculation, bool readOnly,
        int rowLimit = CellAddress.RowCount, int columnLimit = CellAddress.ColumnCount,
        IReadOnlyList<double>? columnWidths = null, bool clipCellText = false, FrozenWorksheetPane? frozenPane = null,
        WorksheetRowVisibility? viewRows = null)
    {
        bool changedSheet = _sheet?.Id != sheet?.Id;
        if (_editing && (changedSheet || readOnly)) EndEditor(commit: false);
        if (!ReferenceEquals(_sheet, sheet))
        {
            CancelDimensionResize();
            CancelRangeGesture();
        }
        if (changedSheet) _validationMarks = [];
        if (changedSheet)
        {
            _selectionAxis = GridSelectionAxis.Cells;
            _additionalAreas = [];
            _explicitArea = null;
        }
        bool changedFilters = _sheet?.Tables != sheet?.Tables || _sheet?.AutoFilter != sheet?.AutoFilter;
        if (changedFilters)
        {
            _filterHeaders = sheet is null || FilterRequested is null ? null :
                sheet.Tables.Where(table => table.ShowFilterButtons).Select(table => new WorksheetFilter(table.FilterRange, table.FilterColumns))
                    .Concat(sheet.AutoFilter is { } filter ? [filter] : []).ToLookup(filter => filter.Range.Top);
        }
        var nextFrozenPane = frozenPane ?? sheet?.FrozenPane ?? default;
        bool changedPanes = _frozenPane != nextFrozenPane;
        bool changedMerges = _sheet?.Merges != sheet?.Merges;
        int firstPhysicalRow = RowForRank(_firstRow);
        int firstPhysicalColumn = ColumnForRank(_firstColumn);
        var previousAnchor = _anchor;
        var previousEdge = _edge;
        int previousRowLimit = RowLimit;
        int previousColumnLimit = ColumnLimit;
        var previousVisibility = _rows;
        var previousColumns = _columns;
        _sheet = sheet;
        _frozenPane = nextFrozenPane;
        _calculation = calculation;
        _readOnly = readOnly;
        ClipCellText = clipCellText;
        RowLimit = Math.Clamp(rowLimit, 1, CellAddress.RowCount);
        ColumnLimit = Math.Clamp(columnLimit, 1, CellAddress.ColumnCount);
        _rows = sheet is not null && calculation is not null
            ? viewRows ?? calculation.GetRowVisibility(sheet.Id) : WorksheetRowVisibility.All;
        _columns = sheet is not null && calculation is not null ? calculation.GetColumnVisibility(sheet.Id) : WorksheetColumnVisibility.All;
        if (sheet is null) _layout = null;
        else _layout = DocumentOutput.CreateWorksheetGeometry(sheet, calculation, _rows, _columns);
        _visibleRowCount = _rows.CountBefore(RowLimit);
        _visibleColumnCount = _columns.CountBefore(ColumnLimit);
        UpdateColumnStops(columnWidths);
        _firstRow = _rows.CountBefore(firstPhysicalRow);
        _firstColumn = _columns.CountBefore(firstPhysicalColumn);
        _anchor = MergeAnchor(Clamp(NearestVisibleRow(_anchor.Row), NearestVisibleColumn(_anchor.Column)));
        _edge = Clamp(NearestVisibleRow(_edge.Row), NearestVisibleColumn(_edge.Column));
        // A filter may hide the last selected row. Do not expand the selection to the next unrelated record.
        if (!changedSheet && !changedMerges && !changedPanes && RowLimit == previousRowLimit && ColumnLimit == previousColumnLimit &&
            _selectionAxis == GridSelectionAxis.Cells && previousAnchor != previousEdge &&
            (previousAnchor != _anchor || previousEdge != _edge))
        {
            var area = _selection;
            int first = _rows.CountBefore(area.Top), end = _rows.CountBefore(area.Bottom + 1);
            int left = _columns.CountBefore(area.Left), right = _columns.CountBefore(area.Right + 1);
            if (first < end && left < right)
            {
                _anchor = MergeAnchor(new(RowForRank(Math.Clamp(_rows.CountBefore(previousAnchor.Row), first, end - 1)),
                    ColumnForRank(Math.Clamp(_columns.CountBefore(previousAnchor.Column), left, right - 1))));
                _edge = previousEdge;
                if (_anchor != previousAnchor) _explicitArea = area;
            }
            else
            {
                _edge = _anchor;
                _explicitArea = null;
            }
        }
        if (_editing && (!CanEditCell(_editAddress) || _anchor != _editAddress)) EndEditor(commit: false);
        if (changedSheet || changedMerges || previousAnchor != _anchor || previousEdge != _edge ||
            RowLimit != previousRowLimit || ColumnLimit != previousColumnLimit)
            UpdateRange();
        if (changedPanes)
        {
            _firstRow = _frozenPane.Rows > 0 ? FrozenRows : _firstRow;
            _firstColumn = _frozenPane.Columns > 0 ? FrozenColumns : _firstColumn;
        }
        RefreshViewport();
        if (changedSheet || changedPanes || changedMerges || changedFilters || !_rows.HiddenRows.SequenceEqual(previousVisibility.HiddenRows) ||
            !_columns.Hidden.SequenceEqual(previousColumns.Hidden))
            _automation?.InvalidatePeer();
    }

    internal void SetColumnWidths(IReadOnlyList<double> widths)
    {
        UpdateColumnStops(widths);
        RefreshViewport();
        _automation?.InvalidatePeer();
    }

    private void UpdateColumnStops(IReadOnlyList<double>? widths)
    {
        _columnStops = null;
        if (widths is null) return;
        var stops = new double[_visibleColumnCount + 1];
        for (int rank = 0; rank < _visibleColumnCount; rank++)
            stops[rank + 1] = stops[rank] + widths[ColumnForRank(rank)] / WorksheetGridLayout.PointsPerPixel;
        _columnStops = stops;
    }

    internal SheetViewState Capture() => new(_anchor, _edge, RowForRank(_firstRow), ColumnForRank(_firstColumn), _selectionAxis, _additionalAreas, _explicitArea);

    internal (int Rows, int Columns) ViewportDeltaFrom(CellAddress origin) =>
        (_firstRow - _rows.CountBefore(origin.Row), _firstColumn - _columns.CountBefore(origin.Column));

    internal void ScrollViewportBy(int rows, int columns) => MoveViewport(_firstRow + rows, _firstColumn + columns);

    internal void Restore(SheetViewState state)
    {
        _firstRow = _rows.CountBefore(state.Row);
        _firstColumn = _columns.CountBefore(state.Column);
        SetSelection(state.Anchor, state.Edge, state.Axis, state.AdditionalAreas, scroll: false, explicitArea: state.ExplicitArea);
        RefreshViewport();
    }

    public void Select(CellAddress anchor, CellAddress edge, bool scroll) =>
        SetSelection(anchor, edge, GridSelectionAxis.Cells, [], scroll);

    internal CellAddress? CellAtDrop(DragEventArgs e) => _surface is { } surface
        ? DataCellAt(WorksClipboardHost.DropPoint(e, surface), surface) : null;

    internal CellAddress? CellAtPointer(MouseEventArgs e) => _surface is { } surface
        ? DataCellAt(e.GetPosition(surface), surface) : null;

    private CellAddress? DataCellAt(Point point, FrameworkElement surface) =>
        _visibleRowCount > 0 && _visibleColumnCount > 0 && point.X >= RowHeaderWidth && point.X < surface.ActualWidth &&
        point.Y >= HeaderHeight && point.Y < surface.ActualHeight ? MergeAnchor(AddressAt(point)) : null;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.Handled || _surface is null || _sheet is null || _visibleRowCount == 0 || _visibleColumnCount == 0 ||
            _input is { IsKeyboardFocusWithin: true } input && ReferenceEquals(e.OriginalSource, input))
            return;
        var point = e.GetPosition(_surface);
        if (point.X < 0 || point.Y < 0 || point.X >= _surface.ActualWidth || point.Y >= _surface.ActualHeight)
            return;
        if (_editing && EditorBounds().Contains(point))
            return;
        if (StartDimensionResize(point, e.ClickCount))
        {
            e.Handled = true;
            return;
        }
        if (DrawingPicker?.Invoke(point) == true)
        {
            CommitEditor();
            e.Handled = true;
            return;
        }
        var address = AddressAt(point);
        if (EditHost is null) CommitEditor();
        else if (MergeAnchor(address) != _anchor && !CommitEditor())
        {
            e.Handled = true;
            return;
        }
        Focus();
        bool shift = (e.KeyboardModifiers & ModifierKeys.Shift) != 0;
        bool control = (e.KeyboardModifiers & ModifierKeys.Control) != 0;
        if (point.X >= RowHeaderWidth && point.Y >= HeaderHeight && e.ClickCount == 1 &&
            StartRangeGesture(point, address, shift))
        {
            e.Handled = true;
            return;
        }
        if (point.X < RowHeaderWidth && point.Y < HeaderHeight)
            Select(default, new CellAddress(RowLimit - 1, ColumnLimit - 1), scroll: false);
        else if (point.Y < HeaderHeight)
            BeginSelectionDrag(new CellAddress(_anchor.Row, address.Column), GridSelectionAxis.Columns, control, shift, capture: true);
        else if (point.X < RowHeaderWidth)
            BeginSelectionDrag(new CellAddress(address.Row, _anchor.Column), GridSelectionAxis.Rows, control, shift, capture: true);
        else
        {
            if (FilterRequested is { } openFilter && TryFilterHeader(address, out _) && FilterButtonBounds(BoundsFor(address)).Contains(point))
            {
                Select(address, address, scroll: false);
                openFilter(address);
                e.Handled = true;
                return;
            }
            BeginSelectionDrag(address, GridSelectionAxis.Cells, control, shift, capture: e.ClickCount != 2);
            if (e.ClickCount == 2 && !control && !shift)
                OpenEditor();
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_surface is null) return;
        var point = e.GetPosition(_surface);
        if (_dimensionDrag is not null)
        {
            if (e.LeftButton == MouseButtonState.Pressed) MoveDimensionResize(point);
            else CancelDimensionResize();
            e.Handled = true;
            return;
        }
        if (MoveRangeGesture(point)) { e.Handled = true; return; }
        if (!_dragging || !IsMouseCaptured || _selectionDrag is null) return;
        ScrollForDrag(SelectionScrollPoint(point, _surface));
        UpdateSelectionDrag(AddressAt(point));
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_surface is { } surface && FinishDimensionResize(e.GetPosition(surface))) { e.Handled = true; return; }
        if (FinishRangeGesture((e.KeyboardModifiers & ModifierKeys.Control) != 0)) { e.Handled = true; return; }
        if (!_dragging)
            return;
        _dragging = false;
        _selectionDrag = null;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture()
    {
        base.OnLostMouseCapture();
        _dragging = false;
        _selectionDrag = null;
        CancelDimensionResize();
        CancelRangeGesture();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (e.Handled)
            return;
        if (_dimensionDrag is not null) { e.Handled = true; return; }
        int jump = -Math.Sign(e.Delta) * Math.Max(1, Math.Abs(e.Delta) / 120) * 3;
        if ((e.KeyboardModifiers & ModifierKeys.Shift) != 0)
            MoveViewport(_firstRow, _firstColumn + jump);
        else
            MoveViewport(_firstRow + jump, _firstColumn);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && CancelDimensionResize()) { e.Handled = true; return; }
        if (!e.Handled && e.Key == Key.Escape && _rangeGesture is not null)
        {
            CancelRangeGesture();
            e.Handled = true;
            return;
        }
        if (e.Handled || _editing || _sheet is null || _visibleRowCount == 0 || _visibleColumnCount == 0)
            return;
        if (e.Key == Key.Escape && EditHost?.Cancel(this) == true)
        {
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Enter or Key.Tab && EditHost is not null && !CommitEditor())
        {
            e.Handled = true;
            return;
        }
        bool ctrl = (e.KeyboardModifiers & ModifierKeys.Control) != 0;
        bool shift = (e.KeyboardModifiers & ModifierKeys.Shift) != 0;
        var active = shift && e.Key is not (Key.Enter or Key.Tab) ? _edge : _anchor;
        if (e.Key == Key.Down && (e.KeyboardModifiers & ModifierKeys.Alt) != 0 && FilterRequested is { } openFilter &&
            TryFilterHeader(_anchor, out _))
        {
            openFilter(_anchor);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key is Key.C or Key.V or Key.X or Key.A)
        {
            switch (e.Key)
            {
                case Key.C: CopyRequested?.Invoke(this, EventArgs.Empty); break;
                case Key.V: PasteRequested?.Invoke(this, EventArgs.Empty); break;
                case Key.X:
                    if (!_readOnly) CutRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case Key.A: Select(default, new CellAddress(RowLimit - 1, ColumnLimit - 1), scroll: false); break;
            }
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && (ctrl || shift))
        {
            if (ctrl && shift) Select(default, new(RowLimit - 1, ColumnLimit - 1), scroll: false);
            else SetSelection(_anchor, _edge, ctrl ? GridSelectionAxis.Columns : GridSelectionAxis.Rows, [], scroll: false);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)) return;
        var target = e.Key switch
        {
            Key.Left => ctrl ? NavigateData(active, WorksheetAxis.Column, -1) : MoveCell(active, 0, -1),
            Key.Right => ctrl ? NavigateData(active, WorksheetAxis.Column, 1) : MoveCell(active, 0, 1),
            Key.Up => ctrl ? NavigateData(active, WorksheetAxis.Row, -1) : MoveCell(active, -1, 0),
            Key.Down => ctrl ? NavigateData(active, WorksheetAxis.Row, 1) : MoveCell(active, 1, 0),
            Key.PageUp => new CellAddress(RowForRank(_rows.CountBefore(active.Row) - ScrollableRows), active.Column),
            Key.PageDown => new CellAddress(RowForRank(_rows.CountBefore(active.Row) + ScrollableRows), active.Column),
            Key.Enter => MoveCell(active, shift ? -1 : 1, 0),
            Key.Tab => MoveCell(active, 0, shift ? -1 : 1),
            Key.Home => Clamp(ctrl ? NearestVisibleRow(0) : active.Row, NearestVisibleColumn(0)),
            Key.End when ctrl && _calculation is { } calculation => LastUsed(calculation),
            _ => (CellAddress?)null
        };
        if (target is { } next)
        {
            if (shift && e.Key is not (Key.Enter or Key.Tab))
                SetSelection(_anchor, next, _selectionAxis, _additionalAreas, scroll: true);
            else Select(next, next, scroll: true);
        }
        else if (e.Key is Key.Delete or Key.Back)
            ClearRequested?.Invoke(this, EventArgs.Empty);
        else if (e.Key == Key.F2)
            OpenEditor();
        else
            return;
        e.Handled = true;

        CellAddress LastUsed(WorkbookCalculation calculation)
        {
            var address = calculation.LastSelectionCell(_sheet.Id);
            return Clamp(NearestVisibleRow(address.Row), NearestVisibleColumn(address.Column));
        }
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        if (!_editing && !_readOnly && !e.Handled && !string.IsNullOrEmpty(e.Text) && !char.IsControl(e.Text[0]))
        {
            OpenEditor(e.Text);
            e.Handled = true;
        }
    }

    internal string Display(CellAddress address)
    {
        if (_sheet is not { } sheet || _calculation is not { } calculation) return "";
        address = MergeAnchor(address);
        var cell = sheet.Cells.GetValueOrDefault(address);
        if (VisibleFormula(address) is { } formula) return formula;
        var reading = calculation.Inspect(sheet.Id, address);
        if (reading.DisplayValue is { Kind: FormulaValueKind.Error, Text: "#NAME?" } && !reading.ImportedStaleValue.HasValue &&
            EditHost?.IsPendingFunction(calculation, sheet, address) == true) return "待运行";
        return reading.DisplayValue.Display(cell?.Style, culture: null, calculation.DateSystem) +
            (reading.ImportedStaleValue.HasValue ? "（原缓存，需重算）" : reading.NeedsRecalculation ? "（待重算）" : "");
    }

    internal string? VisibleFormula(CellAddress address)
    {
        if (!_showFormulas || _sheet is not { } sheet || sheet.Cells.GetValueOrDefault(address) is not { IsFormula: true } cell ||
            !WorksheetProtectionPolicy.CanShowFormula(sheet, address)) return null;
        var formula = PresentFormula(cell.Input, address);
        return sheet.ArrayFormulaAt(address) is null ? formula : "{" + formula + "}";
    }

    private string PresentFormula(string formula, CellAddress address) => FormulaPresenter?.Invoke(formula, address) ?? formula;

    internal int RowAtSlot(int slot) => RowForRank(AxisAtSlot(slot, FrozenRows, _firstRow));
    internal int ColumnAtSlot(int slot) => ColumnForRank(AxisAtSlot(slot, FrozenColumns, _firstColumn));

    internal Rect BoundsFor(CellAddress address)
    {
        if (!_rows.IsVisible(address.Row) || !_columns.IsVisible(address.Column)) return Rect.Empty;
        int rank = _rows.CountBefore(address.Row);
        int slot = AxisSlot(rank, FrozenRows, _firstRow);
        double height = RowPosition(rank + 1) - RowPosition(rank);
        int column = _columns.CountBefore(address.Column);
        double x = ColumnPosition(column);
        if (column >= FrozenColumns) x += FrozenColumnsWidth - ColumnPosition(_firstColumn);
        return new(RowHeaderWidth + x, slot < 0 ? HeaderHeight - height : RowTopAtSlot(slot),
            ColumnPosition(column + 1) - ColumnPosition(column), height);
    }

    internal double RowTopAtSlot(int slot)
    {
        int frozen = FrozenRows;
        int rank = AxisAtSlot(slot, frozen, _firstRow);
        return HeaderHeight + (slot < frozen ? RowPosition(rank) : RowPosition(frozen) + RowPosition(rank) - RowPosition(_firstRow));
    }

    internal double RowHeightAtSlot(int slot)
    {
        int rank = AxisAtSlot(slot, FrozenRows, _firstRow);
        return RowPosition(rank + 1) - RowPosition(rank);
    }

    internal double RowsHeight(int start, int count) => count == 0 ? 0 :
        RowTopAtSlot(start + count - 1) + RowHeightAtSlot(start + count - 1) - RowTopAtSlot(start);

    internal double FrozenRowsHeight => RowPosition(FrozenRows);
    internal int VisibleRowsIncludingPartial => Math.Min(RemainingRows,
        FrozenRows + RowsThatFit(_firstRow, Math.Max(0, DataHeight - FrozenRowsHeight), includePartial: true));

    internal double ColumnLeftAtSlot(int slot)
    {
        int rank = AxisAtSlot(slot, FrozenColumns, _firstColumn);
        return RowHeaderWidth + (slot < FrozenColumns ? ColumnPosition(rank) :
            FrozenColumnsWidth + ColumnPosition(rank) - ColumnPosition(_firstColumn));
    }

    internal double ColumnWidthAtSlot(int slot)
    {
        int rank = AxisAtSlot(slot, FrozenColumns, _firstColumn);
        return ColumnPosition(rank + 1) - ColumnPosition(rank);
    }

    internal double ColumnsWidth(int start, int count) => count == 0 ? 0 :
        ColumnLeftAtSlot(start + count - 1) + ColumnWidthAtSlot(start + count - 1) - ColumnLeftAtSlot(start);

    internal double FrozenColumnsWidth => ColumnPosition(FrozenColumns);

    internal int VisibleColumnsIncludingPartial => !HasVariableColumns
        ? Math.Max(0, Math.Min(RemainingColumns, (int)Math.Ceiling(DataWidth / ColumnWidth)))
        : FrozenColumns + ColumnsThatFit(_firstColumn, Math.Max(0, DataWidth - FrozenColumnsWidth), true);

    internal CellAddress MergeAnchor(CellAddress address) => _sheet?.MergeAt(address)?.Anchor ?? address;

    internal Rect VisibleBounds(CellRange range, int rows, int columns)
    {
        var vertical = VisibleSpan(_rows.CountBefore(range.Top), _rows.CountBefore(range.Bottom + 1) - 1, FrozenRows, _firstRow, rows);
        var horizontal = VisibleSpan(_columns.CountBefore(range.Left), _columns.CountBefore(range.Right + 1) - 1, FrozenColumns, _firstColumn, columns);
        return vertical.Count == 0 || horizontal.Count == 0 ? Rect.Empty
            : new Rect(ColumnLeftAtSlot(horizontal.Start), RowTopAtSlot(vertical.Start),
                ColumnsWidth(horizontal.Start, horizontal.Count), RowsHeight(vertical.Start, vertical.Count));
    }

    private static (int Start, int Count) VisibleSpan(int low, int high, int frozen, int first, int visible)
    {
        int frozenLast = Math.Min(high, Math.Min(frozen, visible) - 1);
        int scrollFirst = Math.Max(low, first);
        int scrollLast = Math.Min(high, first + visible - frozen - 1);
        bool hasFrozen = frozenLast >= low;
        bool hasScrolling = scrollLast >= scrollFirst;
        if (!hasFrozen && !hasScrolling) return default;
        int start = hasFrozen ? low : frozen + scrollFirst - first;
        int last = hasScrolling ? frozen + scrollLast - first : frozenLast;
        return (start, last - start + 1);
    }

    private void UpdateRange()
    {
        _selection = SelectionArea(_anchor, _edge, _selectionAxis, _explicitArea);
        _selectionSet = BuildSelectionSet(_selection, _additionalAreas);
    }

    private CellAddress MoveCell(CellAddress start, int rowOffset, int columnOffset)
    {
        var merge = _sheet?.MergeAt(start);
        var range = merge?.Range ?? new CellRange(start, start);
        int row = rowOffset < 0 ? RowForRank(_rows.CountBefore(range.Top) - 1)
            : rowOffset > 0 ? RowForRank(_rows.CountBefore(range.Bottom + 1)) : start.Row;
        int column = columnOffset < 0 ? ColumnForRank(_columns.CountBefore(range.Left) - 1)
            : columnOffset > 0 ? ColumnForRank(_columns.CountBefore(range.Right + 1)) : start.Column;
        return Clamp(row, column);
    }

    private Rect EditorBounds() => _sheet?.MergeAt(_editAddress) is { } merge
        ? VisibleBounds(merge.Range, VisibleRows, VisibleColumns) : BoundsFor(_editAddress);

    private static int AxisAtSlot(int slot, int frozen, int first) => slot < frozen ? slot : first + slot - frozen;
    private static int AxisSlot(int index, int frozen, int first) => index < frozen ? index : index < first ? -1 : frozen + index - first;
    private int RowForRank(int rank) => _visibleRowCount == 0 ? 0 : _rows.RowAt(Math.Clamp(rank, 0, _visibleRowCount - 1));
    private int NearestVisibleRow(int row) => RowForRank(_rows.CountBefore(row));
    private int ColumnForRank(int rank) => _visibleColumnCount == 0 ? 0 : _columns.ColumnAt(Math.Clamp(rank, 0, _visibleColumnCount - 1));
    private int NearestVisibleColumn(int column) => ColumnForRank(_columns.CountBefore(column));

    private CellAddress AddressAt(Point point)
    {
        double offset = Math.Max(0, point.Y - HeaderHeight);
        int frozen = FrozenRows;
        double band = RowPosition(frozen);
        int rank = Math.Clamp(VisibleRankAt(offset < band ? offset : RowPosition(_firstRow) + offset - band),
            0, Math.Max(0, _visibleRowCount - 1));
        double horizontal = Math.Max(0, point.X - RowHeaderWidth);
        double frozenColumns = FrozenColumnsWidth;
        int column = ColumnForRank(ColumnRankAt(horizontal < frozenColumns ? horizontal :
            ColumnPosition(_firstColumn) + horizontal - frozenColumns));
        return Clamp(RowForRank(rank), column);
    }

    private bool Contains(CellAddress address) => address.IsValid && address.Row < RowLimit && address.Column < ColumnLimit;
    private CellAddress Clamp(int row, int column) => new(Math.Clamp(row, 0, RowLimit - 1), Math.Clamp(column, 0, ColumnLimit - 1));
    private double DataHeight => Math.Max(0, (_surface?.ActualHeight ?? 0) - HeaderHeight);
    private double DataWidth => Math.Max(0, (_surface?.ActualWidth ?? 0) - RowHeaderWidth);
    private int VisibleRows => FrozenRows + Math.Max(1, RowsThatFit(_firstRow, Math.Max(0, DataHeight - FrozenRowsHeight), includePartial: false));
    private int UniformVisibleColumns => _visibleColumnCount == 0 ? 0 : Math.Clamp((int)(DataWidth / ColumnWidth), 1, _visibleColumnCount);
    private bool HasVariableColumns => _columnStops is not null || _layout?.HasVariableColumnWidths == true;
    private int VisibleColumns => !HasVariableColumns || _visibleColumnCount == 0 ? UniformVisibleColumns :
        FrozenColumns + Math.Max(1, ColumnsThatFit(_firstColumn, Math.Max(0, DataWidth - FrozenColumnsWidth), false));
    private int ScrollableRows => VisibleRows - FrozenRows;
    private int ScrollableColumns => VisibleColumns - FrozenColumns;

    private double ColumnPosition(int rank) => _columnStops is { } stops
        ? stops[Math.Clamp(rank, 0, stops.Length - 1)] * _zoom
        : (_layout?.VisibleColumnPosition(rank) ?? rank * WorksheetGridLayout.ColumnWidth) * _zoom;

    private int ColumnRankAt(double offset)
    {
        if (_columnStops is null) return _layout?.VisibleColumnAt(offset / _zoom) ?? 0;
        int index = Array.BinarySearch(_columnStops!, offset / _zoom);
        return index < 0 ? ~index - 1 : index;
    }

    private int ColumnsThatFit(int first, double available, bool includePartial)
    {
        if (first >= _visibleColumnCount || available <= 0) return 0;
        double end = ColumnPosition(first) + available;
        int last = ColumnRankAt(end);
        if (includePartial && ColumnPosition(last) < end - 1e-7) last++;
        return Math.Clamp(last - first, 0, _visibleColumnCount - first);
    }

    private double RowPosition(int rank) => (_layout?.VisibleRowPosition(rank) ?? rank * 28) * _zoom;
    private int VisibleRankAt(double offset) => _layout?.VisibleRowAt(offset / _zoom) ?? (int)(offset / (28 * _zoom));

    private int RowsThatFit(int first, double height, bool includePartial)
    {
        if (height <= 0 || first >= _visibleRowCount) return 0;
        double end = RowPosition(first) + height;
        int last = VisibleRankAt(end);
        if (includePartial && RowPosition(last) < end - 1e-7) last++;
        return Math.Clamp(last - first, 0, _visibleRowCount - first);
    }

    private void EnsureVisible(CellAddress address)
    {
        int target = _rows.CountBefore(address.Row);
        int row = _firstRow;
        if (target >= FrozenRows)
        {
            if (target < _firstRow) row = target;
            else if (RowPosition(target + 1) - RowPosition(_firstRow) > DataHeight - FrozenRowsHeight)
            {
                var first = RowPosition(target + 1) - (DataHeight - FrozenRowsHeight);
                row = VisibleRankAt(first);
                if (RowPosition(row) < first - 1e-7) row++;
                row = Math.Min(row, target);
            }
        }
        int columnRank = _columns.CountBefore(address.Column);
        int column = ScrollTo(columnRank, FrozenColumns, _firstColumn, ScrollableColumns);
        if (HasVariableColumns && columnRank >= FrozenColumns)
        {
            double start = ColumnPosition(columnRank + 1) - Math.Max(0, DataWidth - FrozenColumnsWidth);
            int fit = ColumnRankAt(start);
            if (ColumnPosition(fit) < start - 1e-7) fit++;
            column = columnRank < _firstColumn ? columnRank : Math.Max(_firstColumn, Math.Min(fit, columnRank));
        }
        MoveViewport(row, column);
    }

    private static int ScrollTo(int target, int frozen, int first, int count)
        => target < frozen ? first : target < first ? target : Math.Max(first, target - count + 1);

    private void MoveViewport(int row, int column)
    {
        int oldRow = _firstRow, oldColumn = _firstColumn;
        _firstRow = row;
        _firstColumn = column;
        RefreshViewport();
        if (_firstRow != oldRow || _firstColumn != oldColumn)
            _automation?.InvalidatePeer();
    }

    private void RefreshViewport()
    {
        double firstAtBottom = Math.Max(0, RowPosition(_visibleRowCount) - (DataHeight - FrozenRowsHeight));
        int lastStart = VisibleRankAt(firstAtBottom);
        if (RowPosition(lastStart) < firstAtBottom - 1e-7) lastStart++;
        int maximumRow = Math.Max(FrozenRows, Math.Min(_visibleRowCount - 1, lastStart));
        _firstRow = Math.Clamp(_firstRow, FrozenRows, maximumRow);
        int maximumColumn = _visibleColumnCount - ScrollableColumns;
        if (HasVariableColumns)
        {
            double lastOffset = Math.Max(0, ColumnPosition(_visibleColumnCount) - (DataWidth - FrozenColumnsWidth));
            int lastColumn = ColumnRankAt(lastOffset);
            if (ColumnPosition(lastColumn) < lastOffset - 1e-7) lastColumn++;
            maximumColumn = Math.Max(FrozenColumns, Math.Min(_visibleColumnCount - 1, lastColumn));
        }
        _firstColumn = Math.Clamp(_firstColumn, FrozenColumns, maximumColumn);
        _syncing = true;
        try
        {
            if (_vertical is not null)
            {
                _vertical.Maximum = maximumRow;
                _vertical.Minimum = FrozenRows;
                _vertical.ViewportSize = ScrollableRows;
                _vertical.SmallChange = 1;
                _vertical.LargeChange = ScrollableRows;
                _vertical.Value = _firstRow;
            }
            if (_horizontal is not null)
            {
                _horizontal.Maximum = maximumColumn;
                _horizontal.Minimum = FrozenColumns;
                _horizontal.ViewportSize = ScrollableColumns;
                _horizontal.SmallChange = 1;
                _horizontal.LargeChange = ScrollableColumns;
                _horizontal.Value = _firstColumn;
            }
        }
        finally { _syncing = false; }
        if (_editing)
        {
            var rect = EditorBounds();
            if (rect.IsEmpty || rect.X < RowHeaderWidth || rect.Y < HeaderHeight || rect.X > (_surface?.ActualWidth ?? 0) || rect.Y > (_surface?.ActualHeight ?? 0))
                EndEditor(commit: EditHost is null);
            else PositionInput();
        }
        RefreshRangeAdorners();
        _surface?.InvalidateVisual();
        ViewportChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => _automation ??= new CellGridAutomationPeer(this);

    internal void UpdateFromAutomation(CellAddress address, string value)
    {
        if (!CanEditCell(address) || !Contains(address))
            throw new InvalidOperationException("当前工作表为只读。");
        CellEdited?.Invoke(this, new GridCellEdit(MergeAnchor(address), value));
    }

    internal Rect ScreenCell(CellAddress address, bool rowHeader, bool columnHeader)
    {
        if (_surface is null)
            return Rect.Empty;
        var cell = !rowHeader && !columnHeader && _sheet?.MergeAt(address) is { } merge
            ? VisibleBounds(merge.Range, VisibleRows, VisibleColumns) : BoundsFor(address);
        if (cell.IsEmpty) return Rect.Empty;
        if (rowHeader) cell = new Rect(0, cell.Y, RowHeaderWidth, cell.Height);
        if (columnHeader) cell = new Rect(cell.X, 0, cell.Width, HeaderHeight);
        var clipped = Rect.Intersect(cell, new Rect(rowHeader ? 0 : RowHeaderWidth, columnHeader ? 0 : HeaderHeight,
            Math.Max(0, _surface.ActualWidth - (rowHeader ? 0 : RowHeaderWidth)), Math.Max(0, _surface.ActualHeight - (columnHeader ? 0 : HeaderHeight))));
        if (clipped.IsEmpty || clipped.Width == 0 || clipped.Height == 0)
            return Rect.Empty;
        var topLeft = _surface.PointToScreen(new Point(clipped.Left, clipped.Top));
        var bottomRight = _surface.PointToScreen(new Point(clipped.Right, clipped.Bottom));
        return new Rect(topLeft, bottomRight);
    }
}

/// <summary>Viewport drawing primitive mounted by the CellGrid control template.</summary>
public sealed partial class CellSurface : FrameworkElement
{
    private const int TextCacheCapacity = 4_096;
    private readonly Dictionary<string, Brush> _colors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<TextKey, FormattedText> _textLayouts = [];
    private readonly Queue<TextKey> _textOrder = [];
    private readonly Dictionary<CellTextPlanKey, WorksheetTextPlan> _cellTextPlans = [];
    private readonly Dictionary<CellGlyphKey, FormattedText> _cellGlyphs = [];
    internal CellGrid? Owner { get; set; }
    private readonly RasterImageStore _cellPictures = new();

    public CellSurface() => Unloaded += (_, _) => _cellPictures.Clear();

    public static readonly DependencyProperty PaperProperty = BrushProperty(nameof(Paper), "#FFFFFF");
    public static readonly DependencyProperty HeaderProperty = BrushProperty(nameof(Header), "#F0F4EF");
    public static readonly DependencyProperty LineProperty = BrushProperty(nameof(Line), "#DFE7DE");
    public static readonly DependencyProperty HeaderLineProperty = BrushProperty(nameof(HeaderLine), "#DFE7DE");
    public static readonly DependencyProperty InkProperty = BrushProperty(nameof(Ink), "#172922");
    public static readonly DependencyProperty MutedProperty = BrushProperty(nameof(Muted), "#50635A");
    public static readonly DependencyProperty SelectionFillProperty = BrushProperty(nameof(SelectionFill), "#DDEBE0");
    public static readonly DependencyProperty DocumentSecondaryProperty = BrushProperty(nameof(DocumentSecondary), "#50635A");
    public static readonly DependencyProperty DocumentSelectionProperty = DependencyProperty.Register(nameof(DocumentSelection), typeof(Brush), typeof(CellSurface),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(48, 161, 193, 170)), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SelectionLineProperty = BrushProperty(nameof(SelectionLine), "#226349");
    public static readonly DependencyProperty PaneDividerProperty = BrushProperty(nameof(PaneDivider), "#899C91");
    public static readonly DependencyProperty StaleCacheIndicatorProperty = BrushProperty(nameof(StaleCacheIndicator), "#A36C27");
    public static readonly DependencyProperty ValidationCircleProperty = BrushProperty(nameof(ValidationCircle), "#B5444B");
    public static readonly DependencyProperty DataGlyphProperty = GlyphProperty(nameof(DataGlyph),
        "M 0,-6 L 6,-3 0,0 -6,-3 Z M -6,0 L 0,3 6,0 M -6,3 L 0,6 6,3");
    public Geometry DataGlyph { get => (Geometry)GetValue(DataGlyphProperty)!; set => SetValue(DataGlyphProperty, value); }
    public static readonly DependencyProperty FilterGlyphProperty = GlyphProperty(nameof(FilterGlyph), "M -3,-1 L 0,2 L 3,-1");
    public static readonly DependencyProperty ActiveFilterGlyphProperty = GlyphProperty(nameof(ActiveFilterGlyph),
        "M -4,-3 L 4,-3 L 0,1 L 0,4 M -4,-3 L 0,1");
    public Brush Paper { get => (Brush)GetValue(PaperProperty)!; set => SetValue(PaperProperty, value); }
    public Brush Header { get => (Brush)GetValue(HeaderProperty)!; set => SetValue(HeaderProperty, value); }
    public Brush Line { get => (Brush)GetValue(LineProperty)!; set => SetValue(LineProperty, value); }
    public Brush HeaderLine { get => (Brush)GetValue(HeaderLineProperty)!; set => SetValue(HeaderLineProperty, value); }
    public Brush Ink { get => (Brush)GetValue(InkProperty)!; set => SetValue(InkProperty, value); }
    public Brush Muted { get => (Brush)GetValue(MutedProperty)!; set => SetValue(MutedProperty, value); }
    public Brush SelectionFill { get => (Brush)GetValue(SelectionFillProperty)!; set => SetValue(SelectionFillProperty, value); }
    public Brush DocumentSecondary { get => (Brush)GetValue(DocumentSecondaryProperty)!; set => SetValue(DocumentSecondaryProperty, value); }
    public Brush DocumentSelection { get => (Brush)GetValue(DocumentSelectionProperty)!; set => SetValue(DocumentSelectionProperty, value); }
    public Brush SelectionLine { get => (Brush)GetValue(SelectionLineProperty)!; set => SetValue(SelectionLineProperty, value); }
    public Brush PaneDivider { get => (Brush)GetValue(PaneDividerProperty)!; set => SetValue(PaneDividerProperty, value); }
    public Brush StaleCacheIndicator { get => (Brush)GetValue(StaleCacheIndicatorProperty)!; set => SetValue(StaleCacheIndicatorProperty, value); }
    public Brush ValidationCircle { get => (Brush)GetValue(ValidationCircleProperty)!; set => SetValue(ValidationCircleProperty, value); }
    public Geometry FilterGlyph { get => (Geometry)GetValue(FilterGlyphProperty)!; set => SetValue(FilterGlyphProperty, value); }
    public Geometry ActiveFilterGlyph { get => (Geometry)GetValue(ActiveFilterGlyphProperty)!; set => SetValue(ActiveFilterGlyphProperty, value); }

    private static DependencyProperty BrushProperty(string name, string value) => DependencyProperty.Register(name, typeof(Brush), typeof(CellSurface),
        new FrameworkPropertyMetadata(UiState.Brush(value), FrameworkPropertyMetadataOptions.AffectsRender));

    private static DependencyProperty GlyphProperty(string name, string path) => DependencyProperty.Register(name, typeof(Geometry), typeof(CellSurface),
        new FrameworkPropertyMetadata(Geometry.Parse(path), FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext context)
    {
        if (Owner is not { Sheet: { } sheet, Calculation: { } calc } grid || ActualWidth <= 1 || ActualHeight <= 1)
            return;
        var area = new Rect(0, 0, ActualWidth, ActualHeight);
        context.DrawRectangle(Paper, null, area);
        context.PushClip(new RectangleGeometry(area));
        var range = grid.Selection;
        var selection = grid.SelectionSet;
        double gutter = grid.RowHeaderWidth, heading = grid.HeaderHeight;
        double zoom = grid.Zoom;
        int rows = Math.Max(0, grid.VisibleRowsIncludingPartial);
        int columns = grid.VisibleColumnsIncludingPartial;
        context.DrawRectangle(Header, null, new Rect(0, 0, ActualWidth, heading));
        context.DrawRectangle(Header, null, new Rect(0, 0, gutter, ActualHeight));
        var line = new Pen(Line, 1);
        var headerLine = new Pen(HeaderLine, 1);
        var ink = new Pen(SelectionLine, 1.6);
        var acrossValues = new List<(CellAddress Address, CellStyle? Style, Rect Bounds)>();
        var overflowing = new List<(WorksheetTextPlan Plan, CellStyle? Style, Brush Brush, Rect Bounds, Rect Clip)>();
        HashSet<CellAddress>? sparklineDestinations = null;
        List<Rect>? validationMarks = grid.HasValidationMarks ? [] : null;
        var rowLabels = new int[rows];
        var columnLabels = new int[columns];
        var palette = calc.CellPalette;
        float decorationScale = (float)(zoom / WorksheetGridLayout.PointsPerPixel);
        WorksheetCellDecorationDrawing.FillRectangle paintDecoration = (rectangle, color) =>
            context.DrawRectangle(ColorBrush(color), null, new Rect(rectangle.Left, rectangle.Top, rectangle.Width, rectangle.Height));
        WorksheetCellDecorationDrawing.DrawLine strokeDecoration = (start, end, color, weight) =>
            context.DrawLine(new Pen(ColorBrush(color), weight), new Point(start.X, start.Y), new Point(end.X, end.Y));
        var merges = new List<(WorksheetMerge Merge, Rect Bounds)>();
        foreach (var merge in sheet.Merges)
        {
            var bounds = grid.VisibleBounds(merge.Range, rows, columns);
            if (!bounds.IsEmpty) merges.Add((merge, bounds));
        }

        for (int column = 0; column <= columns; column++)
        {
            double x = Math.Round(grid.ColumnLeftAtSlot(column)) + .5;
            context.DrawLine(line, new Point(x, heading), new Point(x, ActualHeight));
        }
        for (int row = 0; row <= rows; row++)
        {
            double y = Math.Round(RowEdge(row)) + .5;
            context.DrawLine(line, new Point(gutter, y), new Point(ActualWidth, y));
        }

        for (int col = 0; col < columns; col++)
        {
            int column = columnLabels[col] = grid.ColumnAtSlot(col);
            if (heading > 0)
            {
                var label = new Rect(grid.ColumnLeftAtSlot(col), 0, grid.ColumnWidthAtSlot(col), heading);
                if (selection.HasSelectedColumn(column))
                    context.DrawRectangle(SelectionFill, null, label);
                DrawText(context, grid.ColumnCaption(column), label, 11.5 * zoom, Muted, TextAlignment.Center);
            }
        }

        for (int r = 0; r < rows; r++)
        {
            int row = rowLabels[r] = grid.RowAtSlot(r);
            double rowHeight = grid.RowHeightAtSlot(r);
            double y = grid.RowTopAtSlot(r);
            if (gutter > 0)
            {
                var label = new Rect(0, y, gutter, rowHeight);
                if (selection.HasSelectedRow(row))
                    context.DrawRectangle(SelectionFill, null, label);
                DrawText(context, (row + 1).ToString(CultureInfo.InvariantCulture), label, 11.5 * zoom, Muted, TextAlignment.Center);
            }

            for (int c = 0; c < columns; c++)
            {
                var address = new CellAddress(row, columnLabels[c]);
                if (IsMerged(address)) continue;
                var rect = new Rect(grid.ColumnLeftAtSlot(c), y, grid.ColumnWidthAtSlot(c), rowHeight);
                if (validationMarks is not null && grid.IsValidationMarked(address)) validationMarks.Add(rect);
                var cell = sheet.Cells.GetValueOrDefault(address);
                var appearance = calc.GetCellAppearance(sheet.Id, address);
                var style = appearance.Style;
                if (WorksheetCellDecorationDrawing.HasFill(style))
                    WorksheetCellDecorationDrawing.Fill(style, PageBounds(rect), palette, decorationScale, paintDecoration);
                if (selection.Contains(address) && address != grid.Anchor)
                    context.DrawRectangle(DocumentSelection, null, rect);
                if (style?.Borders?.Diagonal is not null)
                    WorksheetCellDecorationDrawing.Diagonals(style, PageBounds(rect), palette, decorationScale, .65f, strokeDecoration);
                DrawSparkline(address, rect);
                var textBounds = rect;
                if (grid.TryFilterHeader(address, out bool filterActive) && CellGrid.FilterButtonBounds(rect) is { IsEmpty: false } button)
                {
                    DrawFilterButton(button, filterActive);
                    textBounds = new Rect(rect.Left, rect.Top, Math.Max(0, button.Left - rect.Left - 2), rect.Height);
                }
                if (cell is null && !calc.IsCalculatedDestination(sheet.Id, address)) continue;
                double inset = DrawConditionalMarks(appearance, rect);
                if (!appearance.ShowValue) continue;
                if (style?.HorizontalAlignment == CellHorizontalAlignment.CenterAcross &&
                    sheet.CenteredAcrossRange(address) is { Count: > 1 } centered)
                    acrossValues.Add((address, style, InsetLeft(grid.VisibleBounds(centered, rows, columns), inset)));
                else
                    DrawValue(address, style, InsetLeft(textBounds, inset), textBounds.Width == rect.Width ? c : -1);
            }
        }

        double RowEdge(int row) => row < rows ? grid.RowTopAtSlot(row) :
            row == 0 ? heading : grid.RowTopAtSlot(row - 1) + grid.RowHeightAtSlot(row - 1);

        static FixedPageRect PageBounds(Rect rect) => new((float)rect.Left, (float)rect.Top, (float)rect.Right, (float)rect.Bottom);

        void DrawFilterButton(Rect button, bool active)
        {
            context.DrawRoundedRectangle(active ? SelectionFill : Header, null, button, 3, 3);
            context.PushTransform(new TranslateTransform(button.Left + button.Width / 2, button.Top + button.Height / 2));
            context.DrawGeometry(null, new Pen(active ? SelectionLine : Muted, 1.15), active ? ActiveFilterGlyph : FilterGlyph);
            context.Pop();
        }
        for (int column = 0; column <= columns; column++)
        {
            double x = Math.Round(grid.ColumnLeftAtSlot(column)) + 0.5;
            context.DrawLine(headerLine, new Point(x, 0), new Point(x, heading));
        }
        for (int row = 0; row <= rows; row++)
        {
            double y = Math.Round(RowEdge(row)) + 0.5;
            context.DrawLine(headerLine, new Point(0, y), new Point(gutter, y));
        }
        var clip = new Rect(gutter, heading, Math.Max(0, ActualWidth - gutter), Math.Max(0, ActualHeight - heading));
        context.PushClip(new RectangleGeometry(clip));
        foreach (var (merge, rectangle) in merges)
        {
            var cell = sheet.Cells.GetValueOrDefault(merge.Anchor);
            if (validationMarks is not null && grid.IsValidationMarked(merge.Anchor)) validationMarks.Add(rectangle);
            var appearance = calc.GetCellAppearance(sheet.Id, merge.Anchor);
            var style = appearance.Style;
            var bounds = new Rect(rectangle.X + .5, rectangle.Y + .5, rectangle.Width, rectangle.Height);
            if (WorksheetCellDecorationDrawing.HasFill(style))
                WorksheetCellDecorationDrawing.Fill(style, PageBounds(bounds), palette, decorationScale, paintDecoration);
            else context.DrawRectangle(Paper, line, bounds);
            if (selection.Intersects(merge.Range) && !merge.Range.Contains(grid.Anchor))
                context.DrawRectangle(DocumentSelection, null, bounds);
            WorksheetCellDecorationDrawing.Diagonals(style, PageBounds(rectangle), palette, decorationScale, .65f, strokeDecoration);
            var anchor = grid.BoundsFor(merge.Anchor);
            if (anchor.Left >= gutter && anchor.Top >= heading &&
                anchor.Left < ActualWidth && anchor.Top < ActualHeight)
            {
                DrawSparkline(merge.Anchor, rectangle);
                if (cell is not null)
                {
                    double inset = DrawConditionalMarks(appearance, rectangle);
                    if (appearance.ShowValue) DrawValue(merge.Anchor, style, InsetLeft(rectangle, inset));
                }
            }
        }
        foreach (var (address, style, bounds) in acrossValues)
            DrawValue(address, style, bounds);
        foreach (var item in overflowing)
            DrawCellText(context, item.Plan, item.Style, item.Brush, item.Bounds, item.Clip, zoom);
        WorksheetCellDecorationDrawing.Edges(sheet, rowLabels, columnLabels, (row, column) =>
            FixedPageRect.Create((float)grid.ColumnLeftAtSlot(column), (float)grid.RowTopAtSlot(row),
                (float)grid.ColumnWidthAtSlot(column), (float)grid.RowHeightAtSlot(row)),
            palette, decorationScale, .7f, strokeDecoration);
        if (validationMarks is { Count: > 0 })
        {
            var marker = new Pen(ValidationCircle, 1.4);
            foreach (var bounds in validationMarks)
                if (bounds.Width > 8 && bounds.Height > 8)
                {
                    var ring = new Rect(bounds.X + 1.5, bounds.Y + 1.5, bounds.Width - 3, bounds.Height - 3);
                    double radius = Math.Min(6, Math.Min(ring.Width, ring.Height) / 2);
                    context.DrawRoundedRectangle(null, marker, ring, radius, radius);
                }
        }
        var arrayRange = sheet.ArrayFormulaAt(grid.Anchor)?.Range ?? calc.SpillAt(sheet.Id, grid.Anchor)?.Range;
        if (arrayRange is { } spillRange)
        {
            var spill = grid.VisibleBounds(spillRange, rows, columns);
            if (!spill.IsEmpty)
                context.DrawRectangle(null, new Pen(DocumentSecondary, 1), new Rect(spill.X + .5, spill.Y + .5,
                    Math.Max(0, spill.Width - 1), Math.Max(0, spill.Height - 1)));
        }
        if (grid.HasMultipleAreas)
        {
            bool Selected(int r, int c) => r >= 0 && r < rows && c >= 0 && c < columns &&
                selection.Contains(new(rowLabels[r], columnLabels[c]));
            var edge = new Pen(SelectionLine, 1.2);
            for (int r = 0; r < rows; r++)
            for (int c = 0; c < columns; c++)
            {
                if (!Selected(r, c)) continue;
                double x = grid.ColumnLeftAtSlot(c) + .5, right = x + grid.ColumnWidthAtSlot(c) - 1;
                double y = grid.RowTopAtSlot(r) + .5, bottom = y + grid.RowHeightAtSlot(r) - 1;
                if (!Connected(r, c, r - 1, c)) context.DrawLine(edge, new(x, y), new(right, y));
                if (!Connected(r, c, r + 1, c)) context.DrawLine(edge, new(x, bottom), new(right, bottom));
                if (!Connected(r, c, r, c - 1)) context.DrawLine(edge, new(x, y), new(x, bottom));
                if (!Connected(r, c, r, c + 1)) context.DrawLine(edge, new(right, y), new(right, bottom));
            }

            bool Connected(int r, int c, int nextRow, int nextColumn)
            {
                if (!Selected(nextRow, nextColumn)) return false;
                var source = new CellAddress(rowLabels[r], columnLabels[c]);
                var next = new CellAddress(rowLabels[nextRow], columnLabels[nextColumn]);
                return Math.Abs(source.Row - next.Row) <= 1 && Math.Abs(source.Column - next.Column) <= 1 ||
                    selection.Covers(new(source, next));
            }
        }
        else
        {
            var selectedRows = SelectionSlots(rowLabels, grid.FrozenRows, range.Top, range.Bottom).ToArray();
            var selectedColumns = SelectionSlots(columnLabels, grid.FrozenColumns, range.Left, range.Right).ToArray();
            foreach (var (top, rowCount) in selectedRows)
            foreach (var (left, columnCount) in selectedColumns)
            {
                double x = grid.ColumnLeftAtSlot(left) + .5, y = grid.RowTopAtSlot(top) + .5;
                double right = x + Math.Max(0, grid.ColumnsWidth(left, columnCount) - 1);
                double bottom = y + Math.Max(0, grid.RowsHeight(top, rowCount) - 1);
                context.DrawLine(ink, new Point(x, y), new Point(right, y));
                context.DrawLine(ink, new Point(right, y), new Point(right, bottom));
                context.DrawLine(ink, new Point(right, bottom), new Point(x, bottom));
                context.DrawLine(ink, new Point(x, bottom), new Point(x, y));
            }
        }
        DrawPresence(context, grid, sheet, rows, columns, area);
        context.Pop();
        var divider = new Pen(PaneDivider, 1.5);
        if (grid.FrozenRows > 0)
        {
            double y = heading + grid.FrozenRowsHeight;
            context.DrawLine(divider, new Point(0, y), new Point(ActualWidth, y));
        }
        if (grid.FrozenColumns > 0)
        {
            double x = gutter + grid.FrozenColumnsWidth;
            context.DrawLine(divider, new Point(x, 0), new Point(x, ActualHeight));
        }
        context.Pop();

        bool IsMerged(CellAddress address)
        {
            foreach (var (merge, _) in merges)
                if (merge.Range.Contains(address)) return true;
            return false;
        }

        static Rect InsetLeft(Rect value, double inset) => value.IsEmpty || inset == 0 ? value :
            new Rect(value.X + inset, value.Y, Math.Max(0, value.Width - inset), value.Height);

        double DrawConditionalMarks(WorksheetCellAppearance appearance, Rect bounds)
        {
            double padding = Math.Min(3 * zoom, bounds.Width / 4);
            double field = bounds.Width - 2 * padding;
            if (appearance.DataBar is { } bar && field > 0)
            {
                double left = bounds.Left + padding, height = bounds.Height * .63;
                double top = bounds.Top + (bounds.Height - height) / 2;
                if (bar.End > bar.Start)
                {
                    double barWidth = field * (bar.End - bar.Start);
                    var outline = bar.BorderColor is { } stroke
                        ? new Pen(ColorBrush(stroke), Math.Min(.85 * zoom, Math.Min(barWidth, height) / 2)) : null;
                    context.DrawRectangle(WorksheetDataBarBrushes.Fill(bar, ColorBrush(bar.Color)), outline,
                        new Rect(left + field * bar.Start, top, barWidth, height));
                }
                if (bar.Axis is { } axis)
                {
                    double x = left + field * axis;
                    context.DrawLine(new Pen(ColorBrush(bar.AxisColor), .8 * zoom) { DashStyle = DashStyles.Dash },
                        new Point(x, top), new Point(x, top + height));
                }
            }
            if (appearance.Icon is not { } icon) return 0;
            double width = Math.Min(bounds.Width, 22 * zoom);
            double size = Math.Min(13 * zoom, Math.Min(width, bounds.Height) - padding);
            if (size > 0)
                context.DrawImage(WorksheetIconImages.Get(new(icon.Set, icon.Level)), new Rect(
                    bounds.Left + (width - size) / 2, bounds.Top + (bounds.Height - size) / 2, size, size));
            return width - padding;
        }

        void DrawSparkline(CellAddress address, Rect rect)
        {
            if (grid.ShowFormulas || rect.Width < 6 || rect.Height < 6 || calc.CalculateSparkline(sheet.Id, address) is not { NumericCount: > 0 } plot) return;
            double padding = Math.Min(4 * zoom, Math.Min(rect.Width, rect.Height) / 4);
            double width = rect.Width - 2 * padding, height = rect.Height - 2 * padding;
            double left = rect.Left + padding, top = rect.Top + padding;
            if (plot.AxisY is { } axis)
                context.DrawLine(new Pen(ColorBrush(plot.Group.Colors.Axis), Math.Max(.6, .65 * zoom)), At(0, axis), At(1, axis));
            var pen = new Pen(ColorBrush(plot.Group.Colors.Series), Math.Min(padding, Math.Max(.6, plot.Group.LineWeight * zoom)));
            foreach (var segment in plot.Segments)
                context.DrawLine(pen, At(segment.X1, segment.Y1), At(segment.X2, segment.Y2));
            foreach (var bar in plot.Bars)
                context.DrawRectangle(ColorBrush(bar.Color), null, new Rect(left + bar.X * width, top + bar.Top * height,
                    bar.Width * width, bar.Height * height));
            double radius = Math.Min(2 * zoom, padding);
            foreach (var marker in plot.Markers)
                context.DrawEllipse(ColorBrush(marker.Color), null, At(marker.X, marker.Y), radius, radius);

            Point At(double x, double y) => new(left + x * width, top + y * height);
        }

        void DrawValue(CellAddress address, CellStyle? style, Rect rect, int column = -1)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            if (grid.VisibleFormula(address) is { } formula)
            {
                string source = formula.Length > 200 ? formula[..200] : formula;
                DrawText(context, source.ReplaceLineEndings(" "), rect, 12.8 * zoom, Ink, TextAlignment.Left,
                    style?.Bold ?? false, style?.Italic ?? false);
                return;
            }
            if (sheet.Cells.GetValueOrDefault(address)?.RichValue is { } data)
            {
                if (data.IsImage && data.Picture is { } picture && _cellPictures.Get(picture) is { } image)
                {
                    var (w, h) = data.FitPicture(rect.Width - 2 * zoom, rect.Height - 2 * zoom);
                    if (w > 0 && h > 0)
                        context.DrawImage(image, new Rect(rect.Left + (rect.Width - w) / 2, rect.Top + (rect.Height - h) / 2, w, h));
                    return;
                }
                if (!data.IsImage && rect.Width >= 38 * zoom && rect.Height >= 16 * zoom)
                {
                    context.PushTransform(new TranslateTransform(rect.Left + 11 * zoom, rect.Top + rect.Height / 2));
                    context.PushTransform(new ScaleTransform(zoom, zoom));
                    context.DrawGeometry(null, new Pen(SelectionLine, 1.25), DataGlyph);
                    context.Pop();
                    context.Pop();
                    rect = InsetLeft(rect, 18 * zoom);
                    column = -1;
                }
            }
            var reading = calc.Inspect(sheet.Id, address);
            var value = reading.DisplayValue;
            if (value is { Kind: FormulaValueKind.Error, Text: "#NAME?" } && !reading.ImportedStaleValue.HasValue &&
                grid.EditHost?.IsPendingFunction(calc, sheet, address) == true)
            {
                DrawText(context, "待运行", rect, 12 * zoom, DocumentSecondary, TextAlignment.Center, clipToCell: true);
                return;
            }
            var presented = value.Present(style, culture: null, calc.DateSystem);
            string? color = presented.Color is { } sectionColor
                ? calc.GetCellAppearance(sheet.Id, address).ConditionalColor ?? sectionColor : style?.Color;
            var foreground = reading.NeedsRecalculation ? DocumentSecondary : value.Kind == FormulaValueKind.Error
                ? ColorBrush("#984A50") : color is not null ? ColorBrush(color) : Ink;
            if (reading.NeedsRecalculation)
                context.DrawRectangle(StaleCacheIndicator, null, new Rect(rect.Left + 3 * zoom, rect.Top + 3 * zoom, 3 * zoom, 3 * zoom));
            if (presented.Text.Length == 0) return;
            style = DocumentOutput.ResolveWorksheetFont(style, calc.GridFont);
            double point = WorksheetGridLayout.PointsPerPixel / zoom;
            var rich = DocumentOutput.WorksheetRichInput(sheet, calc, address);
            var key = new CellTextPlanKey(presented, value.Kind, style, (float)(rect.Width * point), (float)(rect.Height * point), rich);
            if (!_cellTextPlans.TryGetValue(key, out var plan))
            {
                plan = DocumentOutput.ArrangeWorksheetCell(presented, value.Kind, style, key.Width, key.Height, rich);
                if (presented.Text.Length <= 2048)
                {
                    if (_cellTextPlans.Count >= TextCacheCapacity) _cellTextPlans.Clear();
                    _cellTextPlans.Add(key, plan);
                }
            }
            if (column >= 0 && !grid.ClipCellText && WorksheetCellTextLayout.PermitsOverflow(style, value.Kind) &&
                (plan.TextLeft < 0 || plan.TextRight > key.Width))
            {
                double left = rect.Left, right = rect.Right;
                double desiredLeft = rect.Left + plan.TextLeft / point, desiredRight = rect.Left + plan.TextRight / point;
                for (int next = column - 1; next >= 0 && left > desiredLeft; next--)
                {
                    if (columnLabels[next] != columnLabels[next + 1] - 1 || !Vacant(next)) break;
                    left = grid.ColumnLeftAtSlot(next);
                }
                for (int next = column + 1; next < columns && right < desiredRight; next++)
                {
                    if (columnLabels[next] != columnLabels[next - 1] + 1 || !Vacant(next)) break;
                    right = grid.ColumnLeftAtSlot(next) + grid.ColumnWidthAtSlot(next);
                }
                if (left != rect.Left || right != rect.Right)
                {
                    overflowing.Add((plan, style, foreground, rect, new Rect(left, rect.Top, right - left, rect.Height)));
                    return;
                }
            }
            DrawCellText(context, plan, style, foreground, rect, rect, zoom);

            bool Vacant(int slot)
            {
                var other = new CellAddress(address.Row, columnLabels[slot]);
                return !grid.TryFilterHeader(other, out _) && WorksheetCellTextLayout.CanOverflowInto(sheet, calc, other,
                    sparklineDestinations ??= WorkbookSparklines.Destinations(sheet).ToHashSet());
            }
        }
    }

    private void DrawCellText(DrawingContext context, WorksheetTextPlan plan, CellStyle? style, Brush brush, Rect bounds, Rect clip, double zoom)
    {
        if (plan.Runs.IsEmpty || clip.IsEmpty) return;
        double scale = zoom / WorksheetGridLayout.PointsPerPixel;
        var origin = new Point(bounds.Left + plan.Origin.X * scale, bounds.Top + plan.Origin.Y * scale);
        context.PushClip(new RectangleGeometry(clip));
        if (plan.Rotation != 0) context.PushTransform(new RotateTransform(plan.Rotation, origin.X, origin.Y));
        foreach (var run in plan.Runs)
        {
            var face = run.Format ?? style;
            var ink = run.Format?.Color is { } color ? ColorBrush(color) : brush;
            var key = new CellGlyphKey(run.Text, face?.FontFamily, (run.Points ?? plan.Points) * scale, ink, CultureInfo.CurrentCulture,
                face?.Bold ?? false, face?.Italic ?? false);
            if (!_cellGlyphs.TryGetValue(key, out var glyphs))
            {
                glyphs = new FormattedText(key.Text, key.Culture, FlowDirection.LeftToRight,
                    CellTypeface(key.Bold, key.Italic, key.FontFamily), key.Size, ink, 1);
                TextMeasurement.MeasureText(glyphs);
                if (key.Text.Length <= 2048)
                {
                    if (_cellGlyphs.Count >= TextCacheCapacity) _cellGlyphs.Clear();
                    _cellGlyphs.Add(key, glyphs);
                }
            }
            var position = new Point(origin.X + run.Baseline.X * scale, origin.Y + run.Baseline.Y * scale - glyphs.Baseline);
            double targetWidth = run.Width * scale;
            double measuredWidth = glyphs.WidthIncludingTrailingWhitespace;
            bool adjust = targetWidth > 0 && measuredWidth > 0 && Math.Abs(targetWidth - measuredWidth) > .05;
            if (adjust) context.PushTransform(new ScaleTransform(targetWidth / measuredWidth, 1, position.X, position.Y));
            context.DrawText(glyphs, position);
            if (adjust) context.Pop();
        }
        foreach (var rule in WorksheetCellTextLayout.DecorationRules(plan, style, (float)(bounds.Width / scale)))
            context.DrawLine(new Pen(rule.Color is { } color ? ColorBrush(color) : brush, Math.Max(.65, rule.Width * scale)),
                new Point(origin.X + rule.Start.X * scale, origin.Y + rule.Start.Y * scale),
                new Point(origin.X + rule.End.X * scale, origin.Y + rule.End.Y * scale));
        if (plan.Rotation != 0) context.Pop();
        context.Pop();
    }

    private static IEnumerable<(int Start, int Count)> SelectionSlots(int[] addresses, int frozen, int first, int last)
    {
        int start = -1;
        for (int slot = 0; slot <= addresses.Length; slot++)
        {
            bool selected = slot < addresses.Length && addresses[slot] >= first && addresses[slot] <= last;
            if (start >= 0 && (!selected || slot == frozen))
            {
                yield return (start, slot - start);
                start = -1;
            }
            if (selected && start < 0) start = slot;
        }
    }

    private Brush ColorBrush(string color)
    {
        if (_colors.TryGetValue(color, out var brush))
            return brush;
        brush = UiState.Brush(color);
        if (_colors.Count < 512)
            _colors[color] = brush;
        return brush;
    }

    private void DrawText(DrawingContext context, string value, Rect rect, double size, Brush brush, TextAlignment alignment,
        bool bold = false, bool italic = false, bool clipToCell = false, bool overflowHashes = false)
    {
        if (value.Length == 0 || rect.Width <= 12)
            return;
        var key = new TextKey(value, rect.Width - 12, size, brush, CultureInfo.CurrentCulture, bold, italic, clipToCell, overflowHashes);
        if (!_textLayouts.TryGetValue(key, out var text))
        {
            var typeface = CellTypeface(bold, italic);
            text = clipToCell ? FitCellPreview(key, typeface) : new FormattedText(value, key.Culture, FlowDirection.LeftToRight,
                typeface, size, brush, 1)
            {
                MaxTextWidth = key.Width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis
            };
            if (_textLayouts.Count == TextCacheCapacity) _textLayouts.Remove(_textOrder.Dequeue());
            _textLayouts.Add(key, text);
            _textOrder.Enqueue(key);
        }
        double remaining = Math.Max(0, key.Width - text.Width);
        double offset = alignment == TextAlignment.Center ? remaining / 2 : alignment == TextAlignment.Right ? remaining : 0;
        var origin = new Point(rect.Left + 6 + offset, rect.Top + Math.Max(1, (rect.Height - size * 1.2) / 2));
        if (clipToCell)
            context.PushClip(new RectangleGeometry(new Rect(rect.Left + 5, rect.Top + 1, rect.Width - 10, Math.Max(0, rect.Height - 2))));
        context.DrawText(text, origin);
        if (clipToCell) context.Pop();
    }

    internal static Typeface CellTypeface(bool bold, bool italic, string? family = null) => new(new FontFamily(family ?? "Segoe UI"),
        italic ? FontStyles.Italic : FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);

    private readonly record struct CellTextPlanKey(WorksheetNumberPresentation Text, FormulaValueKind Kind, CellStyle? Style, float Width, float Height,
        WorksheetRichTextInput? Rich);
    private readonly record struct CellGlyphKey(string Text, string? FontFamily, double Size, Brush Brush, CultureInfo Culture, bool Bold, bool Italic);

    private static FormattedText FitCellPreview(TextKey key, Typeface typeface)
    {
        var text = Measure(key.Value);
        if (text.WidthIncludingTrailingWhitespace <= key.Width) return text;
        if (key.OverflowHashes)
        {
            double width = Measure("#").Width;
            return Measure(width <= 0 ? "" : new string('#', (int)Math.Clamp(Math.Floor(key.Width / width), 0, 128)));
        }

        var best = Measure("…");
        if (best.Width > key.Width) return Measure(string.Empty);
        var boundaries = StringInfo.ParseCombiningCharacters(key.Value);
        int lower = 1, upper = boundaries.Length - 1;
        while (lower <= upper)
        {
            int count = lower + (upper - lower) / 2;
            var candidate = Measure(string.Concat(key.Value.AsSpan(0, boundaries[count]).TrimEnd(), "…"));
            if (candidate.Width <= key.Width)
            {
                best = candidate;
                lower = count + 1;
            }
            else upper = count - 1;
        }
        return best;

        FormattedText Measure(string value)
        {
            var measured = new FormattedText(value, key.Culture, FlowDirection.LeftToRight, typeface, key.Size, key.Brush, 1);
            TextMeasurement.MeasureText(measured);
            return measured;
        }
    }

    private readonly record struct TextKey(string Value, double Width, double Size, Brush Brush, CultureInfo Culture,
        bool Bold, bool Italic, bool ClipToCell, bool OverflowHashes);
}
