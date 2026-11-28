using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

internal readonly record struct CellRangeDrag(CellRange Source, CellRange Destination, bool Fill, bool Copy);

public partial class CellGrid
{
    private FrameworkElement? _fillHandle, _rangePreview, _cutOutline;
    private RangeGesture? _rangeGesture;
    private CellRange? _dragTarget, _cutRange;
    private Rect _handleHitArea = Rect.Empty;

    internal event Action<CellRangeDrag>? RangeDragCompleted;

    internal void ShowCutRange(CellRange? range)
    {
        _cutRange = range;
        RefreshRangeAdorners();
    }

    private void BindRangeAdorners()
    {
        _fillHandle = GetTemplateChild("PART_FillHandle") as FrameworkElement;
        _rangePreview = GetTemplateChild("PART_RangePreview") as FrameworkElement;
        _cutOutline = GetTemplateChild("PART_CutOutline") as FrameworkElement;
    }

    private bool StartRangeGesture(Point point, CellAddress address, bool shift)
    {
        if (shift || HasMultipleAreas || _readOnly || _sheet is null || RangeDragCompleted is null || _selection.Count > 20_000) return false;
        bool fill = _handleHitArea.Contains(point);
        if (!fill && !OnSelectionBorder(point)) return false;
        if (!CaptureMouse()) return false;
        var cell = new CellAddress(Math.Clamp(address.Row, _selection.Top, _selection.Bottom), Math.Clamp(address.Column, _selection.Left, _selection.Right));
        _rangeGesture = new(_selection, cell, point, fill);
        return true;
    }

    private bool MoveRangeGesture(Point point)
    {
        if (_rangeGesture is not { } gesture || !IsMouseCaptured)
        {
            if (!_dragging && _surface is { } surface && !_readOnly && RangeDragCompleted is not null)
                surface.Cursor = _handleHitArea.Contains(point) ? Cursors.Cross : OnSelectionBorder(point) ? Cursors.SizeAll : null;
            return false;
        }
        ScrollForDrag(point);
        var hit = AddressAt(point);
        double dx = point.X - gesture.Start.X, dy = point.Y - gesture.Start.Y;
        CellRange? destination = null;
        if (Math.Abs(dx) >= 4 || Math.Abs(dy) >= 4)
        {
            if (gesture.Fill) destination = FillTarget(gesture.Source, hit, Math.Abs(dy) >= Math.Abs(dx));
            else destination = MoveTarget(gesture, hit);
        }
        _dragTarget = destination is { Count: <= 20_000 } area && area != gesture.Source ? area : null;
        RefreshRangeAdorners();
        return true;
    }

    private bool FinishRangeGesture(bool copy)
    {
        if (_rangeGesture is not { } gesture) return false;
        var target = _dragTarget;
        CancelRangeGesture();
        if (target is { } area) RangeDragCompleted?.Invoke(new(gesture.Source, area, gesture.Fill, copy));
        return true;
    }

    private void CancelRangeGesture()
    {
        if (_rangeGesture is null) return;
        _rangeGesture = null;
        _dragTarget = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        RefreshRangeAdorners();
    }

    private bool OnSelectionBorder(Point point)
    {
        if (_rangePreview is null || HasMultipleAreas || _selection.Count > 20_000 || point.X < RowHeaderWidth || point.Y < HeaderHeight) return false;
        var bounds = VisibleBounds(_selection, VisibleRowsIncludingPartial, VisibleColumnsIncludingPartial);
        if (bounds.IsEmpty || point.X < bounds.Left - 3 || point.X > bounds.Right + 3 ||
            point.Y < bounds.Top - 3 || point.Y > bounds.Bottom + 3) return false;
        return Math.Abs(point.X - bounds.Left) <= 3 || Math.Abs(point.X - bounds.Right) <= 3 ||
            Math.Abs(point.Y - bounds.Top) <= 3 || Math.Abs(point.Y - bounds.Bottom) <= 3;
    }

