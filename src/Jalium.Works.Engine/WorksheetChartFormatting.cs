using System.Collections.Immutable;
using System.Globalization;
using System.Xml;

namespace Jalium.Works.Engine;

public enum WorksheetChartLegendPosition { Bottom, Top, Left, Right }
public enum WorksheetChartErrorKind { Fixed, Percentage, StandardDeviation }
public enum WorksheetChartErrorDirection { Both, Plus, Minus }

/// <summary>Numeric limits and units apply to value, scatter and date axes. A null limit is automatic.</summary>
public sealed record WorksheetChartAxis(string Title = "", double? Minimum = null, double? Maximum = null,
    double? MajorUnit = null, double? MinorUnit = null, double? LogarithmicBase = null, bool Reversed = false,
    bool? MajorGridlines = null, bool MinorGridlines = false, bool ShowTickLabels = true,
    string? NumberFormat = null, bool LinkNumberFormat = true);

public sealed record WorksheetChartDataLabels(bool ShowValue = true, bool ShowCategory = false, bool ShowPercentage = false,
    string? NumberFormat = null, bool LinkNumberFormat = true)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ShowBubbleSize { get; init; }
}

/// <summary>Grid and legend-key options for the data table below a category chart.</summary>
public sealed record WorksheetChartDataTable(bool ShowLegendKeys = true, bool HorizontalBorders = true,
    bool VerticalBorders = true, bool Outline = true);

