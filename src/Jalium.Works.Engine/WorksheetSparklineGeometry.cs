using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public readonly record struct WorksheetSparklinePoint(double X, double Y, string Color);
public readonly record struct WorksheetSparklineSegment(double X1, double Y1, double X2, double Y2);
public readonly record struct WorksheetSparklineBar(double X, double Top, double Width, double Height, string Color);

/// <summary>Plot coordinates are normalized to the destination's content rectangle, with Y increasing downwards.</summary>
public sealed record WorksheetSparklineProjection(WorksheetSparklineGroup Group, WorksheetSparkline Member,
    ImmutableArray<WorksheetSparklineSegment> Segments, ImmutableArray<WorksheetSparklinePoint> Markers,
    ImmutableArray<WorksheetSparklineBar> Bars, double? AxisY, double? Minimum, double? Maximum, int NumericCount);

public sealed partial class WorkbookCalculation
{
    private readonly Dictionary<Guid, Dictionary<CellAddress, (WorksheetSparklineGroup Group, WorksheetSparkline Member)>> _sparklineDestinations = [];
    private readonly Dictionary<Guid, Dictionary<CellAddress, WorksheetSparklineProjection>> _sparklineGroups = [];

    /// <summary>Returns the in-cell plot against this calculation snapshot, or null when no sparkline is authored there.</summary>
    public WorksheetSparklineProjection? CalculateSparkline(Guid sheetId, CellAddress address)
    {
        if (!_sheets.TryGetValue(sheetId, out var sheet) || sheet.SparklineGroups.IsEmpty) return null;
        if (!_sparklineDestinations.TryGetValue(sheetId, out var destinations))
        {
            destinations = [];
            foreach (var group in sheet.SparklineGroups)
            foreach (var member in group.Members)
                destinations.Add(member.Destination, (group, member));
            _sparklineDestinations.Add(sheetId, destinations);
        }
        if (!destinations.TryGetValue(address, out var item)) return null;
        if (!_sparklineGroups.TryGetValue(item.Group.Id, out var plots))
        {
            plots = CalculateSparklineGroup(item.Group);
            _sparklineGroups.Add(item.Group.Id, plots);
        }
        return plots[address];
    }

    private Dictionary<CellAddress, WorksheetSparklineProjection> CalculateSparklineGroup(WorksheetSparklineGroup group)
    {
        var series = group.Members.Select(member => (Member: member, Samples: SparklineSamples(group, member))).ToArray();
        var ranges = series.Select(item => Extrema(item.Samples)).ToArray();
        var groupMinimum = ranges.Min(range => range.Minimum);
        var groupMaximum = ranges.Max(range => range.Maximum);
        var results = new Dictionary<CellAddress, WorksheetSparklineProjection>();
        for (int index = 0; index < series.Length; index++)
        {
            var (member, samples) = series[index];
            var (minimum, maximum) = ranges[index];
            double lower = Resolve(group.Minimum, minimum, groupMinimum) ?? 0;
            double upper = Resolve(group.Maximum, maximum, groupMaximum) ?? 0;
            if (group.Kind == WorksheetSparklineKind.WinLoss) (lower, upper) = (-1, 1);
            if (group.Kind == WorksheetSparklineKind.Column)
            {
                if (group.Minimum.Mode != WorksheetSparklineAxisMode.Custom) lower = Math.Min(lower, 0);
                if (group.Maximum.Mode != WorksheetSparklineAxisMode.Custom) upper = Math.Max(upper, 0);
            }
            if (lower > upper)
            {
                if (group.Minimum.Mode == WorksheetSparklineAxisMode.Custom) upper = lower;
                else lower = upper;
            }
            results.Add(member.Destination, Plot(group, member, samples, minimum, maximum, lower, upper));
        }
        return results;

        static double? Resolve(WorksheetSparklineAxis axis, double? local, double? combined) => axis.Mode switch
        {
            WorksheetSparklineAxisMode.Individual => local,
            WorksheetSparklineAxisMode.Group => combined,
            _ => axis.Value
        };

        static (double? Minimum, double? Maximum) Extrema(SparklineSample[] samples)
        {
            var values = samples.Where(sample => sample.Number.HasValue);
            return (values.Min(sample => sample.Number), values.Max(sample => sample.Number));
        }
    }

