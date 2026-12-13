using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Xml;

namespace Jalium.Works.Engine;

public enum WorksheetChartKind { Column, Bar, Line, Area, Pie, Doughnut, Scatter, Bubble, Radar, Combo }

/// <summary>A category series drawn as columns, a line or an area on one of the two value axes.</summary>
public sealed record WorksheetComboSeries(WorksheetChartKind Kind, bool SecondaryAxis = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorksheetChartGrouping Grouping { get; init; }
}
public enum WorksheetRadarStyle { Standard, Marker, Filled }
public sealed record WorksheetBubbleOptions(int ScalePercent = 100, bool ShowNegative = false, bool SizeIsWidth = false);
public enum WorksheetChartDataKind { Labels, Numbers }
public enum WorksheetChartBlankMode { Gap, Zero }

public readonly record struct WorksheetChartMarker(CellAddress Cell, long ColumnOffset = 0, long RowOffset = 0);

/// <summary>Drawing placement relative to worksheet cells. Offsets and extents are measured in EMUs.</summary>
public sealed record WorksheetChartAnchor(WorksheetChartMarker From, WorksheetChartMarker? To = null,
    long Width = 4_572_000, long Height = 2_743_200, WorksheetChartPosition? Absolute = null,
    WorksheetChartAnchorBehavior Behavior = WorksheetChartAnchorBehavior.MoveAndResize)
{
    [JsonIgnore]
    public WorksheetChartAnchorKind Kind => Absolute is not null ? WorksheetChartAnchorKind.Absolute :
        To is null ? WorksheetChartAnchorKind.OneCell : WorksheetChartAnchorKind.TwoCell;
}

/// <summary>The source formula and the independently stored OOXML cache or literal values.</summary>
public sealed record WorksheetChartSource(string? Formula, WorksheetChartDataKind Kind = WorksheetChartDataKind.Numbers)
{
    public ImmutableArray<FormulaValue> Cache { get; init; } = [];
    public string FormatCode { get; init; } = "General";
}

public sealed record WorksheetChartSeries(Guid Id, string Name, WorksheetChartSource Values,
    WorksheetChartSource? Categories = null, WorksheetChartSource? NameSource = null)
{
    /// <summary>Third numeric vector for a bubble series. Categories and Values supply X and Y.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetChartSource? BubbleSizes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetComboSeries? Combo { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetChartSeriesFormatting? Formatting { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PivotKey { get; init; }
}

