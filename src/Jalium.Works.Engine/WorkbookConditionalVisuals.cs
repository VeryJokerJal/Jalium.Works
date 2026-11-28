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
        => ResolveThresholds(sheet, rule) is [var minimum, var maximum]
            ? DrawDataBar(bars, minimum, maximum, value, sheet.RightToLeft) : null;

    internal static WorksheetDataBar DrawDataBar(DataBarCondition bar, double minimum, double maximum, double value, bool rightToLeft)
    {
        var options = bar.Options;
        var axisPosition = options?.AxisPosition ?? WorksheetDataBarAxisPosition.Automatic;
        bool diverging = minimum < 0 && maximum > 0;
        double baseline = axisPosition switch
        {
            WorksheetDataBarAxisPosition.None => 0,
            WorksheetDataBarAxisPosition.Middle => .5,
            _ => diverging ? Fraction(0, minimum, maximum) : maximum <= 0 ? 1 : 0
        };
        double? axis = axisPosition == WorksheetDataBarAxisPosition.Middle ||
            axisPosition == WorksheetDataBarAxisPosition.Automatic && diverging ? baseline : null;

        bool negative = value < 0;
        bool growsLeft = negative && axisPosition != WorksheetDataBarAxisPosition.None;
        double relative = BarFraction();
        double length = Interpolate(bar.MinimumLength, bar.MaximumLength, relative) / 100d;
        if (value == 0 && axisPosition != WorksheetDataBarAxisPosition.None) length = 0;
        double start = growsLeft ? baseline * (1 - length) : baseline;
        double end = growsLeft ? baseline : baseline + (1 - baseline) * length;
        bool mirror = options?.Direction == WorksheetDataBarDirection.RightToLeft ||
            options?.Direction == WorksheetDataBarDirection.Context && rightToLeft;
        return new WorksheetDataBar(mirror ? 1 - end : start, mirror ? 1 - start : end,
            mirror ? 1 - axis : axis, negative ? options is null ? "#C44746" : options.NegativeFillColor ?? bar.Color : bar.Color, bar.ShowValue)
        {
            AxisColor = options?.AxisColor ?? "#62726A",
            BorderColor = negative ? options?.NegativeBorderColor ?? options?.BorderColor : options?.BorderColor,
            Gradient = options?.Gradient ?? false,
            OriginAtEnd = growsLeft ^ mirror
        };

        double BarFraction()
        {
            if (axisPosition == WorksheetDataBarAxisPosition.None) return Fraction(value, minimum, maximum);
            if (axisPosition == WorksheetDataBarAxisPosition.Middle)
            {
                double extent = Math.Max(Math.Abs(minimum), Math.Abs(maximum));
                return extent == 0 ? 0 : Math.Clamp(Math.Abs(value) / extent, 0, 1);
            }
            return negative ? 1 - Fraction(value, minimum, diverging ? 0 : maximum)
                : Fraction(value, diverging ? 0 : minimum, maximum);
        }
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
        if (!_ignoreFilters) _remaining = EvaluationBudget;
        if (thresholds.Any(stop => stop.Kind is not (WorksheetThresholdKind.Number or WorksheetThresholdKind.Formula)))
        {
            var addresses = sheet.Cells.Keys.Concat(CalculatedDestinations(sheet.Id).Where(address => !sheet.Cells.ContainsKey(address)));
            foreach (var address in addresses)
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
                WorksheetThresholdKind.AutomaticMinimum => Math.Min(0, samples[0]),
                WorksheetThresholdKind.AutomaticMaximum => Math.Max(0, samples[^1]),
                WorksheetThresholdKind.Number => stop.Value,
                WorksheetThresholdKind.Percent => Interpolate(samples[0], samples[^1], stop.Value / 100),
                WorksheetThresholdKind.Percentile => Percentile(samples, stop.Value),
                WorksheetThresholdKind.Formula => ThresholdFormula(sheet, rule.Areas[0].Start, stop.Formula!),
                _ => double.NaN
            };
            if (!double.IsFinite(limits[index]) || index > 0 && limits[index - 1] > limits[index])
                return _visualLimits[key] = null;
        }
        return _visualLimits[key] = limits;
    }

    private double ThresholdFormula(Worksheet sheet, CellAddress anchor, string formula)
    {
        try
        {
            var value = new FormulaParser(formula[1..]).Parse().Evaluate(new Evaluation(this, sheet, anchor));
            return value.Kind == FormulaValueKind.Number ? value.Number : double.NaN;
        }
        catch (FormulaSyntaxException)
        {
            return double.NaN;
        }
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
