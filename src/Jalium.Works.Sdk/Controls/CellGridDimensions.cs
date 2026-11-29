using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk.UI;

internal readonly record struct GridDimensionChange(WorksheetAxis Axis, WorksheetSelection Selection, double? Pixels);

[TemplatePart(Name = "PART_DimensionGuide", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_DimensionReadout", Type = typeof(ContentControl))]
public partial class CellGrid
{
    private const double HeaderGripRadius = 4;
    private FrameworkElement? _dimensionGuide;
    private ContentControl? _dimensionReadout;
    private DimensionDrag? _dimensionDrag;

    internal event Action<GridDimensionChange>? DimensionChanged;

    private void BindDimensionParts()
    {
        _dimensionGuide = GetTemplateChild("PART_DimensionGuide") as FrameworkElement;
        _dimensionReadout = GetTemplateChild("PART_DimensionReadout") as ContentControl;
    }

    private HeaderEdge? DimensionAt(Point point)
    {
        if (_surface is not { } surface || DimensionChanged is null || _readOnly || _columnStops is not null ||
            _sheet is null || _sheet.Protection is { AllowFormatting: false } || _visibleRowCount == 0 || _visibleColumnCount == 0 ||
            point.X < 0 || point.Y < 0 || point.X >= surface.ActualWidth || point.Y >= surface.ActualHeight)
            return null;

        bool row = point.X < RowHeaderWidth && point.Y >= HeaderHeight;
        bool column = point.Y < HeaderHeight && point.X >= RowHeaderWidth;
        if (!row && !column) return null;
        var address = AddressAt(point);
        int slot = row ? AxisSlot(_rows.CountBefore(address.Row), FrozenRows, _firstRow)
            : AxisSlot(_columns.CountBefore(address.Column), FrozenColumns, _firstColumn);
        if (slot < 0) return null;

        double coordinate = row ? point.Y : point.X;
        double start = row ? RowTopAtSlot(slot) : ColumnLeftAtSlot(slot);
        double length = row ? RowHeightAtSlot(slot) : ColumnWidthAtSlot(slot);
        double leading = Math.Abs(coordinate - start);
        double trailing = Math.Abs(coordinate - start - length);
        if (slot > 0 && leading <= HeaderGripRadius && leading < trailing)
        {
            slot--;
            start = row ? RowTopAtSlot(slot) : ColumnLeftAtSlot(slot);
            length = row ? RowHeightAtSlot(slot) : ColumnWidthAtSlot(slot);
        }
        else if (trailing > HeaderGripRadius) return null;

        int index = row ? RowAtSlot(slot) : ColumnAtSlot(slot);
        return new(row ? WorksheetAxis.Row : WorksheetAxis.Column, index, start, length);
    }

    protected override void OnQueryCursor(QueryCursorEventArgs e)
    {
        base.OnQueryCursor(e);
        if (e.Handled || _surface is not { } surface) return;
        if ((_dimensionDrag?.Edge ?? DimensionAt(e.GetPosition(surface))) is not { } edge) return;
        e.Cursor = edge.Axis == WorksheetAxis.Row ? Cursors.SizeNS : Cursors.SizeWE;
        e.Handled = true;
    }

    private bool StartDimensionResize(Point point, int clickCount)
    {
        if (DimensionAt(point) is not { } edge) return false;
        if (!CommitEditor()) return true;
        Focus();
        bool row = edge.Axis == WorksheetAxis.Row;
        var address = row ? new CellAddress(edge.Index, _anchor.Column) : new CellAddress(_anchor.Row, edge.Index);
        var headerAxis = row ? GridSelectionAxis.Rows : GridSelectionAxis.Columns;
        bool selected = row ? _selectionSet.HasSelectedRow(edge.Index) : _selectionSet.HasSelectedColumn(edge.Index);
        // Restored and name-box selections can span the whole axis without the header gesture flag.
        bool wholeAxis = _selectionAxis == headerAxis ||
            _selectionSet.CellCount < (long)RowLimit * ColumnLimit && _selectionSet.Areas.All(area =>
                row ? area.Left == 0 && area.Right == ColumnLimit - 1 : area.Top == 0 && area.Bottom == RowLimit - 1);
        var selection = wholeAxis && selected ? _selectionSet
            : WorksheetSelection.Single(new CellRange(address, address));
        if (clickCount == 2)
        {
            DimensionChanged?.Invoke(new(edge.Axis, selection, null));
            return true;
        }
        if (clickCount == 1 && CaptureMouse())
        {
            double unit = row ? WorksheetGridLayout.PointsPerPixel : 1d / DocumentOutput.WorksheetDigitWidth(_calculation);
            _dimensionDrag = new(edge, selection, row ? point.Y : point.X, unit, row ? 409 : 256);
        }
        return true;
    }

    private void MoveDimensionResize(Point point)
    {
        if (_dimensionDrag is not { } drag || _surface is not { } surface) return;
        drag.Update(point, _zoom);
        if (!drag.HasMoved) return;
        bool row = drag.Edge.Axis == WorksheetAxis.Row;
        double boundary = drag.Edge.Start + drag.Pixels * _zoom;
        if (_dimensionGuide is { } guide)
        {
            guide.Width = row ? surface.ActualWidth : 2;
            guide.Height = row ? 2 : surface.ActualHeight;
            Canvas.SetLeft(guide, row ? 0 : boundary - 1);
            Canvas.SetTop(guide, row ? boundary - 1 : 0);
            guide.Visibility = Visibility.Visible;
        }
        if (_dimensionReadout is { } readout)
        {
            readout.Content = row ? $"{drag.Pixels * WorksheetGridLayout.PointsPerPixel:0.##} 磅" : $"{drag.Pixels:0} 像素";
            Canvas.SetLeft(readout, Math.Clamp(row ? RowHeaderWidth + 8 : boundary + 8, 4, Math.Max(4, surface.ActualWidth - 100)));
            Canvas.SetTop(readout, Math.Clamp(row ? boundary + 8 : HeaderHeight + 8, 4, Math.Max(4, surface.ActualHeight - 37)));
            readout.Visibility = Visibility.Visible;
        }
    }

    private bool FinishDimensionResize(Point point)
    {
        if (_dimensionDrag is not { } drag) return false;
        drag.Update(point, _zoom);
        CancelDimensionResize();
        if (drag.HasMoved && Math.Abs(drag.Pixels - drag.Edge.Length / _zoom) >= 1)
            DimensionChanged?.Invoke(new(drag.Edge.Axis, drag.Selection, drag.Pixels));
        return true;
    }

    private bool CancelDimensionResize()
    {
        if (_dimensionDrag is null) return false;
        _dimensionDrag = null;
        if (_dimensionGuide is { } guide) guide.Visibility = Visibility.Collapsed;
        if (_dimensionReadout is { } readout) readout.Visibility = Visibility.Collapsed;
        if (IsMouseCaptured) ReleaseMouseCapture();
        return true;
    }

    private readonly record struct HeaderEdge(WorksheetAxis Axis, int Index, double Start, double Length);

    private sealed class DimensionDrag(HeaderEdge edge, WorksheetSelection selection, double origin, double unitsPerPixel, int maximum)
    {
        internal HeaderEdge Edge { get; } = edge;
        internal WorksheetSelection Selection { get; } = selection;
        internal double Pixels { get; private set; }
        internal bool HasMoved { get; private set; }

        internal void Update(Point point, double zoom)
        {
            double delta = (Edge.Axis == WorksheetAxis.Row ? point.Y : point.X) - origin;
            HasMoved |= Math.Abs(delta) >= 2;
            Pixels = Math.Clamp(Math.Round((Edge.Length + delta) / zoom), 1 / unitsPerPixel, maximum / unitsPerPixel);
        }
    }
}