public sealed record WorksheetChart(Guid Id, string Title, WorksheetChartKind Kind, WorksheetChartAnchor Anchor,
    ImmutableArray<WorksheetChartSeries> Series,
    bool ShowLegend = true, bool IncludeHiddenRows = false, bool DateAxis = false,
    WorksheetChartBlankMode Blanks = WorksheetChartBlankMode.Gap, bool PrintWithSheet = true)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int DrawingOrder { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public uint NativeNonvisualId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetChartFormatting? Formatting { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetPivotChartBinding? Pivot { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetBubbleOptions? Bubble { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorksheetRadarStyle RadarStyle { get; init; }
    /// <summary>For combination charts each kind and axis has its own grouping on WorksheetComboSeries.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorksheetChartGrouping Grouping { get; init; }

    internal bool HasStackedSeries => Grouping != WorksheetChartGrouping.Standard ||
        Kind == WorksheetChartKind.Combo && Series.Any(s => s.Combo is { Grouping: not WorksheetChartGrouping.Standard });

    internal bool PercentAxis(bool right) => Kind == WorksheetChartKind.Combo
        ? Series.Any(s => s.Combo is { Grouping: WorksheetChartGrouping.PercentStacked } group && group.SecondaryAxis == right)
        : !right && Grouping == WorksheetChartGrouping.PercentStacked;

    [JsonIgnore]
    public bool HasSecondaryAxis => Kind == WorksheetChartKind.Combo && Series.Any(s => s?.Combo?.SecondaryAxis == true);

    internal WorksheetChartAxis? ValueAxisFor(int series) => Series[series].Combo?.SecondaryAxis == true
        ? Formatting?.SecondaryValueAxis : Formatting?.ValueAxis;
}

public sealed record SetWorksheetChart(Guid SheetId, Guid ChartId, WorksheetChart? Chart) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId, ChartId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (ChartId == Guid.Empty || Chart is not null && Chart.Id != ChartId)
            throw new ArgumentException("图表标识无效。", nameof(ChartId));
        var index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        if (sheet.ChartSheetProtection is { Content: true } or { Objects: true })
            throw new SpreadsheetProtectionException("图表工作表已保护。", SheetId);
        var prior = sheet.Charts.FirstOrDefault(item => item.Id == ChartId);
        if (prior == Chart) return workbook;
        var prepared = Chart is null ? null : WorkbookPivotCharts.Prepare(workbook, Chart);
        if (prepared is not null && !WorkbookCharts.Valid(prepared))
            throw new InvalidDataException("图表类型、位置或数据系列无效。");
        if (sheet.IsChartSheet && (prior is null && (!sheet.Charts.IsEmpty || !sheet.DrawingPassthrough.IsEmpty) ||
            prior is not null && Chart is null))
            throw new InvalidOperationException("图表工作表只容纳一个主图表。请使用工作表管理删除此页。");
        var replacement = sheet.IsChartSheet && prepared is not null
            ? prepared with { Anchor = prior?.Anchor ?? WorksheetChartSheets.PageAnchor } : prepared;
        var charts = Chart is null ? sheet.Charts.Remove(prior!)
            : prior is null ? sheet.Charts.Add(replacement!) : sheet.Charts.Replace(prior, replacement!);
        var sheets = workbook.Sheets.SetItem(index, sheet with { Charts = charts });
        WorkbookCharts.Validate(sheets);
        return workbook with { Sheets = sheets };
    }
}

public sealed record WorksheetChartPoint(FormulaValue Value, bool Hidden, CellNumberFormat? SourceFormat = null)
{
    public string? SourceFormatCode { get; init; }
}

public sealed record WorksheetChartVector(ImmutableArray<WorksheetChartPoint> Points, string FormatCode, bool UsesCache = false,
    string? Warning = null);

public sealed record WorksheetChartSeriesProjection(string Name, WorksheetChartVector Values, WorksheetChartVector? Categories,
    string? Warning = null)
{
    public WorksheetChartVector? BubbleSizes { get; init; }
}

public sealed record WorksheetChartProjection(WorksheetChart Chart, ImmutableArray<WorksheetChartSeriesProjection> Series,
    WorkbookDateSystem DateSystem)
{
    public bool HasWarnings => Series.Any(item => item.Warning is not null || item.Values.Warning is not null ||
        item.Categories?.Warning is not null || item.BubbleSizes?.Warning is not null);

    /// <summary>Returns all visible table values, including cells beyond the space available in the chart.</summary>
    public WorksheetChartTableView GetDataTable(CultureInfo? culture = null) =>
        new(this, culture ?? CultureInfo.CurrentCulture);

    /// <summary>Returns one segment per source point. Hidden cells, gaps and errors have no segment.</summary>
    public ImmutableArray<WorksheetChartStackPoint?> GetStackedPoints(int seriesIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seriesIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(seriesIndex, Series.Length);
        if ((Chart.Series[seriesIndex].Combo?.Grouping ?? Chart.Grouping) == WorksheetChartGrouping.Standard)
            throw new InvalidOperationException("此系列未使用堆积方式。");
        return [.. WorksheetChartStacking.Calculate(this)[seriesIndex]];
    }

    internal bool IsVisible(WorksheetChartPoint value, WorksheetChartPoint? category) =>
        Chart.IncludeHiddenRows || !value.Hidden && category?.Hidden != true;

    /// <summary>Counts complete bubbles within the displayed axes, including hidden points only when requested.</summary>
    public int CountBubbles()
    {
        if (Chart.Kind != WorksheetChartKind.Bubble || Chart.Bubble?.ScalePercent == 0) return 0;
        int count = 0;
        foreach (var series in Series)
        {
            if (series.Categories is not { } x || series.BubbleSizes is not { } sizes) continue;
            int length = Math.Min(Math.Min(x.Points.Length, series.Values.Points.Length), sizes.Points.Length);
            for (int i = 0; i < length; i++)
            {
                var point = series.Values.Points[i];
                double? y = point.Value.Kind == FormulaValueKind.Number ? point.Value.Number :
                    point.Value.Kind == FormulaValueKind.Blank && Chart.Blanks == WorksheetChartBlankMode.Zero ? 0 : null;
                if (y.HasValue && x.Points[i].Value.Kind == FormulaValueKind.Number &&
                    (Chart.IncludeHiddenRows || !point.Hidden && !x.Points[i].Hidden) && AcceptsSize(sizes.Points[i]) &&
                    OnAxis(x.Points[i].Value.Number, Chart.Formatting?.CategoryAxis) && OnAxis(y.Value, Chart.Formatting?.ValueAxis))
                    count++;
            }
        }
        return count;

        static bool OnAxis(double value, WorksheetChartAxis? axis) =>
            (axis?.LogarithmicBase is null || value > 0) && !(value < axis?.Minimum || value > axis?.Maximum);
    }

    internal bool AcceptsSize(WorksheetChartPoint? point) => point is { Value.Kind: FormulaValueKind.Number } &&
        (Chart.IncludeHiddenRows || !point.Hidden) && (point.Value.Number > 0 || point.Value.Number < 0 && Chart.Bubble?.ShowNegative == true);
}

public static class WorksheetCharts
{
    public static bool SupportsStacking(this WorksheetChartKind kind) =>
        kind is WorksheetChartKind.Column or WorksheetChartKind.Bar or WorksheetChartKind.Line or WorksheetChartKind.Area;

    public static bool SupportsDataTable(this WorksheetChartKind kind) =>
        kind is WorksheetChartKind.Column or WorksheetChartKind.Bar or WorksheetChartKind.Line or
            WorksheetChartKind.Area or WorksheetChartKind.Combo;

    public static bool UsesNumericX(this WorksheetChartKind kind) => kind is WorksheetChartKind.Scatter or WorksheetChartKind.Bubble;

    /// <summary>Creates a chart from columns. Bubbles use a shared X column followed by pairs of Y and size columns.</summary>
    public static WorksheetChart FromSelection(WorkbookDocument workbook, Guid sheetId, CellRange range, WorksheetChartKind kind,
        string title, bool firstRowIsHeader = true, bool firstColumnIsCategories = true) =>
        FromSelection(workbook, sheetId, range, kind, title, firstRowIsHeader, firstColumnIsCategories, null);

    internal static WorksheetChart FromSelection(WorkbookDocument workbook, Guid sheetId, CellRange range, WorksheetChartKind kind,
        string title, bool firstRowIsHeader, bool firstColumnIsCategories, WorkbookCalculation? current)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        var sheet = workbook.Sheets.FirstOrDefault(item => item.Id == sheetId && !item.IsChartSheet) ??
            throw new ArgumentException("找不到图表所在的工作表。", nameof(sheetId));
        int first = range.Top + (firstRowIsHeader ? 1 : 0);
        int valueColumn = range.Left + (firstColumnIsCategories && range.Left != range.Right ? 1 : 0);
        int length = range.Bottom - first + 1;
        int count = range.Right - valueColumn + 1;
        bool hasCategories = valueColumn != range.Left;
        bool bubbles = kind == WorksheetChartKind.Bubble;
        if (bubbles)
        {
            if (!hasCategories || count < 2 || count % 2 != 0)
                throw new ArgumentException("气泡图的首列为 X 值，后续每两列依次为 Y 值和气泡大小。", nameof(range));
            count /= 2;
        }
        if (!range.Start.IsValid || !range.End.IsValid || length is < 1 or > WorkbookCharts.MaximumPoints ||
            count is < 1 or > WorkbookCharts.MaximumSeries || !Enum.IsDefined(kind))
            throw new ArgumentException("请选择至多 1,024 个数据点和 12 个系列的区域。", nameof(range));
        if (kind == WorksheetChartKind.Combo && count < 2)
            throw new ArgumentException("组合图至少需要两列数值。", nameof(range));
        if (kind == WorksheetChartKind.Radar && length < 3)
            throw new ArgumentException("雷达图至少需要三个类别。", nameof(range));
        if (kind == WorksheetChartKind.Scatter && !hasCategories)
            throw new ArgumentException("散点图需要一列横坐标和至少一列数值。", nameof(range));
        if (kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut && count != 1)
            throw new ArgumentException("饼图与环形图需要一个数据系列。", nameof(range));

        bool dateAxis = hasCategories && !kind.UsesNumericX() && kind is not (WorksheetChartKind.Radar or WorksheetChartKind.Pie or WorksheetChartKind.Doughnut) &&
            Enumerable.Range(first, length).Any(row => sheet.Cells.GetValueOrDefault(new CellAddress(row, range.Left))?.Style?.NumberFormat
                is CellNumberFormat.Date or CellNumberFormat.DateTime);
        var categories = hasCategories ? new WorksheetChartSource(SourceFormula(sheet.Name, range.Left, first, range.Bottom),
            dateAxis || kind.UsesNumericX() ? WorksheetChartDataKind.Numbers : WorksheetChartDataKind.Labels) : null;
        var calculation = !firstRowIsHeader ? null :
            ReferenceEquals(current?.SourceWorkbook, workbook) ? current : new WorkbookCalculation(workbook);
        var series = Enumerable.Range(0, count).Select(CreateSeries).ToImmutableArray();
        var chart = new WorksheetChart(Guid.NewGuid(), title, kind,
            new WorksheetChartAnchor(new WorksheetChartMarker(new CellAddress(range.Top, Math.Min(range.Right + 2, CellAddress.ColumnCount - 1)))),
            series, ShowLegend: count > 1 || kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut, DateAxis: dateAxis);
        if (!WorkbookCharts.Valid(chart)) throw new ArgumentException("图表标题或数据源无效。", nameof(title));
        return chart;

        WorksheetChartSeries CreateSeries(int index)
        {
            int column = valueColumn + index * (bubbles ? 2 : 1);
            string name = $"系列 {index + 1}";
            WorksheetChartSource? binding = null;
            if (calculation is not null)
            {
                var header = new CellAddress(range.Top, column);
                var value = calculation.Value(sheet.Id, header);
                var label = value.Display(sheet.Cells.GetValueOrDefault(header)?.Style, CultureInfo.InvariantCulture, workbook.DateSystem);
                if (value.Kind is not (FormulaValueKind.Blank or FormulaValueKind.Error) && label.Length is > 0 and <= 255)
                    name = label;
                binding = new WorksheetChartSource(SourceFormula(sheet.Name, column, range.Top, range.Top), WorksheetChartDataKind.Labels);
            }
            return new WorksheetChartSeries(Guid.NewGuid(), name, new WorksheetChartSource(SourceFormula(sheet.Name, column, first, range.Bottom)), categories, binding)
            {
                Combo = kind != WorksheetChartKind.Combo ? null : index == count - 1
                    ? new(WorksheetChartKind.Line, SecondaryAxis: true) : new(WorksheetChartKind.Column),
                BubbleSizes = bubbles ? new WorksheetChartSource(SourceFormula(sheet.Name, column + 1, first, range.Bottom)) : null
            };
        }
    }

    internal static string SourceFormula(string sheetName, int column, int start, int end)
    {
        string address = "$" + CellAddress.ColumnLabel(column) + "$";
        string from = address + (start + 1).ToString(CultureInfo.InvariantCulture);
        string to = address + (end + 1).ToString(CultureInfo.InvariantCulture);
        return "='" + sheetName.Replace("'", "''", StringComparison.Ordinal) + "'!" + from + (start == end ? "" : ":" + to);
    }
}

