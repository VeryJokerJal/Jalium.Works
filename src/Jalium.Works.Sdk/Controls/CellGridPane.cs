using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

public partial class CellGrid
{
    public static readonly DependencyProperty ShowVerticalScrollBarProperty = DependencyProperty.Register(
        nameof(ShowVerticalScrollBar), typeof(bool), typeof(CellGrid), new PropertyMetadata(true));
    public static readonly DependencyProperty ShowHorizontalScrollBarProperty = DependencyProperty.Register(
        nameof(ShowHorizontalScrollBar), typeof(bool), typeof(CellGrid), new PropertyMetadata(true));

    private bool _showRowHeadings = true, _showColumnHeadings = true;

    public bool ShowVerticalScrollBar
    {
        get => GetValue(ShowVerticalScrollBarProperty) is true;
        set => SetValue(ShowVerticalScrollBarProperty, value);
    }

    public bool ShowHorizontalScrollBar
    {
        get => GetValue(ShowHorizontalScrollBarProperty) is true;
        set => SetValue(ShowHorizontalScrollBarProperty, value);
    }

    internal void SetPaneHeadings(bool showRows, bool showColumns)
    {
        if (_showRowHeadings == showRows && _showColumnHeadings == showColumns) return;
        _showRowHeadings = showRows;
        _showColumnHeadings = showColumns;
        RefreshViewport();
        _automation?.InvalidatePeer();
    }

    internal CellAddress ViewportOrigin => new(RowForRank(_firstRow), ColumnForRank(_firstColumn));

    internal void SetViewportOrigin(CellAddress origin)
    {
        int row = _rows.CountBefore(origin.Row), column = _columns.CountBefore(origin.Column);
        if (_firstRow != row || _firstColumn != column) MoveViewport(row, column);
    }

    internal CellAddress ViewportCellAt(Point point) => AddressAt(point);
}
