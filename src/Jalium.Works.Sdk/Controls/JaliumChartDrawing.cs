using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

/// <summary>Draws shared chart geometry through a Jalium drawing context.</summary>
public sealed class JaliumChartDrawing(DrawingContext context, Func<WorksheetChartPaint, Brush> palette) : IWorksheetChartDrawing
{
    private static readonly Typeface TextFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface TitleFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private readonly Dictionary<ChartBrush, Brush> _paints = [];

    private Brush Paint(ChartBrush paint)
    {
        if (_paints.TryGetValue(paint, out var existing)) return existing;
        Brush selected = paint.CustomColor is { } custom ? UiState.Brush(custom) : palette(paint.Paint);
        if (paint.Alpha != 255 && selected is SolidColorBrush solid)
            selected = new SolidColorBrush(Color.FromArgb(paint.Alpha, solid.Color.R, solid.Color.G, solid.Color.B));
        return _paints[paint] = selected;
    }

    public void PushClip(ChartRect bounds) => context.PushClip(new RectangleGeometry(Rectangle(bounds)));
    public void PopClip() => context.Pop();
    public void DrawLine(ChartPen pen, ChartPoint first, ChartPoint last) => context.DrawLine(PenOf(pen)!, PointOf(first), PointOf(last));
    public void DrawRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds) =>
        DocumentDrawing.DrawRectangle(context, Paint(brush), PenOf(pen), Rectangle(bounds));
    public void DrawRoundedRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds, double radiusX, double radiusY) =>
        context.DrawRoundedRectangle(Paint(brush), PenOf(pen), Rectangle(bounds), radiusX, radiusY);
    public void DrawEllipse(ChartBrush brush, ChartPen? pen, ChartPoint center, double radiusX, double radiusY) =>
        DocumentDrawing.DrawEllipse(context, Paint(brush), PenOf(pen), PointOf(center), radiusX, radiusY);

    public void DrawPolygon(IList<ChartPoint> points, ChartBrush fill)
    {
        var geometry = new StreamGeometry();
        using (var drawer = geometry.Open())
        {
            drawer.BeginFigure(PointOf(points[0]), true, true);
            for (int index = 1; index < points.Count; index++) drawer.LineTo(PointOf(points[index]), true, false);
        }
        context.DrawGeometry(Paint(fill), null, geometry);
    }

    public void DrawText(string value, ChartRect bounds, double size, ChartBrush brush, bool bold, WorksheetChartTextAlignment alignment)
    {
        var text = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            bold ? TitleFace : TextFace, size, Paint(brush), 1)
        {
            MaxTextWidth = bounds.Width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis
        };
        double remaining = Math.Max(0, bounds.Width - text.Width);
        double offset = alignment == WorksheetChartTextAlignment.Center ? remaining / 2
            : alignment == WorksheetChartTextAlignment.Right ? remaining : 0;
        context.DrawText(text, new Point(bounds.Left + offset, bounds.Top + Math.Max(0, (bounds.Height - size * 1.2) / 2)));
    }

    private Pen? PenOf(ChartPen? pen) => pen is { } line ? new Pen(Paint(line.Brush), line.Thickness) : null;
    private static Point PointOf(ChartPoint point) => new(point.X, point.Y);
    private static Rect Rectangle(ChartRect bounds) => new(bounds.X, bounds.Y, bounds.Width, bounds.Height);
}