internal static class WorkbookCharts
{
    internal const int MaximumCharts = 128;
    internal const int MaximumChartsPerSheet = 32;
    internal const int MaximumSeries = 12;
    internal const int MaximumPoints = 1024;
    private const int MaximumCachedPoints = 131_072;
    private const long MaximumEmu = 2_147_483_647;

    internal static bool Valid(WorksheetChart chart, bool pivotImport = false)
    {
        bool pivot = chart.Pivot is not null || pivotImport;
        int maximumPoints = pivot ? WorkbookPivotCharts.MaximumPoints : MaximumPoints;
        int maximumSeries = pivot ? WorkbookPivotCharts.MaximumSeries : MaximumSeries;
        if (chart.Id == Guid.Empty || !ValidText(chart.Title, 255) || !Enum.IsDefined(chart.Kind) || !Enum.IsDefined(chart.Blanks) ||
            !ValidAnchor(chart.Anchor) ||
            chart.Series.IsDefault || !pivot && chart.Series.IsEmpty || chart.Series.Length > maximumSeries ||
            pivot && (chart.Kind.UsesNumericX() || chart.Kind == WorksheetChartKind.Combo) ||
            (chart.Kind == WorksheetChartKind.Combo
                ? chart.Series.Length < 2 || !chart.Series.Any(s => s?.Combo?.SecondaryAxis == false) ||
                    chart.Series.All(s => s?.Combo == chart.Series[0]?.Combo)
                : chart.Series.Any(s => s?.Combo is not null)) ||
            chart.Pivot is { } link && (!WorkbookPivotCharts.Valid(link) || chart.DateAxis) ||
            chart.Bubble is { } bubble && (chart.Kind != WorksheetChartKind.Bubble || bubble.ScalePercent is < 0 or > 300) ||
            !Enum.IsDefined(chart.RadarStyle) || chart.Kind != WorksheetChartKind.Radar && chart.RadarStyle != WorksheetRadarStyle.Standard ||
            (chart.Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut && chart.Series.Length > 1) ||
            (chart.DateAxis && (chart.Kind.UsesNumericX() || chart.Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut or WorksheetChartKind.Radar)) ||
            !ChartFormattingRules.Valid(chart) || !WorksheetChartStacking.Valid(chart))
            return false;
        var seriesIds = new HashSet<Guid> { chart.Id };
        return chart.Series.All(series => series is not null && series.Id != Guid.Empty && seriesIds.Add(series.Id) &&
            (chart.Kind != WorksheetChartKind.Combo ||
                series.Combo?.Kind is WorksheetChartKind.Column or WorksheetChartKind.Line or WorksheetChartKind.Area) &&
            ValidText(series.Name, 255) && series.Values is { Kind: WorksheetChartDataKind.Numbers } && ValidSource(series.Values, maximumPoints) &&
            (series.Categories is null || ValidSource(series.Categories, maximumPoints)) &&
            (series.NameSource is null || ValidSource(series.NameSource, 1)) &&
            (chart.Kind == WorksheetChartKind.Bubble
                ? series.BubbleSizes is { Kind: WorksheetChartDataKind.Numbers } sizes && ValidSource(sizes, maximumPoints)
                : series.BubbleSizes is null) &&
            (!(chart.DateAxis || chart.Kind.UsesNumericX()) ||
                series.Categories is { Kind: WorksheetChartDataKind.Numbers }));

    }