    private CellRange? MoveTarget(RangeGesture gesture, CellAddress pointer)
    {
        var source = gesture.Source;
        int row = Math.Clamp(source.Top + pointer.Row - gesture.Grab.Row, 0, RowLimit - 1 - (source.Bottom - source.Top));
        int column = Math.Clamp(source.Left + pointer.Column - gesture.Grab.Column, 0, ColumnLimit - 1 - (source.Right - source.Left));
        var result = new CellRange(new(row, column), new(row + source.Bottom - source.Top, column + source.Right - source.Left));
        return result.Top == source.Top && result.Left == source.Left ? null : result;
    }

    private static CellRange? FillTarget(CellRange source, CellAddress pointer, bool preferRows)
    {
        bool outsideRows = pointer.Row < source.Top || pointer.Row > source.Bottom;
        bool outsideColumns = pointer.Column < source.Left || pointer.Column > source.Right;
        if (outsideRows && (!outsideColumns || preferRows))
            return new(new(Math.Min(source.Top, pointer.Row), source.Left), new(Math.Max(source.Bottom, pointer.Row), source.Right));
        if (outsideColumns)
            return new(new(source.Top, Math.Min(source.Left, pointer.Column)), new(source.Bottom, Math.Max(source.Right, pointer.Column)));
        return null;
    }

    private void ScrollForDrag(Point point)
    {
        if (_surface is not { } surface) return;
        int rows = point.Y >= surface.ActualHeight ? 1 : point.Y < HeaderHeight ? -1 : 0;
        int columns = point.X >= surface.ActualWidth ? 1 : point.X < RowHeaderWidth ? -1 : 0;
        if (rows != 0 || columns != 0) MoveViewport(_firstRow + rows, _firstColumn + columns);
    }

    private void RefreshRangeAdorners()
    {
        _handleHitArea = Rect.Empty;
        if (_fillHandle is { } handle)
        {
            handle.Visibility = Visibility.Collapsed;
            if (!_editing && !HasMultipleAreas && !_readOnly && _sheet is not null && _rangeGesture is null && RangeDragCompleted is not null &&
                _surface is { } surface && _selection.Count <= 20_000 && _visibleRowCount > 0 && _visibleColumnCount > 0)
            {
                int row = _rows.CountBefore(_selection.Bottom + 1) - 1, column = _columns.CountBefore(_selection.Right + 1) - 1;
                var corner = BoundsFor(new(RowForRank(row), ColumnForRank(column)));
                if (!corner.IsEmpty && row >= 0 && column >= 0 && corner.Left >= RowHeaderWidth && corner.Top >= HeaderHeight &&
                    corner.Right <= surface.ActualWidth && corner.Bottom <= surface.ActualHeight)
                {
                    double width = handle.Width, height = handle.Height;
                    if (double.IsFinite(width) && double.IsFinite(height) && width > 0 && height > 0)
                    {
                        double left = corner.Right - width / 2, top = corner.Bottom - height / 2;
                        Canvas.SetLeft(handle, left);
                        Canvas.SetTop(handle, top);
                        handle.Visibility = Visibility.Visible;
                        _handleHitArea = new(left - 2, top - 2, width + 4, height + 4);
                    }
                }
            }
        }
        Place(_rangePreview, _dragTarget);
        Place(_cutOutline, _cutRange);

        void Place(FrameworkElement? part, CellRange? range)
        {
            if (part is null) return;
            var bounds = range is { } area ? VisibleBounds(area, VisibleRowsIncludingPartial, VisibleColumnsIncludingPartial) : Rect.Empty;
            part.Visibility = bounds.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
            if (bounds.IsEmpty) return;
            Canvas.SetLeft(part, bounds.Left);
            Canvas.SetTop(part, bounds.Top);
            part.Width = bounds.Width;
            part.Height = bounds.Height;
        }
    }

    private readonly record struct RangeGesture(CellRange Source, CellAddress Grab, Point Start, bool Fill);
}
