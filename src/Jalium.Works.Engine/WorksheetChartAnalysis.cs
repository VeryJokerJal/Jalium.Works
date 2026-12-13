namespace Jalium.Works.Engine;

public sealed partial class WorksheetChartGeometry
{
    private sealed record SeriesAnalysis(WorksheetChartErrorBars? ErrorBars, double Deviation, ChartLinearFit? Trend,
        double[] Extents)
    {
        internal static readonly SeriesAnalysis Empty = new(null, 0, null, []);
    }

    private sealed record ChartLinearFit(double MinimumX, double MaximumX, double XScale, double YScale,
        double AverageX, double AverageY, double Slope)
    {
        internal double Predict(double x) => (AverageY + Slope * (x / XScale - AverageX)) * YScale;
    }

    private static SeriesAnalysis[] AnalyzeSeries(WorksheetChart chart, ChartDatum?[][] rows, int[] visible, bool numeric)
    {
        var result = new SeriesAnalysis[rows.Length];
        for (int series = 0; series < rows.Length; series++)
        {
            var style = chart.Series[series].Formatting;
            if (style?.ErrorBars is null && style?.LinearTrend is null)
            {
                result[series] = SeriesAnalysis.Empty;
                continue;
            }
            var pairs = new List<(double X, double Y)>(visible.Length);
            var segments = new List<WorksheetChartStackPoint?>(visible.Length);
            for (int slot = 0; slot < visible.Length; slot++)
            {
                int index = visible[slot];
                if (index >= rows[series].Length || rows[series][index] is not { X: { } x, Y: { } y } ||
                    !double.IsFinite(x) || !double.IsFinite(y) ||
                    (numeric && chart.Formatting?.CategoryAxis?.LogarithmicBase is not null && x <= 0) ||
                    (chart.ValueAxisFor(series)?.LogarithmicBase is not null && y <= 0)) continue;
                pairs.Add((numeric ? x : slot, y));
                segments.Add(rows[series][index]!.Stack);
            }
            double deviation = style.ErrorBars?.Kind == WorksheetChartErrorKind.StandardDeviation ? StdDev(pairs) : 0;
            var extents = new List<double>(pairs.Count * 2);
            if (style.ErrorBars is { } error)
            {
                for (int i = 0; i < pairs.Count; i++)
                {
                    double y = segments[i]?.End ?? pairs[i].Y;
                    double size = ErrorSize(error, pairs[i].Y, deviation, segments[i]);
                    if (error.Direction != WorksheetChartErrorDirection.Plus) extents.Add(Saturated(y - size));
                    if (error.Direction != WorksheetChartErrorDirection.Minus) extents.Add(Saturated(y + size));
                }
            }
            result[series] = new(style.ErrorBars, deviation, style.LinearTrend is not null ? Fit(pairs) : null, [.. extents]);
        }
        return result;
    }

    private static ChartLinearFit? Fit(List<(double X, double Y)> pairs)
    {
        if (pairs.Count < 2) return null;
        double xScale = pairs.Max(item => Math.Abs(item.X));
        double yScale = pairs.Max(item => Math.Abs(item.Y));
        if (xScale == 0) return null;
        if (yScale == 0) yScale = 1;
        double meanX = 0, meanY = 0, xx = 0, xy = 0;
        int index = 0;
        foreach (var pair in pairs)
        {
            double x = pair.X / xScale, y = pair.Y / yScale;
            index++;
            double deltaX = x - meanX;
            meanX += deltaX / index;
            meanY += (y - meanY) / index;
            xx += deltaX * (x - meanX);
            xy += deltaX * (y - meanY);
        }
        return xx <= 0 || !double.IsFinite(xy / xx) ? null :
            new(pairs.Min(item => item.X), pairs.Max(item => item.X), xScale, yScale, meanX, meanY, xy / xx);
    }