    internal static bool ValidAnchor(WorksheetChartAnchor? anchor)
    {
        return anchor is not null && ValidMarker(anchor.From) && Enum.IsDefined(anchor.Behavior) &&
            (anchor.Absolute is not { } point || anchor.To is null && point.X is >= 0 and <= MaximumSheetPosition &&
                point.Y is >= 0 and <= MaximumSheetPosition) &&
            (anchor.To is { } to ? ValidMarker(to) && Positive(anchor.From.Cell.Column, anchor.From.ColumnOffset, to.Cell.Column, to.ColumnOffset) &&
                Positive(anchor.From.Cell.Row, anchor.From.RowOffset, to.Cell.Row, to.RowOffset)
                : anchor.Width is >= 1 and <= MaximumEmu && anchor.Height is >= 1 and <= MaximumEmu);

        static bool Positive(int first, long start, int last, long end) => last > first || last == first && end > start;
        static bool ValidMarker(WorksheetChartMarker marker) => marker.Cell.IsValid &&
            marker.ColumnOffset is >= 0 and <= MaximumEmu && marker.RowOffset is >= 0 and <= MaximumEmu;
    }

    private const long MaximumSheetPosition = 10_000_000_000_000;

    internal static void Validate(ImmutableArray<Worksheet> sheets)
    {
        var ids = new HashSet<Guid>();
        int cacheCount = 0;
        foreach (var sheet in sheets)
        {
            if (sheet.Charts.IsDefault || sheet.Charts.Length > MaximumChartsPerSheet)
                throw new InvalidDataException("工作表图表数量超出支持范围。");
            foreach (var chart in sheet.Charts)
                if (chart is null || !Valid(chart) || !ids.Add(chart.Id) || ids.Count > MaximumCharts ||
                    (cacheCount += chart.Series.Sum(CacheCount)) > MaximumCachedPoints)
                    throw new InvalidDataException("工作簿图表或图表缓存超出支持范围。");
        }
    }

