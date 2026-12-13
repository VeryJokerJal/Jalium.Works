namespace Jalium.Works.Engine;

/// <summary>Standard means clustered bars or columns, or independent lines and areas.</summary>
public enum WorksheetChartGrouping { Standard, Stacked, PercentStacked }

/// <summary>The original value and its two coordinates on the value axis, before axis projection or reversal.</summary>
public readonly record struct WorksheetChartStackPoint(double Value, double Start, double End)
{
    internal double Scale { get; init; }
    internal double Total { get; init; }
    internal double Distance(double amount) => Scale == 0 ? 0 : Math.Min(double.MaxValue, amount / Scale / Total);
}

internal static class WorksheetChartStacking
{
    internal static bool Valid(WorksheetChart chart)
    {
        if (!Enum.IsDefined(chart.Grouping) ||
            chart.Grouping != WorksheetChartGrouping.Standard && !chart.Kind.SupportsStacking()) return false;
        if (chart.Kind != WorksheetChartKind.Combo && chart.Grouping == WorksheetChartGrouping.Standard) return true;
        // OOXML writes one grouping per chart element, not one per series.
        Dictionary<(WorksheetChartKind, bool), WorksheetChartGrouping>? groups = null;
        for (int i = 0; i < chart.Series.Length; i++)
        {
            var series = chart.Series[i];
            var mode = series.Combo?.Grouping ?? chart.Grouping;
            if (series.Combo is { } combo)
            {
                if (!Enum.IsDefined(mode)) return false;
                groups ??= [];
                var key = (combo.Kind, combo.SecondaryAxis);
                if (groups.TryGetValue(key, out var other) && mode != other) return false;
                groups[key] = mode;
            }
            if (mode != WorksheetChartGrouping.Standard && (chart.ValueAxisFor(i)?.LogarithmicBase is not null ||
                series.Formatting?.LinearTrend is not null)) return false;
        }
        return true;
    }

    private readonly record struct Contribution(int Series, int Slot, double Value);

    internal static WorksheetChartStackPoint?[][] Calculate(WorksheetChartProjection view)
    {
        var chart = view.Chart;
        var result = new WorksheetChartStackPoint?[view.Series.Length][];
        var single = new WorksheetComboSeries(chart.Kind) { Grouping = chart.Grouping };
        var groups = Enumerable.Range(0, view.Series.Length).GroupBy(i => chart.Series[i].Combo ?? single);
        foreach (var group in groups)
        {
            if (group.Key.Grouping == WorksheetChartGrouping.Standard) continue;
            int[] indices = [.. group];
            foreach (int i in indices) result[i] = new WorksheetChartStackPoint?[view.Series[i].Values.Points.Length];
            if (chart.DateAxis)
            {
                // Two bound ranges can start on different dates. Combine only points at the same X coordinate.
                var dates = new Dictionary<double, List<Contribution>>();
                foreach (int i in indices)
                for (int slot = 0; slot < result[i].Length; slot++)
                {
                    var series = view.Series[i];
                    if (ReadValue(view, series, slot) is not { } value) continue;
                    double date = series.Categories!.Points[slot].Value.Number;
                    if (!dates.TryGetValue(date, out var items)) dates[date] = items = [];
                    items.Add(new(i, slot, value));
                }
                foreach (var items in dates.Values) Accumulate(group.Key, items, result);
            }
            else
            {
                int count = indices.Max(i => result[i].Length);
                var items = new List<Contribution>(indices.Length);
                for (int slot = 0; slot < count; slot++)
                {
                    items.Clear();
                    foreach (int i in indices)
                        if (ReadValue(view, view.Series[i], slot) is { } value) items.Add(new(i, slot, value));
                    Accumulate(group.Key, items, result);
                }
            }
        }
        return result;
    }

    private static void Accumulate(WorksheetComboSeries group, List<Contribution> items, WorksheetChartStackPoint?[][] result)
    {
        bool separate = group.Kind is WorksheetChartKind.Bar or WorksheetChartKind.Column;
        bool percent = group.Grouping == WorksheetChartGrouping.PercentStacked;
        double scale = 1, total = 1;
        if (percent)
        {
            // Divide before summing so a category containing two very large finite values still normalizes.
            scale = total = 0;
            foreach (var item in items) scale = Math.Max(scale, Math.Abs(item.Value));
            if (scale > 0)
                foreach (var item in items) total += Math.Abs(item.Value) / scale;
        }
        double cumulative = 0, negative = 0;
        foreach (var (series, slot, raw) in items)
        {
            bool below = separate && raw < 0;
            double start = below ? negative : cumulative;
            double increment = scale == 0 ? 0 : raw / scale / total;
            double end = Math.Clamp(start + increment, -double.MaxValue, double.MaxValue);
            if (percent && Math.Abs(1 - Math.Abs(end)) <= 1e-14) end = Math.CopySign(1, end);
            if (below) negative = end;
            else cumulative = end;
            result[series][slot] = new WorksheetChartStackPoint(raw, start, end) { Scale = scale, Total = total };
        }
    }

    private static double? ReadValue(WorksheetChartProjection view, WorksheetChartSeriesProjection series, int index)
    {
        if (index >= series.Values.Points.Length) return null;
        var point = series.Values.Points[index];
        var label = series.Categories is { } categories && index < categories.Points.Length ? categories.Points[index] : null;
        if (!view.IsVisible(point, label) || view.Chart.DateAxis && label?.Value.Kind != FormulaValueKind.Number) return null;
        return point.Value.Kind switch
        {
            FormulaValueKind.Number when double.IsFinite(point.Value.Number) => point.Value.Number,
            FormulaValueKind.Blank when view.Chart.Blanks == WorksheetChartBlankMode.Zero => 0d,
            _ => null
        };
    }
}
