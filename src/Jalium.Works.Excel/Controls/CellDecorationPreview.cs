using System.Numerics;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Excel;

public sealed record CellDecorationSample(CellStyle Style, ExcelBorderPlacement Placement, WorksheetCellBorder? Border,
    WorkbookCellPalette Palette, int Rows, int Columns, WorksheetCellBorder? InsideHorizontal = null,
    WorksheetCellBorder? InsideVertical = null);

public sealed class CellDecorationPreview : Control
{
    static CellDecorationPreview() => DefaultStyleKeyProperty.OverrideMetadata(typeof(CellDecorationPreview),
        new FrameworkPropertyMetadata(typeof(CellDecorationPreview)));

    public static readonly DependencyProperty SampleProperty = DependencyProperty.Register(nameof(Sample), typeof(CellDecorationSample),
        typeof(CellDecorationPreview), new PropertyMetadata(null));

    public CellDecorationSample? Sample
    {
        get => (CellDecorationSample?)GetValue(SampleProperty);
        set => SetValue(SampleProperty, value);
    }
}

public sealed class CellDecorationSurface : FrameworkElement
{
    public static readonly DependencyProperty SampleProperty = DependencyProperty.Register(nameof(Sample), typeof(CellDecorationSample),
        typeof(CellDecorationSurface), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty PaperProperty = DependencyProperty.Register(nameof(Paper), typeof(Brush), typeof(CellDecorationSurface),
        new FrameworkPropertyMetadata(UiState.Brush("#FFFFFF"), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty GridLineProperty = DependencyProperty.Register(nameof(GridLine), typeof(Brush), typeof(CellDecorationSurface),
        new FrameworkPropertyMetadata(UiState.Brush("#C5D6CB"), FrameworkPropertyMetadataOptions.AffectsRender));

    public CellDecorationSample? Sample { get => (CellDecorationSample?)GetValue(SampleProperty); set => SetValue(SampleProperty, value); }
    public Brush Paper { get => (Brush)GetValue(PaperProperty)!; set => SetValue(PaperProperty, value); }
    public Brush GridLine { get => (Brush)GetValue(GridLineProperty)!; set => SetValue(GridLineProperty, value); }

    protected override void OnRender(DrawingContext context)
    {
        if (Sample is not { } sample || ActualWidth < 10 || ActualHeight < 10) return;
        float right = (float)ActualWidth - 2, bottom = (float)ActualHeight - 2;
        var area = new FixedPageRect(2, 2, right, bottom);
        int rows = Math.Clamp(sample.Rows, 1, 2), columns = Math.Clamp(sample.Columns, 1, 2);
        float width = area.Width / columns, height = area.Height / rows;
        var borders = sample.Style.Borders;
        var guide = new Pen(GridLine, .8);
        WorksheetCellDecorationDrawing.DrawLine draw = (start, end, color, weight) =>
            context.DrawLine(new Pen(UiState.Brush(color), weight), new Point(start.X, start.Y), new Point(end.X, end.Y));
        var usedColors = new Dictionary<string, Brush>(StringComparer.Ordinal);
        WorksheetCellDecorationDrawing.FillRectangle fill = (bounds, color) =>
        {
            if (!usedColors.TryGetValue(color, out var brush)) usedColors[color] = brush = UiState.Brush(color);
            context.DrawRectangle(brush, null, new Rect(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
        };
        context.DrawRectangle(Paper, null, new Rect(area.Left, area.Top, area.Width, area.Height));
        for (int row = 0; row < rows; row++)
        for (int col = 0; col < columns; col++)
        {
            var bounds = FixedPageRect.Create(area.Left + col * width, area.Top + row * height, width, height);
            WorksheetCellDecorationDrawing.Fill(sample.Style, bounds, sample.Palette, 1.65f, fill);
            Edge(ExcelBorderPlacement.DiagonalDown, borders?.DiagonalDown == true ? borders.Diagonal : null,
                new(bounds.Left, bounds.Top), new(bounds.Right, bounds.Bottom), showGuide: false);
            Edge(ExcelBorderPlacement.DiagonalUp, borders?.DiagonalUp == true ? borders.Diagonal : null,
                new(bounds.Left, bounds.Bottom), new(bounds.Right, bounds.Top), showGuide: false);
        }
        Edge(ExcelBorderPlacement.Top, borders?.Top, new(area.Left, area.Top), new(right, area.Top));
        Edge(ExcelBorderPlacement.Bottom, borders?.Bottom, new(area.Left, bottom), new(right, bottom));
        Edge(ExcelBorderPlacement.Left, borders?.Left, new(area.Left, area.Top), new(area.Left, bottom));
        Edge(ExcelBorderPlacement.Right, borders?.Right, new(right, area.Top), new(right, bottom));
        if (rows > 1)
            Edge(ExcelBorderPlacement.InsideHorizontal, sample.InsideHorizontal, new(area.Left, area.MidY), new(right, area.MidY));
        if (columns > 1)
            Edge(ExcelBorderPlacement.InsideVertical, sample.InsideVertical, new(area.MidX, area.Top), new(area.MidX, bottom));

        void Edge(ExcelBorderPlacement side, WorksheetCellBorder? prior, Vector2 start, Vector2 end, bool showGuide = true)
        {
            var edge = (sample.Placement & side) != 0 ? sample.Border : prior;
            if (edge is not null)
                WorksheetCellDecorationDrawing.Stroke(edge.Line, start, end, sample.Palette.Resolve(edge.Color), 1.5f, .7f, draw);
            else if (showGuide) context.DrawLine(guide, new Point(start.X, start.Y), new Point(end.X, end.Y));
        }
    }
}