    private static bool ValidSource(WorksheetChartSource source, int maximumPoints) => Enum.IsDefined(source.Kind) &&
        (source.Formula is null || source.Formula.StartsWith('=') && source.Formula.Length > 1 &&
            ValidText(source.Formula, WorkbookNames.MaximumFormulaLength)) &&
        ValidText(source.FormatCode, 255) && !source.Cache.IsDefault && source.Cache.Length <= maximumPoints &&
        source.Cache.All(point => Enum.IsDefined(point.Kind) && double.IsFinite(point.Number) &&
            (point.Text is null || ValidText(point.Text, 32_767)));

    private static bool ValidText(string? text, int maximum)
    {
        if (text is null || text.Length > maximum) return false;
        try { XmlConvert.VerifyXmlChars(text); return true; }
        catch (XmlException) { return false; }
    }

    internal static WorkbookDocument PreserveLostSources(WorkbookDocument before, WorkbookDocument after)
    {
        if (ReferenceEquals(before, after) || after.Sheets.All(sheet => sheet.Charts.IsEmpty)) return after;
        var sheets = after.Sheets;
        var previous = before.Sheets.SelectMany(sheet => sheet.Charts.Select(chart => (ChartId: chart.Id, SheetId: sheet.Id, Chart: chart)))
            .ToDictionary(entry => entry.ChartId);
        int remaining = MaximumCachedPoints - sheets.SelectMany(sheet => sheet.Charts).SelectMany(chart => chart.Series).Sum(CacheCount);
        var oldCalculation = new WorkbookCalculation(before);
        var newCalculation = new WorkbookCalculation(after);
        for (int i = 0; i < sheets.Length; i++)
        {
            var sheet = sheets[i];
            var charts = sheet.Charts;
            for (int j = 0; j < charts.Length; j++)
            {
                var chart = charts[j];
                if (!previous.TryGetValue(chart.Id, out var old)) continue;
                var series = chart.Series;
                for (int k = 0; k < series.Length; k++)
                {
                    var item = series[k];
                    var prior = old.Chart.Series.FirstOrDefault(value => value.Id == item.Id);
                    if (prior is null) continue;
                    var restored = item with
                    {
                        Values = Cache(prior.Values, item.Values, MaximumPoints)!,
                        Categories = Cache(prior.Categories, item.Categories, MaximumPoints),
                        BubbleSizes = Cache(prior.BubbleSizes, item.BubbleSizes, MaximumPoints),
                        NameSource = Cache(prior.NameSource, item.NameSource, 1)
                    };
                    if (restored != item) series = series.SetItem(k, restored);
                }
                if (series != chart.Series) charts = charts.SetItem(j, chart with { Series = series });

                WorksheetChartSource? Cache(WorksheetChartSource? source, WorksheetChartSource? next, int maximum)
                {
                    if (source?.Formula is null || next?.Formula is null || newCalculation.HasChartSource(sheet.Id, next, maximum))
                        return next;
                    var vector = oldCalculation.ReadChartSource(old.SheetId, source, maximum);
                    if (vector.Warning is not null || vector.Points.Length > remaining + next.Cache.Length) return next;
                    remaining += next.Cache.Length - vector.Points.Length;
                    return next with { Cache = vector.Points.Select(point => point.Value).ToImmutableArray(), FormatCode = vector.FormatCode };
                }
            }
            if (charts != sheet.Charts) sheets = sheets.SetItem(i, sheet with { Charts = charts });
        }
        return sheets == after.Sheets ? after : after with { Sheets = sheets };
    }