    private static double StdDev(List<(double X, double Y)> pairs)
    {
        if (pairs.Count < 2) return 0;
        double scale = pairs.Max(item => Math.Abs(item.Y));
        if (scale == 0) return 0;
        double mean = 0, sum = 0;
        int count = 0;
        foreach (var (_, y) in pairs)
        {
            double value = y / scale;
            double change = value - mean;
            mean += change / ++count;
            sum += change * (value - mean);
        }
        return Saturated(Math.Sqrt(Math.Max(0, sum / (count - 1))) * scale);
    }

    private static double ErrorSize(WorksheetChartErrorBars errors, double value, double deviation, WorksheetChartStackPoint? stack)
    {
        if (errors.Kind == WorksheetChartErrorKind.Percentage)
        {
            double width = stack?.Distance(Math.Abs(value)) ?? Math.Abs(value);
            return Saturated(width * (errors.Amount / 100));
        }
        double size = errors.Kind == WorksheetChartErrorKind.StandardDeviation ? Saturated(deviation * errors.Amount) : errors.Amount;
        return stack?.Distance(size) ?? size;
    }

    private static double Saturated(double value) => Math.Clamp(value, -double.MaxValue, double.MaxValue);

    private static void DrawErrorBar(IWorksheetChartDrawing drawing, SeriesAnalysis series, ChartBrush color, double value,
        ChartPoint endpoint, bool bar, ChartRect plot, Func<double, double> project, double baseline, WorksheetChartStackPoint? stack)
    {
        if (series.ErrorBars is not { } errors) return;
        double size = ErrorSize(errors, value, series.Deviation, stack);
        value = stack?.End ?? value;
        if (size <= 0) return;
        double low = errors.Direction == WorksheetChartErrorDirection.Plus ? value : Saturated(value - size);
        double high = errors.Direction == WorksheetChartErrorDirection.Minus ? value : Saturated(value + size);
        double first = project(low), last = project(high);
        bool clippedAtLogFloor = double.IsNaN(first) && low <= 0;
        if (clippedAtLogFloor) first = baseline;
        if (!double.IsFinite(first) || !double.IsFinite(last)) return;
        var pen = new ChartPen(color, 1.3);
        var start = At(first);
        var end = At(last);
        drawing.DrawLine(pen, start, end);
        if (errors.EndCaps)
        {
            if (low != value && !clippedAtLogFloor) Cap(start);
            if (high != value) Cap(end);
        }

        ChartPoint At(double number) => bar ? new(plot.Left + number * plot.Width, endpoint.Y)
            : new(endpoint.X, plot.Bottom - number * plot.Height);

        void Cap(ChartPoint point)
        {
            var direction = bar ? new ChartPoint(0, 4) : new ChartPoint(4, 0);
            drawing.DrawLine(pen, new(point.X - direction.X, point.Y - direction.Y), new(point.X + direction.X, point.Y + direction.Y));
        }
    }

    private static void DrawTrend(IWorksheetChartDrawing drawing, SeriesAnalysis series, ChartBrush color, bool bar,
        bool numeric, ChartRect plot, Func<double, double> projectX, Func<double, double> projectY, Func<double, double> category)
    {
        if (series.Trend is not { } trend) return;
        var pen = new ChartPen(color with { Alpha = 200 }, 1.65);
        for (int dash = 0; dash < 22; dash++)
        {
            var first = At(dash / 22d);
            var last = At((dash + .65) / 22d);
            if (first is { } start && last is { } end) drawing.DrawLine(pen, start, end);
        }

        ChartPoint? At(double fraction)
        {
            double x = trend.MinimumX * (1 - fraction) + trend.MaximumX * fraction;
            double sx = numeric ? projectX(x) : category(x);
            double sy = projectY(trend.Predict(x));
            if (!double.IsFinite(sx) || !double.IsFinite(sy)) return null;
            return bar ? new(plot.Left + sy * plot.Width, plot.Top + sx * plot.Height)
                : new(plot.Left + sx * plot.Width, plot.Bottom - sy * plot.Height);
        }
    }
}
