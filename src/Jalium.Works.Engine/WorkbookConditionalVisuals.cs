using System.Globalization;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private readonly Dictionary<(Guid Sheet, Guid Rule), double[]?> _visualLimits = [];

    private string? ConditionalScale(Worksheet sheet, WorksheetConditionalFormat rule, ColorScaleCondition scale, double value)
    {
        var limits = ResolveThresholds(sheet, rule);
        if (limits is null) return null;
        if (value <= limits[0]) return scale.Stops[0].Color;
        for (int index = 1; index < limits.Length; index++)
            if (value <= limits[index])
                return MixColors(scale.Stops[index - 1].Color, scale.Stops[index].Color, Fraction(value, limits[index - 1], limits[index]));
        return scale.Stops[^1].Color;
    }

    private WorksheetDataBar? ConditionalBar(Worksheet sheet, WorksheetConditionalFormat rule, DataBarCondition bars, double value)
    {
        if (ResolveThresholds(sheet, rule) is not [var minimum, var maximum])
            return null;
        bool diverging = minimum < 0 && maximum > 0;
        double baseline = diverging ? Fraction(0, minimum, maximum) : maximum <= 0 ? 1 : 0;
        double? axis = diverging ? baseline : null;
        if (value == 0) return new(baseline, baseline, axis, bars.Color, bars.ShowValue);

        double relative = value < 0
            ? 1 - Fraction(value, minimum, diverging ? 0 : maximum)
            : Fraction(value, diverging ? 0 : minimum, maximum);
        double width = Interpolate(bars.MinimumLength, bars.MaximumLength, relative) / 100d;
        return value < 0
            ? new(baseline * (1 - width), baseline, axis, "#C44746", bars.ShowValue)
            : new(baseline, baseline + (1 - baseline) * width, axis, bars.Color, bars.ShowValue);
    }

    private (WorksheetCellIcon? Icon, bool ShowValue)? ConditionalIcon(Worksheet sheet, WorksheetConditionalFormat rule, IconSetCondition icons, double value)
    {
        var limits = ResolveThresholds(sheet, rule);
        if (limits is null) return null;
        int level = 0;
        for (int index = 1; index < limits.Length; index++)
            if (value > limits[index] || (icons.Thresholds[index].Inclusive && value == limits[index]))
                level = index;
        var icon = icons.IconForBand(level);
        return (icon is { } drawn ? new(drawn.Set, drawn.Index, icons.ShowValue) : null, icons.ShowValue);
    }

    private double[]? ResolveThresholds(Worksheet sheet, WorksheetConditionalFormat rule)
    {
        var key = (sheet.Id, rule.Id);
        if (_visualLimits.TryGetValue(key, out var existing)) return existing;
        WorksheetConditionalThreshold[] thresholds = rule.Condition switch
        {
            ColorScaleCondition scale => scale.Stops.Select(stop => stop.Threshold).ToArray(),
            DataBarCondition bars => [bars.Minimum, bars.Maximum],
            IconSetCondition icons => icons.Thresholds.ToArray(),
            _ => throw new InvalidOperationException("规则没有图形阈值。")
        };
        List<double> samples = [];
        if (thresholds.Any(stop => stop.Kind != WorksheetThresholdKind.Number))
        {
            if (!_ignoreFilters) _remaining = EvaluationBudget;
            foreach (var address in sheet.Cells.Keys)
            {
                if (_ignoreFilters && --_remaining < 0) return null;
                if (!rule.Areas.Any(area => area.Contains(address))) continue;
                var cell = EvaluateCell(sheet, address);
                if (_remaining < 0) return _visualLimits[key] = null;
                if (cell.Kind == FormulaValueKind.Number) samples.Add(cell.Number);
            }
            if (samples.Count == 0) return _visualLimits[key] = null;
            samples.Sort();
        }
        var limits = new double[thresholds.Length];
        for (int index = 0; index < thresholds.Length; index++)
        {
            var stop = thresholds[index];
            limits[index] = stop.Kind switch
            {
                WorksheetThresholdKind.Minimum => samples[0],
                WorksheetThresholdKind.Maximum => samples[^1],
                WorksheetThresholdKind.Number => stop.Value,
                WorksheetThresholdKind.Percent => Interpolate(samples[0], samples[^1], stop.Value / 100),
                WorksheetThresholdKind.Percentile => Percentile(samples, stop.Value),
                _ => double.NaN
            };
            if (!double.IsFinite(limits[index]) || index > 0 && limits[index - 1] > limits[index])
                return _visualLimits[key] = null;
        }
        return _visualLimits[key] = limits;
    }

    private static double Percentile(List<double> samples, double percent)
    {
        double position = (samples.Count - 1) * (percent / 100);
        int lower = (int)position;
        return Interpolate(samples[lower], samples[(int)Math.Ceiling(position)], position - lower);
    }

    private static double Fraction(double value, double minimum, double maximum)
    {
        if (value >= maximum) return 1;
        if (value <= minimum) return 0;
        double span = maximum - minimum;
        return double.IsFinite(span) ? (value - minimum) / span
            : (value / 2 - minimum / 2) / (maximum / 2 - minimum / 2);
    }

    private static double Interpolate(double minimum, double maximum, double fraction) =>
        minimum * (1 - fraction) + maximum * fraction;

    private static string MixColors(string from, string to, double fraction)
    {
        int red = Component(1), green = Component(3), blue = Component(5);
        return $"#{red:X2}{green:X2}{blue:X2}";

        int Component(int position) => (int)Math.Round(Interpolate(
            byte.Parse(from.AsSpan(position, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(to.AsSpan(position, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture), fraction),
            MidpointRounding.AwayFromZero);
    }
}