    private static int CacheCount(WorksheetChartSeries value) => value.Values.Cache.Length + (value.Categories?.Cache.Length ?? 0) +
        (value.NameSource?.Cache.Length ?? 0) + (value.BubbleSizes?.Cache.Length ?? 0);

    internal static Worksheet RewriteSources(Worksheet sheet, Func<string, string> change)
    {
        var charts = sheet.Charts;
        for (int index = 0; index < charts.Length; index++)
        {
            var chart = charts[index];
            var series = chart.Series;
            for (int item = 0; item < series.Length; item++)
            {
                var original = series[item];
                var updated = original with
                {
                    Values = Rewrite(original.Values)!, Categories = Rewrite(original.Categories), NameSource = Rewrite(original.NameSource),
                    BubbleSizes = Rewrite(original.BubbleSizes)
                };
                if (updated != original) series = series.SetItem(item, updated);
            }
            if (series != chart.Series) charts = charts.SetItem(index, chart with { Series = series });
        }
        return charts == sheet.Charts ? sheet : sheet with { Charts = charts };

        WorksheetChartSource? Rewrite(WorksheetChartSource? source)
        {
            if (source?.Formula is not { } formula) return source;
            string updated = change(formula);
            return updated == formula ? source : source with { Formula = updated };
        }
    }

    internal static Worksheet Rebase(Worksheet source, Worksheet sheet, WorksheetStructureChange change)
    {
        var charts = sheet.Charts;
        WorksheetGridLayout? before = null, after = null;
        for (int index = 0; index < charts.Length; index++)
        {
            var chart = charts[index];
            var anchor = RebaseAnchor(chart.Anchor, source, sheet, change, ref before, ref after);
            if (anchor != chart.Anchor) charts = charts.SetItem(index, chart with { Anchor = anchor });
        }
        return PreserveAnchorGeometry(source, charts == sheet.Charts ? sheet : sheet with { Charts = charts });
    }

