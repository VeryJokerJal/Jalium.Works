using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum WorksheetChartPalette { Automatic, Ocean, Jade, Orchid, Earth }

/// <summary>Series colors are stored as ordinary chart formatting so other editors and fixed-page output use the same colors.</summary>
public static class WorksheetChartPalettes
{
    public static ImmutableArray<string> Colors(WorksheetChartPalette palette) => palette switch
    {
        WorksheetChartPalette.Automatic => [],
        WorksheetChartPalette.Ocean => ["#225DA8", "#009890", "#DB7F31", "#7153AC", "#BB4769", "#6488B2"],
        WorksheetChartPalette.Jade => ["#14634F", "#C69038", "#398180", "#855D8C", "#90AD59", "#45678C"],
        WorksheetChartPalette.Orchid => ["#6949BA", "#C6547A", "#3675A0", "#DE9446", "#419A8A", "#94669D"],
        WorksheetChartPalette.Earth => ["#A04B32", "#256C81", "#D0933A", "#697C4D", "#815A96", "#C16C83"],
        _ => throw new ArgumentOutOfRangeException(nameof(palette))
    };

    public static WorksheetChart Apply(WorksheetChart chart, WorksheetChartPalette palette)
    {
        ArgumentNullException.ThrowIfNull(chart);
        if (chart.Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut || chart.Pivot is not null)
            throw new ArgumentException("请对普通多类别图表使用系列配色。", nameof(chart));
        var colors = Colors(palette);
        return chart with { Series = [.. chart.Series.Select((item, i) =>
        {
            var style = (item.Formatting ?? new()) with { Color = colors.IsEmpty ? null : colors[i % colors.Length] };
            return item with { Formatting = style == new WorksheetChartSeriesFormatting() ? null : style };
        })] };
    }
}

/// <summary>Reusable chart design with no source IDs, data, names, formulas, document titles or descriptions.</summary>
public sealed class WorksheetChartTemplate
{
    public const int MaximumBytes = 8 * 1024 * 1024;
    internal WorksheetChart Design { get; }
    public WorksheetChartKind Kind => Design.Kind;
    public WorksheetChartGrouping Grouping => Design.Grouping;
    public int SeriesCount => Design.Series.Length;
    public bool HasUnsupportedStyles { get; }

    private WorksheetChartTemplate(WorksheetChart design, bool unsupported)
    {
        Design = design;
        HasUnsupportedStyles = unsupported;
    }

    public static WorksheetChartTemplate Capture(WorksheetChart chart) => Capture(chart, false);

    internal static WorksheetChartTemplate Capture(WorksheetChart chart, bool unsupported)
    {
        ArgumentNullException.ThrowIfNull(chart);
        if (chart.Pivot is not null || !WorkbookCharts.Valid(chart))
            throw new ArgumentException("请使用有效的普通工作表图表创建模板。", nameof(chart));
        var clean = new WorksheetChart(Guid.NewGuid(), "", chart.Kind, new(new(default(CellAddress))),
            [.. chart.Series.Select(StripSource)], chart.ShowLegend, DateAxis: chart.DateAxis, Blanks: chart.Blanks)
        {
            Bubble = chart.Bubble, RadarStyle = chart.RadarStyle, Grouping = chart.Grouping,
            Formatting = chart.Formatting is not { } format ? null : format with
            {
                CategoryAxis = StripTitle(format.CategoryAxis), ValueAxis = StripTitle(format.ValueAxis),
                SecondaryValueAxis = StripTitle(format.SecondaryValueAxis), Description = null
            }
        };
        return new(clean, unsupported);

        static WorksheetChartAxis? StripTitle(WorksheetChartAxis? axis) => axis is null ? null : axis with { Title = "" };
        static WorksheetChartSeries StripSource(WorksheetChartSeries item) => new(Guid.NewGuid(), "", new(null),
            item.Categories is { } categories ? new(null, categories.Kind) : null)
        {
            BubbleSizes = item.BubbleSizes is null ? null : new(null),
            Combo = item.Combo, Formatting = item.Formatting is { LinearTrend: not null } style
                ? style with { LinearTrend = new() } : item.Formatting
        };
    }

    /// <summary>Applies the design without replacing the target chart's identity, sources, descriptions or placement.</summary>
    public WorksheetChart ApplyTo(WorksheetChart chart)
    {
        ArgumentNullException.ThrowIfNull(chart);
        if (chart.Pivot is not null || !WorkbookCharts.Valid(chart))
            throw new ArgumentException("模板只能应用于有效的普通工作表图表。", nameof(chart));
        if ((chart.Kind.UsesNumericX() || Kind.UsesNumericX()) && chart.Kind != Kind)
            throw new ArgumentException("散点图和气泡图需要同类型的模板。", nameof(chart));
        if (Kind == WorksheetChartKind.Combo && chart.Series.Length != SeriesCount)
            throw new ArgumentException($"此组合图模板需要 {SeriesCount} 个系列。", nameof(chart));
        if (Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut && chart.Series.Length != 1)
            throw new ArgumentException("饼图与环形图模板只能应用于单系列图表。", nameof(chart));

        var target = chart.Formatting;
        var template = Design.Formatting;
        bool axes = Kind is not (WorksheetChartKind.Pie or WorksheetChartKind.Doughnut);
        bool dates = chart.DateAxis && Kind.SupportsDataTable();
        var category = template?.CategoryAxis;
        if (dates != Design.DateAxis && category is not null)
            category = category with { Minimum = null, Maximum = null, MajorUnit = null, MinorUnit = null,
                NumberFormat = null, LinkNumberFormat = true, MinorGridlines = false };
        var format = (template ?? new()) with
        {
            Description = target?.Description,
            CategoryAxis = axes ? KeepTitle(category, target?.CategoryAxis) : null,
            ValueAxis = axes ? KeepTitle(template?.ValueAxis, target?.ValueAxis) : null,
            SecondaryValueAxis = Design.HasSecondaryAxis ? KeepTitle(template?.SecondaryValueAxis, target?.SecondaryValueAxis) : null
        };
        var result = chart with
        {
            Kind = Kind, Bubble = Design.Bubble, RadarStyle = Design.RadarStyle, Grouping = Design.Grouping,
            Formatting = format == new WorksheetChartFormatting() ? null : format,
            DateAxis = dates, ShowLegend = Design.ShowLegend, Blanks = Design.Blanks,
            Series = [.. chart.Series.Select((s, i) =>
            {
                var slot = Design.Series[i % SeriesCount];
                return s with { Formatting = slot.Formatting, Combo = slot.Combo };
            })]
        };
        if (!WorkbookCharts.Valid(result)) throw new ArgumentException("图表数据与模板不兼容。", nameof(chart));
        return result;

        static WorksheetChartAxis? KeepTitle(WorksheetChartAxis? axis, WorksheetChartAxis? existing)
        {
            var result = (axis ?? new()) with { Title = existing?.Title ?? "" };
            return result == new WorksheetChartAxis() ? null : result;
        }
    }

    public byte[] ToCrtx(CancellationToken cancellationToken = default) =>
        OpenXmlFormat.WriteChartTemplate(this, cancellationToken);

    public static WorksheetChartTemplate FromCrtx(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes.Length is 0 or > MaximumBytes) throw new InvalidDataException("图表模板须在 8 MiB 以内。");
        return OpenXmlFormat.ReadChartTemplate(bytes.ToArray(), cancellationToken);
    }
}
