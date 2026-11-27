using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

/// <summary>Draws note affordances over the visible worksheet cells.</summary>
public sealed class WorksheetNoteMarkers : FrameworkElement
{
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush),
        typeof(WorksheetNoteMarkers), new FrameworkPropertyMetadata(UiState.Brush("#965142"), FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Fill
    {
        get => (Brush)GetValue(FillProperty)!;
        set => SetValue(FillProperty, value);
    }

    internal CellGrid? Grid { get; set; }

    protected override void OnRender(DrawingContext context)
    {
        if (Grid is not { Sheet: { } sheet } grid || sheet.Notes.IsEmpty || grid.ContentViewport is { IsEmpty: true })
            return;
        var viewport = grid.ContentViewport;
        int rows = grid.VisibleRowsIncludingPartial, columns = grid.RealizedColumns;
        context.PushClip(new RectangleGeometry(viewport));
        for (int row = 0; row < rows; row++)
        for (int column = 0; column < columns; column++)
        {
            var address = new CellAddress(grid.RowAtSlot(row), grid.ColumnAtSlot(column));
            if (!sheet.Notes.ContainsKey(address)) continue;
            var bounds = grid.BoundsFor(address);
            double size = Math.Min(Math.Clamp(8 * grid.Zoom, 5, 12), bounds.Height * .5);
            if (bounds.IsEmpty || size < 3) continue;
            double right = bounds.Right - 1, top = bounds.Top + 1;
            var marker = new StreamGeometry();
            using (var path = marker.Open())
            {
                path.BeginFigure(new Point(right - size, top), true, true);
                path.LineTo(new Point(right, top), true, false);
                path.LineTo(new Point(right, top + size), true, false);
            }
            context.DrawGeometry(Fill, null, marker);
        }
        context.Pop();
    }
}