    internal static WorksheetChartAnchor RebaseAnchor(WorksheetChartAnchor original, Worksheet source, Worksheet sheet,
        WorksheetStructureChange change, ref WorksheetGridLayout? before, ref WorksheetGridLayout? after)
    {
        if (original.Absolute is not null || original.To is not null && original.Behavior == WorksheetChartAnchorBehavior.Fixed)
            return original;
        var from = Move(original.From);
        if (original.To is { } end && change.Reorder is { } rotation &&
            !rotation.IsTranslation(change.Coordinate(original.From.Cell), change.Coordinate(end.Cell)))
        {
            var bounds = (before ??= new(source)).ChartBounds(original);
            return WithMeasuredExtent(original with { From = from }, after ??= new(sheet), bounds.Width, bounds.Height);
        }
        var anchor = original with { From = from, To = original.To is { } to ? Move(to) : null };
        if (anchor.To is { } rebased &&
            (rebased.Cell.Row == anchor.From.Cell.Row && rebased.RowOffset <= anchor.From.RowOffset ||
             rebased.Cell.Column == anchor.From.Cell.Column && rebased.ColumnOffset <= anchor.From.ColumnOffset))
            anchor = anchor with { To = null };
        return anchor;

        WorksheetChartMarker Move(WorksheetChartMarker marker)
        {
            int? position = change.MoveCoordinate(change.Coordinate(marker.Cell));
            if (position is null && change.Insert)
                throw new InvalidOperationException("插入会将对象锚点移出工作表边界。");
            return marker with { Cell = change.At(marker.Cell, position ?? change.Index) };
        }
    }

    internal static WorksheetChartAnchor WithMeasuredExtent(WorksheetChartAnchor anchor, WorksheetGridLayout layout, double width, double height)
    {
        var (x, y) = layout.MarkerPosition(anchor.From);
        var adjusted = anchor with { To = layout.MarkerAt(x + width, y + height) };
        return ValidAnchor(adjusted) ? adjusted : anchor with
        {
            To = null,
            Width = Math.Clamp(WorksheetGridLayout.Emus(width), 1, MaximumEmu),
            Height = Math.Clamp(WorksheetGridLayout.Emus(height), 1, MaximumEmu)
        };
    }

    internal static Worksheet PreserveAnchorGeometry(Worksheet before, Worksheet after)
    {
        if (!after.Charts.Any(chart => chart.Anchor.To is not null && chart.Anchor.Behavior != WorksheetChartAnchorBehavior.MoveAndResize))
            return after;
        var old = new WorksheetGridLayout(before);
        var next = new WorksheetGridLayout(after);
        var charts = after.Charts;
        for (int i = 0; i < charts.Length; i++)
        {
            var chart = charts[i];
            if (chart.Anchor.To is null || chart.Anchor.Behavior == WorksheetChartAnchorBehavior.MoveAndResize) continue;
            var prior = before.Charts.FirstOrDefault(item => item.Id == chart.Id);
            if (prior is null) continue;
            var anchor = ResizeAnchor(prior.Anchor, chart.Anchor, old, next);
            var updated = chart with { Anchor = anchor };
            if (!Valid(updated)) throw new InvalidOperationException("更改后图表超出锚点坐标范围。");
            if (updated != chart) charts = charts.SetItem(i, updated);
        }
        return charts == after.Charts ? after : after with { Charts = charts };
    }

    internal static WorksheetChartAnchor ResizeAnchor(WorksheetChartAnchor original, WorksheetChartAnchor target,
        WorksheetGridLayout previousGrid, WorksheetGridLayout currentGrid)
    {
        if (target.To is null || target.Behavior == WorksheetChartAnchorBehavior.MoveAndResize) return target;
        var bounds = previousGrid.ChartBounds(original);
        if (bounds.Width <= 0 || bounds.Height <= 0) return target;
        bool fixedPosition = target.Behavior == WorksheetChartAnchorBehavior.Fixed;
        var start = fixedPosition ? currentGrid.MarkerAt(bounds.X, bounds.Y) : target.From;
        var (x, y) = fixedPosition ? (bounds.X, bounds.Y) : currentGrid.MarkerPosition(start);
        return target with { From = start, To = currentGrid.MarkerAt(x + bounds.Width, y + bounds.Height) };
    }
}

public sealed partial class WorkbookCalculation
{
    /// <summary>Projects a chart for the current workbook without modifying its stored OOXML caches.</summary>
    public WorksheetChartProjection CalculateChart(Guid sheetId, WorksheetChart chart)
    {
        ArgumentNullException.ThrowIfNull(chart);
        if (!_sheets.TryGetValue(sheetId, out var sheet)) throw new ArgumentException("找不到图表所在的工作表。", nameof(sheetId));
        if (!WorkbookCharts.Valid(chart)) throw new InvalidDataException("图表模型无效。");
        lock (_gate)
        {
            EnsureSpillPlan();
            _remaining = EvaluationBudget;
            int maximumPoints = chart.Pivot is null ? WorkbookCharts.MaximumPoints : WorkbookPivotCharts.MaximumPoints;
            var series = chart.Series.Select(item =>
            {
                var name = item.NameSource is { } nameSource ? ChartVector(sheet, nameSource, maximumLength: 1) : null;
                string title = name?.Points.FirstOrDefault()?.Value.Display(culture: CultureInfo.InvariantCulture) ?? "";
                var values = ChartVector(sheet, item.Values, maximumPoints);
                var categories = item.Categories is { } category ? ChartVector(sheet, category, maximumPoints) : null;
                var sizes = item.BubbleSizes is { } size ? ChartVector(sheet, size, maximumPoints) : null;
                bool uneven = sizes is not null &&
                    (sizes.Points.Length != values.Points.Length || categories?.Points.Length != values.Points.Length);
                return new WorksheetChartSeriesProjection(title.Length != 0 ? title : item.Name, values, categories,
                    uneven ? "气泡图各列长度不同，仅绘制坐标和大小齐全的数据点。" : name?.Warning)
                    { BubbleSizes = sizes };
            }).ToImmutableArray();
            return new WorksheetChartProjection(chart, series, DateSystem);
        }
    }