    private SparklineSample[] SparklineSamples(WorksheetSparklineGroup group, WorksheetSparkline member)
    {
        if (!_sheets.TryGetValue(member.SourceSheetId, out var source)) return [];
        var rows = group.IncludeHidden ? WorksheetRowVisibility.All : GetRowVisibility(source.Id);
        var columns = group.IncludeHidden ? WorksheetColumnVisibility.All : GetColumnVisibility(source.Id);
        if (!rows.IsComplete) return [];
        var samples = new List<SparklineSample>((int)member.Source.Count);
        foreach (var address in WorkbookLegacyArrays.Addresses(member.Source))
        {
            if (!rows.IsVisible(address.Row) || !columns.IsVisible(address.Column)) continue;
            var value = Value(source.Id, address);
            samples.Add(value.Kind == FormulaValueKind.Number && double.IsFinite(value.Number) ? new(value.Number, false) :
                value.Kind == FormulaValueKind.Blank ? group.Blanks == WorksheetSparklineBlanks.Zero ? new(0, false) : new(null, true) : default);
        }
        return samples.ToArray();
    }

    private static WorksheetSparklineProjection Plot(WorksheetSparklineGroup group, WorksheetSparkline member,
        SparklineSample[] samples, double? minimum, double? maximum, double lower, double upper)
    {
        var segments = ImmutableArray.CreateBuilder<WorksheetSparklineSegment>();
        var markers = ImmutableArray.CreateBuilder<WorksheetSparklinePoint>();
        var bars = ImmutableArray.CreateBuilder<WorksheetSparklineBar>();
        int first = Array.FindIndex(samples, item => item.Number.HasValue);
        if (first < 0) return new(group, member, [], [], [], null, null, null, 0);
        int last = Array.FindLastIndex(samples, item => item.Number.HasValue);
        int count = 0;
        int previous = -1;
        var colors = group.Colors;
        bool isLine = group.Kind == WorksheetSparklineKind.Line;
        double width = .66 / samples.Length;
        double baseline = Y(0);

        for (int index = first; index <= last; index++)
        {
            var sample = samples[index];
            if (sample.Number is not { } number)
            {
                if (group.Blanks != WorksheetSparklineBlanks.Connect || !sample.IsBlank) previous = -1;
                continue;
            }
            count++;
            var special = PointsFor(index, number);
            if (isLine)
            {
                if (previous >= 0) segments.Add(new(X(previous), Y(samples[previous].Number!.Value), X(index), Y(number)));
                if (special is not null || group.Points.HasFlag(WorksheetSparklinePoints.Markers) ||
                    ((index == first || previous < 0) && (index == last || !JoinsNext(index))))
                    markers.Add(new(X(index), Y(number), special ?? (group.Points.HasFlag(WorksheetSparklinePoints.Markers) ? colors.Markers : colors.Series)));
                previous = index;
            }
            else
            {
                var end = Y(group.Kind == WorksheetSparklineKind.WinLoss ? Math.Sign(number) : number);
                if (end != baseline)
                    bars.Add(new(X(index) - width / 2, Math.Min(end, baseline), width, Math.Abs(end - baseline), special ?? colors.Series));
            }
        }
        double? axis = group.ShowAxis && lower <= 0 && upper >= 0 ? baseline : null;
        return new(group, member, segments.ToImmutable(), markers.ToImmutable(), bars.ToImmutable(), axis, lower, upper, count);

        bool JoinsNext(int index)
        {
            for (int next = index + 1; next <= last; next++)
            {
                if (samples[next].Number.HasValue) return true;
                if (group.Blanks != WorksheetSparklineBlanks.Connect || !samples[next].IsBlank) break;
            }
            return false;
        }

        double X(int index)
        {
            double value = isLine && samples.Length > 1 ? index / (double)(samples.Length - 1) : (index + .5) / samples.Length;
            return group.RightToLeft ? 1 - value : value;
        }

        double Y(double value)
        {
            if (lower == upper) return value < lower ? 1 : value > upper ? 0 : .5;
            if (value <= lower) return 1;
            if (value >= upper) return 0;
            double length = upper - lower;
            return double.IsFinite(length) ? (upper - value) / length : (upper / 2 - value / 2) / (upper / 2 - lower / 2);
        }

        string? PointsFor(int index, double number) =>
            index == first && group.Points.HasFlag(WorksheetSparklinePoints.First) ? colors.First :
            index == last && group.Points.HasFlag(WorksheetSparklinePoints.Last) ? colors.Last :
            number == maximum && group.Points.HasFlag(WorksheetSparklinePoints.High) ? colors.High :
            number == minimum && group.Points.HasFlag(WorksheetSparklinePoints.Low) ? colors.Low :
            number < 0 && group.Points.HasFlag(WorksheetSparklinePoints.Negative) ? colors.Negative : null;
    }

    private readonly record struct SparklineSample(double? Number, bool IsBlank);
}
