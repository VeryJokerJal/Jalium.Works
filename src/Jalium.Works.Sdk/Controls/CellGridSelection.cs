using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Automation.Peers;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

internal enum GridSelectionAxis { Cells, Rows, Columns }

public partial class CellGrid
{
    public static readonly DependencyProperty AllowDisjointSelectionProperty = DependencyProperty.Register(nameof(AllowDisjointSelection),
        typeof(bool), typeof(CellGrid), new PropertyMetadata(true, (owner, change) =>
        {
            if (change.NewValue is false && owner is CellGrid { HasMultipleAreas: true } grid)
                grid.SetSelection(grid._anchor, grid._edge, grid._selectionAxis, [], scroll: false);
        }));

    private GridSelectionAxis _selectionAxis;
    private CellRange? _explicitArea;
    private ImmutableArray<CellRange> _additionalAreas = [];
    private WorksheetSelection _selectionSet = WorksheetSelection.Single(new(default, default));
    private SelectionDrag? _selectionDrag;

    /// <summary>The union of all selected areas. <see cref="Selection"/> is the active rectangular area.</summary>
    public WorksheetSelection SelectionSet => _selectionSet;
    public bool AllowDisjointSelection
    {
        get => GetValue(AllowDisjointSelectionProperty) is true;
        set => SetValue(AllowDisjointSelectionProperty, value);
    }

    internal bool HasMultipleAreas => _selectionSet.Areas.Length > 1;
    internal event Action<string>? SelectionRejected;