    private WorksheetChartVector ChartVector(Worksheet context, WorksheetChartSource source, int maximumLength)
    {
        if (source.Formula is null) return Cached(warning: null);
        var resolved = ResolveChartArea(context, source.Formula);
        if (resolved.Area is not { IsVector: true } area || area.Length > maximumLength)
            return Cached(AreaWarning(resolved.Error));
        var origin = area.Sheet is { } name ? _names.GetValueOrDefault(name) : context;
        if (origin is null || origin.IsChartSheet) return Cached("找不到数据工作表。");
        int remaining = _remaining;
        var visibility = GetRowVisibility(origin.Id);
        var columns = GetColumnVisibility(origin.Id);
        _remaining = remaining;
        if (!visibility.IsComplete) return Cached("数据源的筛选超出计算预算。");

        var points = ImmutableArray.CreateBuilder<WorksheetChartPoint>(area.Length);
        string formatCode = source.FormatCode;
        bool hasFormat = false;
        for (int index = 0; index < area.Length; index++)
        {
            var address = new CellAddress(area.Range.Top + (area.Rows == 1 ? 0 : index),
                area.Range.Left + (area.Rows == 1 ? index : 0));
            var style = origin.Cells.GetValueOrDefault(address)?.Style;
            string? customCode = style is { NumberFormatCode: not null } or { BuiltInNumberFormatId: not null }
                ? WorksheetNumberFormatting.GetCode(style) : null;
            if (!hasFormat && style is not null && (customCode is not null || style.NumberFormat != CellNumberFormat.General))
            {
                hasFormat = true;
                formatCode = customCode is { Length: <= 255 } ? customCode : ChartNumberFormatting.SourceCode(style.NumberFormat);
            }
            var value = EvaluateCell(origin, address);
            if (value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" })
                return Cached("数据源超出计算预算。");
            if (source.Kind == WorksheetChartDataKind.Labels && value.Kind is not (FormulaValueKind.Error or FormulaValueKind.Blank))
                value = FormulaValue.String(value.Display(style, CultureInfo.InvariantCulture, DateSystem));
            points.Add(new WorksheetChartPoint(value, !visibility.IsVisible(address.Row) || !columns.IsVisible(address.Column),
                style?.NumberFormat ?? CellNumberFormat.General) { SourceFormatCode = customCode });
        }
        return new WorksheetChartVector(points.MoveToImmutable(), formatCode);

        WorksheetChartVector Cached(string? warning) => new(
            source.Cache.Select(value => new WorksheetChartPoint(value, Hidden: false)).ToImmutableArray(), source.FormatCode,
            UsesCache: warning is not null && !source.Cache.IsEmpty, Warning: warning);

        static string AreaWarning(FormulaValue error) => error.Kind == FormulaValueKind.Error
            ? $"无法读取数据引用（{error.Text}）。" : "数据源须是一行或一列，且在图表数据预算内。";
    }

    internal WorksheetChartVector ReadChartSource(Guid sheetId, WorksheetChartSource source, int maximumLength)
    {
        lock (_gate)
        {
            _remaining = EvaluationBudget;
            return ChartVector(_sheets[sheetId], source, maximumLength);
        }
    }

    internal bool HasChartSource(Guid sheetId, WorksheetChartSource source, int maximum)
    {
        if (source.Formula is null) return false;
        lock (_gate)
        {
            _remaining = EvaluationBudget;
            return ResolveChartArea(_sheets[sheetId], source.Formula).Area is { IsVector: true } area && area.Length <= maximum;
        }
    }

    private AreaResult ResolveChartArea(Worksheet context, string formula)
    {
        try { return Function.ResolveArea(new FormulaParser(formula[1..]).Parse(), new Evaluation(this, context)); }
        catch (FormulaSyntaxException) { return AreaResult.Failure("#PARSE!"); }
    }
}
