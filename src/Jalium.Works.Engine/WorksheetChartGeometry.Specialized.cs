namespace Jalium.Works.Engine;

public sealed partial class WorksheetChartGeometry
{
    private static readonly ChartPen Spoke = new(Rule with { Alpha = 190 }, .9);

    private void DrawBubbles(IWorksheetChartDrawing context, WorksheetChart chart, ChartDatum?[][] rows,
        ChartBrush[] palette, ChartRect plot, double maxRadius, Func<double, double> projectX, Func<double, double> projectY)
    {
        if (maxRadius <= 0) return;
        var circles = new List<(ChartPoint Center, double Size, ChartBrush Color)>();
        for (int series = 0; series < rows.Length; series++)
        {
            var color = SeriesBrush(chart, palette, series);
            foreach (var datum in rows[series])
            {
                if (datum is not { X: { } x, Y: { } y, Size: { } size }) continue;
                double u = projectX(x), v = projectY(y);
                if (!(u is >= 0 and <= 1 && v is >= 0 and <= 1)) continue;
                circles.Add((new(plot.Left + u * plot.Width, plot.Bottom - v * plot.Height), size.Value.Number, color));
            }
        }
        if (circles.Count == 0) return;

        // One scale across series. Smaller symbols must remain visible at coincident coordinates.
        double maximum = circles.Max(item => Math.Abs(item.Size));
        foreach (var (center, size, color) in circles.OrderByDescending(item => Math.Abs(item.Size)))
        {
            double ratio = Math.Abs(size) / maximum;
            double radius = maxRadius * (chart.Bubble?.SizeIsWidth == true ? ratio : Math.Sqrt(ratio));
            if (!double.IsFinite(radius) || radius <= 0) continue;
            var fill = color with { Alpha = size < 0 ? (byte)0 : (byte)126 };
            context.DrawEllipse(fill, new ChartPen(color, size < 0 ? 1.9 : 1.2), center, radius, radius);
        }
    }