    /// <summary>Selects multiple areas without editing the worksheet. The first area becomes the active area.</summary>
    public void SelectAreas(WorksheetSelection selection, bool scroll = true)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.IsEmpty) return;
        var all = selection.Areas;
        var active = all[0];
        SetSelection(active.Start, active.End, GridSelectionAxis.Cells, AllowDisjointSelection ? all.RemoveAt(0) : [],
            scroll: false, prepared: AllowDisjointSelection ? selection : null);
        if (scroll) EnsureVisible(_anchor);
    }

    internal void AddSelectionCell(CellAddress address)
    {
        if (_selectionSet.Contains(address)) return;
        if (AllowDisjointSelection) SetSelection(address, address, GridSelectionAxis.Cells, _selectionSet.Areas, scroll: true);
        else Select(_anchor, address, scroll: true);
    }

    internal void RemoveSelectionCell(CellAddress address)
    {
        if (!AllowDisjointSelection) throw new InvalidOperationException("此网格使用连续选区。");
        if (!_selectionSet.Contains(address)) return;
        var area = _sheet?.MergeAt(address)?.Range ?? new CellRange(address, address);
        RemoveSelectionArea(_selectionSet, area);
    }

    internal void ScrollSelectionCellIntoView(CellAddress address)
    {
        if (Contains(address)) EnsureVisible(address);
    }

    internal void SelectAxis(WorksheetAxis axis, int first, int last)
    {
        bool rows = axis == WorksheetAxis.Row;
        var start = rows ? new CellAddress(first, _anchor.Column) : new CellAddress(_anchor.Row, first);
        var end = rows ? new CellAddress(last, _anchor.Column) : new CellAddress(_anchor.Row, last);
        SetSelection(start, end, rows ? GridSelectionAxis.Rows : GridSelectionAxis.Columns, [], scroll: false);
        ScrollSelectionCellIntoView(start);
    }

    private void SetSelection(CellAddress anchor, CellAddress edge, GridSelectionAxis axis,
        ImmutableArray<CellRange> additional, bool scroll, WorksheetSelection? prepared = null, CellRange? explicitArea = null)
    {
        if (!Contains(anchor) || !Contains(edge)) return;
        if (additional.IsDefault) additional = [];
        bool single = anchor == edge && axis == GridSelectionAxis.Cells;
        if (single && prepared is null) anchor = new CellAddress(NearestVisibleRow(anchor.Row), NearestVisibleColumn(anchor.Column));
        anchor = MergeAnchor(anchor);
        if (single) edge = anchor;
        if (_anchor == anchor && _edge == edge && _selectionAxis == axis && _explicitArea == explicitArea && _additionalAreas.SequenceEqual(additional))
        {
            if (scroll) EnsureVisible(edge);
            return;
        }

        if ((EditHost is null || _anchor != anchor) && !CommitEditor()) return;
        var primary = SelectionArea(anchor, edge, axis, explicitArea);
        var set = prepared is not null && _sheet?.Merges.IsEmpty != false &&
            additional.All(area => Contains(area.Start) && Contains(area.End)) ? prepared : BuildSelectionSet(primary, additional);
        _anchor = anchor;
        _edge = edge;
        _selectionAxis = axis;
        _explicitArea = explicitArea;
        _additionalAreas = additional;
        _selection = primary;
        _selectionSet = set;
        if (scroll) EnsureVisible(edge);
        RefreshRangeAdorners();
        _surface?.InvalidateVisual();
        Selected?.Invoke(this, EventArgs.Empty);
        _automation?.RaiseAutomationEvent(AutomationEvents.SelectionPatternOnInvalidated);
    }

    private WorksheetSelection BuildSelectionSet(CellRange active, ImmutableArray<CellRange> additional)
    {
        if (additional.IsDefaultOrEmpty) return WorksheetSelection.Single(active);
        var set = WorksheetSelection.Create(additional.Where(area => Contains(area.Start) && Contains(area.End)).Prepend(active));
        if (_sheet is not { Merges.IsEmpty: false } sheet) return set;
        var merges = sheet.Merges.Where(merge => set.Intersects(merge.Range) && !set.Covers(merge.Range))
            .Select(merge => merge.Range).ToArray();
        return merges.Length == 0 ? set : WorksheetSelection.Create(set.Areas.Concat(merges));
    }

    private CellRange AreaFor(CellAddress anchor, CellAddress edge, GridSelectionAxis axis)
    {
        var range = axis switch
        {
            GridSelectionAxis.Rows => new CellRange(new(anchor.Row, 0), new(edge.Row, ColumnLimit - 1)),
            GridSelectionAxis.Columns => new CellRange(new(0, anchor.Column), new(RowLimit - 1, edge.Column)),
            _ => new CellRange(anchor, edge)
        };
        return _sheet?.ExpandMergedSelection(range) ?? range;
    }

    private CellRange SelectionArea(CellAddress anchor, CellAddress edge, GridSelectionAxis axis, CellRange? explicitArea) =>
        explicitArea is { } area && Contains(area.Start) && Contains(area.End) && area.Contains(anchor)
            ? _sheet?.ExpandMergedSelection(area) ?? area
            : AreaFor(anchor, edge, axis);

    private void BeginSelectionDrag(CellAddress address, GridSelectionAxis axis, bool control, bool shift, bool capture)
    {
        control &= AllowDisjointSelection;
        _selectionDrag = new(shift ? _anchor : address, axis, control ? _selectionSet : null,
            shift ? _additionalAreas : [], control && !shift && _selectionSet.Contains(address));
        UpdateSelectionDrag(address);
        if (capture && CaptureMouse()) _dragging = true;
        else _selectionDrag = null;
    }

    private void UpdateSelectionDrag(CellAddress address)
    {
        if (_selectionDrag is not { } drag) return;
        try
        {
            if (drag.Subtract && drag.Source is { } source)
            {
                RemoveSelectionArea(source, AreaFor(drag.Anchor, address, drag.Axis));
                return;
            }
            SetSelection(drag.Anchor, address, drag.Axis, drag.Source?.Areas ?? drag.Additional, scroll: false);
        }
        catch (InvalidOperationException error)
        {
            SelectionRejected?.Invoke(error.Message);
            _selectionDrag = null;
        }
    }

    private void RemoveSelectionArea(WorksheetSelection source, CellRange area)
    {
        var remaining = source.Except(WorksheetSelection.Single(area));
        if (remaining.IsEmpty) remaining = source;
        if (remaining.Areas.SequenceEqual(_selectionSet.Areas)) return;
        if (remaining.Contains(_anchor))
        {
            var active = remaining.Areas.First(range => range.Contains(_anchor));
            var first = new CellAddress(active.Top, active.Left);
            var last = new CellAddress(active.Bottom, active.Right);
            // Rebase the active cell inside the retained rectangle when it is one of its corners.
            if ((_anchor.Row == first.Row || _anchor.Row == last.Row) &&
                (_anchor.Column == first.Column || _anchor.Column == last.Column))
            {
                var opposite = new CellAddress(_anchor.Row == first.Row ? last.Row : first.Row,
                    _anchor.Column == first.Column ? last.Column : first.Column);
                SetSelection(_anchor, opposite, GridSelectionAxis.Cells, remaining.Areas.Remove(active), scroll: false);
                return;
            }
        }
        SelectAreas(remaining, scroll: false);
    }

    private Point SelectionScrollPoint(Point point, CellSurface surface)
    {
        return _selectionDrag?.Axis switch
        {
            GridSelectionAxis.Rows => new Point(surface.ActualWidth / 2, point.Y),
            GridSelectionAxis.Columns => new Point(point.X, surface.ActualHeight / 2),
            _ => point
        };
    }

    private CellAddress NavigateData(CellAddress address, WorksheetAxis axis, int direction)
    {
        if (_calculation is not { } calculation || _sheet is not { } sheet)
            return axis == WorksheetAxis.Row ? MoveCell(address, direction, 0) : MoveCell(address, 0, direction);
        return axis == WorksheetAxis.Row
            ? calculation.NavigateDataEdge(sheet.Id, address, axis, direction, _rows, RowLimit)
            : calculation.NavigateDataEdge(sheet.Id, address, axis, direction, _columns, ColumnLimit);
    }

    private sealed record SelectionDrag(CellAddress Anchor, GridSelectionAxis Axis, WorksheetSelection? Source,
        ImmutableArray<CellRange> Additional, bool Subtract);
}