public sealed record WorksheetChartFormatting(WorksheetChartAxis? CategoryAxis = null, WorksheetChartAxis? ValueAxis = null,
    WorksheetChartDataLabels? DataLabels = null, WorksheetChartLegendPosition LegendPosition = WorksheetChartLegendPosition.Bottom,
    string? Description = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetChartAxis? SecondaryValueAxis { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetChartDataTable? DataTable { get; init; }
}

public sealed record WorksheetChartLinearTrend(string? Name = null);

public sealed record WorksheetChartErrorBars(WorksheetChartErrorKind Kind, double Amount,
    WorksheetChartErrorDirection Direction = WorksheetChartErrorDirection.Both, bool EndCaps = true);

public sealed record WorksheetChartSeriesFormatting(string? Color = null, WorksheetChartLinearTrend? LinearTrend = null,
    WorksheetChartErrorBars? ErrorBars = null);

internal static class ChartFormattingRules
{
    internal static bool Valid(WorksheetChart chart)
    {
        var format = chart.Formatting;
        bool pie = chart.Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut;
        if (format is not null)
        {
            if (!Enum.IsDefined(format.LegendPosition) || !Text(format.Description, 2048) ||
                format.DataLabels is { } labels && (!Text(labels.NumberFormat, 255) || labels.ShowPercentage && !pie ||
                    labels.ShowBubbleSize && chart.Kind != WorksheetChartKind.Bubble)) return false;
            if (format.DataTable is not null && !chart.Kind.SupportsDataTable()) return false;
            if (format.SecondaryValueAxis is { } secondary && (!chart.HasSecondaryAxis ||
                !Axis(secondary, numeric: true, logarithmic: true))) return false;
            if (pie && (format.CategoryAxis is not null || format.ValueAxis is not null)) return false;
            if (!pie && (!Axis(format.ValueAxis, numeric: true, logarithmic: true) ||
                !Axis(format.CategoryAxis, numeric: chart.DateAxis || chart.Kind.UsesNumericX(),
                    logarithmic: chart.Kind.UsesNumericX()))) return false;
        }
        return chart.Series.All(series => series is not null && (series.Formatting is not { } style ||
            ((style.Color is null || SlideChart.IsHexColor(style.Color)) &&
             (style.LinearTrend is null || !pie && (series.Combo?.Kind ?? chart.Kind) is not (WorksheetChartKind.Area or WorksheetChartKind.Radar) && Text(style.LinearTrend.Name, 255)) &&
             (style.ErrorBars is null || !pie && chart.Kind != WorksheetChartKind.Radar && Enum.IsDefined(style.ErrorBars.Kind) && Enum.IsDefined(style.ErrorBars.Direction) &&
                double.IsFinite(style.ErrorBars.Amount) && style.ErrorBars.Amount >= 0))));
    }

    internal static bool Axis(WorksheetChartAxis? axis, bool numeric, bool logarithmic)
    {
        if (axis is null) return true;
        return Text(axis.Title, 255) && axis.Title is not null && Text(axis.NumberFormat, 255) &&
            (numeric || axis.Minimum is null && axis.Maximum is null && axis.MajorUnit is null && axis.MinorUnit is null) &&
            (axis.LogarithmicBase is null || logarithmic && axis.LogarithmicBase is >= 2 and <= 1000 &&
                (axis.Minimum is null or > 0) && (axis.Maximum is null or > 0) && axis.MajorUnit is null && axis.MinorUnit is null) &&
            (axis.Minimum is null || double.IsFinite(axis.Minimum.Value)) &&
            (axis.Maximum is null || double.IsFinite(axis.Maximum.Value)) &&
            (axis.Minimum is null || axis.Maximum is null || axis.Minimum < axis.Maximum) &&
            (axis.MajorUnit is null || double.IsFinite(axis.MajorUnit.Value) && axis.MajorUnit > 0) &&
            (axis.MinorUnit is null || double.IsFinite(axis.MinorUnit.Value) && axis.MinorUnit > 0);
    }

    private static bool Text(string? text, int length)
    {
        if (text is null) return true;
        if (text.Length > length) return false;
        try { XmlConvert.VerifyXmlChars(text); return true; }
        catch (XmlException) { return false; }
    }
}

internal static class ChartNumberFormatting
{
    internal static string SourceCode(CellNumberFormat format) => format switch
    {
        CellNumberFormat.Decimal => "#,##0.00", CellNumberFormat.Percent => "0.00%",
        CellNumberFormat.Currency => "\"$\"#,##0.00", CellNumberFormat.Date => "yyyy-mm-dd",
        CellNumberFormat.Time => "hh:mm:ss", CellNumberFormat.DateTime => "yyyy-mm-dd hh:mm:ss", _ => "General"
    };

    internal static string Format(double number, string? code, CultureInfo culture, WorkbookDateSystem dates,
        CellNumberFormat? sourceStyle = null)
    {
        if (sourceStyle is { } format && (code is null or "" or "General"))
            return FormulaValue.Numeric(number).Display(new CellStyle(NumberFormat: format), culture, dates);
        if (string.IsNullOrWhiteSpace(code) || code.Equals("General", StringComparison.OrdinalIgnoreCase))
            return number.ToString("G6", culture);
        if (code.Equals("yyyy-mm-dd", StringComparison.OrdinalIgnoreCase))
            return FormulaValue.Numeric(Math.Round(number, 10)).Display(new CellStyle(NumberFormat: CellNumberFormat.Date), culture, dates);
        if (code.Equals("hh:mm:ss", StringComparison.OrdinalIgnoreCase))
            return FormulaValue.Numeric(number).Display(new CellStyle(NumberFormat: CellNumberFormat.Time), culture, dates);
        if (code.StartsWith("yyyy-mm-dd hh:mm", StringComparison.OrdinalIgnoreCase))
            return FormulaValue.Numeric(number).Display(new CellStyle(NumberFormat: CellNumberFormat.DateTime), culture, dates);
        if (code == "\"$\"#,##0.00") return number.ToString("C2", culture);
        if (WorksheetNumberFormatting.IsStoredCode(code) &&
            WorksheetNumberFormatting.TryPresentCode(FormulaValue.Numeric(number), code, culture, dates, out var result))
            return result.Text;
        if (code.Length <= 64 && code.Any(character => character is '#' or '0') &&
            code.All(character => character is '#' or '0' or '.' or ',' or '%' or 'E' or 'e' or '+' or '-' or ' ' or ';' or '(' or ')'))
        {
            try { return number.ToString(code, culture); }
            catch (FormatException) { }
        }
        return number.ToString("G6", culture);
    }
}

internal readonly record struct ChartAxisTick(double Value, double Position);

internal sealed class ChartNumericAxis
{
    private readonly double _low, _high, _scale;
    private readonly double? _logarithm;
    private readonly bool _reversed, _fixedLinearStart;
    public ImmutableArray<ChartAxisTick> MajorTicks { get; }
    public ImmutableArray<ChartAxisTick> MinorTicks { get; }
    public double Baseline => _logarithm.HasValue ? (_reversed ? 1 : 0) : Math.Clamp(Project(0), 0, 1);

    private ChartNumericAxis(double low, double high, double scale, double? logarithm, WorksheetChartAxis? options)
    {
        _low = low;
        _high = high;
        _scale = scale;
        _logarithm = logarithm;
        _reversed = options?.Reversed == true;
        _fixedLinearStart = options?.Minimum is not null && !logarithm.HasValue;
        double major = logarithm.HasValue ? 1 : options?.MajorUnit / scale ?? NiceUnit((high - low) / 5);
        MajorTicks = Ticks(major, 24, omit: null);
        if (MajorTicks.IsEmpty) MajorTicks = [new(ToValue(low), _reversed ? 1 : 0), new(ToValue(high), _reversed ? 0 : 1)];
        if (logarithm is { } basis && options?.MinorGridlines == true && basis == 10)
        {
            var minor = ImmutableArray.CreateBuilder<ChartAxisTick>();
            foreach (var tick in MajorTicks)
            for (int multiplier = 2; multiplier <= 9; multiplier++)
            {
                double value = tick.Value * multiplier;
                double position = Project(value);
                if (position is > 0 and < 1 && minor.Count < 96) minor.Add(new(value, position));
            }
            MinorTicks = minor.ToImmutable();
        }
        else MinorTicks = options?.MinorGridlines == true && !logarithm.HasValue
            ? Ticks(options.MinorUnit / scale ?? major / 5, 96, omit: MajorTicks) : [];
    }

    public static ChartNumericAxis Create(IEnumerable<double> sample, WorksheetChartAxis? options, bool includeZero,
        double inset = 0, bool decimalTicks = false)
    {
        double? basis = options?.LogarithmicBase;
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (double value in sample)
        {
            if (!double.IsFinite(value) || basis.HasValue && value <= 0) continue;
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }
        if (includeZero && !basis.HasValue) { min = Math.Min(0, min); max = Math.Max(0, max); }
        if (!double.IsFinite(min)) { min = basis.HasValue ? 1 : 0; max = basis ?? 1; }
        min = options?.Minimum ?? min;
        max = options?.Maximum ?? max;
        if (basis is { } logarithmic)
        {
            double low = Math.Log(min, logarithmic), high = Math.Log(max, logarithmic);
            if (options?.Minimum is null) low = Math.Floor(low);
            if (options?.Maximum is null) high = Math.Ceiling(high);
            if (low >= high)
            {
                if (options?.Maximum is null) high = low + 1;
                else low = high - 1;
            }
            Pad(ref low, ref high);
            return new ChartNumericAxis(low, high, 1, basis, options);
        }
        double scale = Math.Max(Math.Abs(min), Math.Abs(max));
        if (scale == 0) scale = 1;
        // Normalizing by the largest observation can turn round ticks into arbitrary fractions of it.
        // A power of ten keeps the scale finite while preserving the 1, 2, 5 tick sequence.
        if (decimalTicks && Math.Pow(10, Math.Floor(Math.Log10(scale))) is > 0 and var magnitude)
            scale = magnitude;
        double first = min / scale, last = max / scale;
        if (first >= last)
        {
            if (options?.Minimum is null) first = last - .2;
            if (options?.Maximum is null) last = inset > 0 && options?.Minimum is null ? last + .2 : first + .2;
        }
        Pad(ref first, ref last);
        double step = options?.MajorUnit / scale ?? NiceUnit((last - first) / 5);
        if (step is > 0 and < 10)
        {
            if (options?.Minimum is null) first = Math.Floor(first / step) * step;
            if (options?.Maximum is null) last = Math.Ceiling(last / step) * step;
        }
        return new ChartNumericAxis(first, last, scale, null, options);

        // Leave room for the full bubble at automatic limits, in linear or logarithmic space.
        void Pad(ref double start, ref double end)
        {
            if (inset <= 0) return;
            double margin = (end - start) * inset / (1 - 2 * inset);
            if (options?.Minimum is null) start -= margin;
            if (options?.Maximum is null) end += margin;
        }
    }

    public double Project(double value)
    {
        if (!double.IsFinite(value) || _logarithm.HasValue && value <= 0) return double.NaN;
        double mapped = _logarithm is { } basis ? Math.Log(value, basis) : value / _scale;
        double position = Math.Clamp((mapped - _low) / (_high - _low), -2048, 2048);
        return _reversed ? 1 - position : position;
    }

    private double ToValue(double value) => _logarithm is { } basis
        ? Math.Clamp(Math.Pow(basis, value), double.Epsilon, double.MaxValue)
        : Math.Clamp(value * _scale, -double.MaxValue, double.MaxValue);

    private ImmutableArray<ChartAxisTick> Ticks(double interval, int maximum, ImmutableArray<ChartAxisTick>? omit)
    {
        if (!double.IsFinite(interval) || interval <= 0 || interval / (_high - _low) < 1e-12) return [];
        double count = (_high - _low) / interval;
        if (count >= maximum) interval *= Math.Ceiling(count / (maximum - 1));
        double start = _fixedLinearStart ? _low : Math.Ceiling(_low / interval - 1e-10) * interval;
        var ticks = ImmutableArray.CreateBuilder<ChartAxisTick>();
        for (int index = 0; index < maximum; index++)
        {
            double raw = start + index * interval;
            if (Math.Abs(raw) < interval * 1e-9) raw = 0;
            if (raw > _high + interval * 1e-8) break;
            double position = Math.Clamp((raw - _low) / (_high - _low), 0, 1);
            if (_reversed) position = 1 - position;
            if (omit?.Any(tick => Math.Abs(tick.Position - position) < 1e-8) != true)
                ticks.Add(new(ToValue(raw), position));
        }
        return ticks.ToImmutable();
    }

    private static double NiceUnit(double value)
    {
        if (value <= 0 || !double.IsFinite(value)) return .2;
        double power = Math.Pow(10, Math.Floor(Math.Log10(value)));
        double part = value / power;
        return power * (part <= 1 ? 1 : part <= 2 ? 2 : part <= 5 ? 5 : 10);
    }
}