    private bool DrawRadar(IWorksheetChartDrawing context, WorksheetChartProjection projection,
        ChartDatum?[][] rows, ChartBrush[] palette, ChartRect bounds)
    {
        var chart = projection.Chart;
        var options = chart.Formatting;
        var categories = options?.CategoryAxis;
        var values = options?.ValueAxis;
        var indices = VisibleIndices(rows);
        int count = indices.Length;
        if (count < 3) return false;
        var sample = rows.SelectMany(row => row.OfType<ChartDatum>()).Where(item => item.Y is { } y &&
            (values?.LogarithmicBase is null || y > 0)).Select(item => item.Y!.Value).ToArray();
        if (sample.Length == 0) return false;
        if (values?.Minimum is null && values?.Maximum is null && sample.All(value => value == 0))
            values = (values ?? new()) with { Minimum = 0, Maximum = 1 };
        var axis = ChartNumericAxis.Create(sample, values, includeZero: true, decimalTicks: true);
        bool showNames = categories?.ShowTickLabels != false && bounds is { Width: >= 160, Height: >= 108 };
        double gutter = showNames ? Math.Min(72, bounds.Width * .20) : 6;
        double radius = Math.Min(bounds.Width / 2 - gutter, bounds.Height / 2 - (showNames ? 20 : 5));
        if (radius < 6) return false;
        var center = new ChartPoint(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        double angleStep = (categories?.Reversed == true ? -Math.Tau : Math.Tau) / count;
        var directions = Enumerable.Range(0, count).Select(i => new ChartPoint(Math.Sin(angleStep * i), -Math.Cos(angleStep * i))).ToArray();
        int spokeStride = Math.Max(1, (int)Math.Ceiling(count / 96d));
        var grid = new ChartPen(Rule, 1);
        if (categories?.MajorGridlines != false)
            for (int i = 0; i < count; i += spokeStride)
                context.DrawLine(Spoke, center, At(i, radius));
        foreach (var tick in axis.MinorTicks) Ring(tick.Position, new(Rule with { Alpha = 105 }, .65));
        if (values?.MajorGridlines != false)
            foreach (var tick in axis.MajorTicks)
                Ring(tick.Position, tick.Value == 0 ? new(Muted with { Alpha = 165 }, 1.15) : grid);

        var paths = new ChartPoint?[rows.Length][];
        for (int s = 0; s < rows.Length; s++)
        {
            var path = paths[s] = new ChartPoint?[count];
            for (int i = 0; i < count; i++)
            {
                if (indices[i] >= rows[s].Length || rows[s][indices[i]]?.Y is not { } y) continue;
                double fraction = axis.Project(y);
                if (double.IsFinite(fraction)) path[i] = At(i, radius * Math.Clamp(fraction, 0, 1));
            }
            // Missing observations break the contour. A filled shape would imply values across the gap.
            if (chart.RadarStyle == WorksheetRadarStyle.Filled && path.All(p => p.HasValue))
                Figure(context, path.Select(p => p!.Value).ToArray(), SeriesBrush(chart, palette, s) with { Alpha = 76 });
        }

        for (int s = 0; s < paths.Length; s++)
        {
            var path = paths[s];
            var color = SeriesBrush(chart, palette, s);
            var pen = new ChartPen(color, 1.85);
            bool labels = ShouldLabel(options?.DataLabels, count, rows.Length);
            for (int i = 0; i < count; i++)
            {
                if (path[i] is not { } point) continue;
                var next = path[(i + 1) % count];
                if (next is { } end) context.DrawLine(pen, point, end);
                if (chart.RadarStyle == WorksheetRadarStyle.Marker || next is null && path[(i + count - 1) % count] is null)
                    context.DrawEllipse(color, null, point, 3.2, 3.2);
                if (labels)
                {
                    string value = LabelText(options!.DataLabels, rows[s][indices[i]]!, projection.DateSystem, projection.Series[s].Values.FormatCode);
                    double y = point.Y + (directions[i].Y < 0 ? 3 : -16);
                    Text(context, value, new(point.X - 26, y, 52, 14), 9, Ink, alignment: WorksheetChartTextAlignment.Center);
                }
            }
        }

        if (values?.ShowTickLabels != false && radius >= 35)
        {
            double last = double.NegativeInfinity;
            foreach (var tick in axis.MajorTicks.OrderByDescending(t => t.Position))
            {
                double y = center.Y - tick.Position * radius;
                if (y - last < 14) continue;
                last = y;
                string value = FormatAxisValue(tick.Value, values, projection.Series[0].Values, projection.DateSystem, false);
                Text(context, value, new(center.X - 52, y - 7, 43, 14), 9, Muted, alignment: WorksheetChartTextAlignment.Right);
            }
        }
        if (showNames)
        {
            int stride = Math.Max(1, (int)Math.Ceiling(count / Math.Max(3, Math.Tau * radius / 42)));
            for (int i = 0; i < count; i += stride)
            {
                if (i > 0 && count - i < stride * .6) break;
                int index = indices[i];
                var label = rows.First(row => index < row.Length && row[index] is not null)[index]!.Label;
                var anchor = At(i, radius + 10);
                double dx = directions[i].X;
                var align = Math.Abs(dx) < .2 ? WorksheetChartTextAlignment.Center :
                    dx > 0 ? WorksheetChartTextAlignment.Left : WorksheetChartTextAlignment.Right;
                double width = align == WorksheetChartTextAlignment.Center ? 2 * gutter : gutter - 10;
                double x = anchor.X - (align == WorksheetChartTextAlignment.Center ? gutter : dx < 0 ? width : 0);
                Text(context, label, new(x, anchor.Y - 8, width, 16), 10, Ink, alignment: align);
            }
        }
        return true;

        ChartPoint At(int index, double distance) =>
            new(center.X + distance * directions[index].X, center.Y + distance * directions[index].Y);

        void Ring(double fraction, ChartPen pen)
        {
            if (!(fraction is > 0 and <= 1)) return;
            double distance = radius * fraction;
            var previous = At(0, distance);
            for (int i = spokeStride; i < count; i += spokeStride)
            {
                var next = At(i, distance);
                context.DrawLine(pen, previous, next);
                previous = next;
            }
            context.DrawLine(pen, previous, At(0, distance));
        }
    }
}
