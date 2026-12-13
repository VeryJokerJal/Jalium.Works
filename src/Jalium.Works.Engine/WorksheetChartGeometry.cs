using System.Globalization;

namespace Jalium.Works.Engine;

public enum WorksheetChartPaint { Ink, Muted, Rule, SeriesOne, SeriesTwo, SeriesThree, SeriesFour, SeriesFive, SeriesSix }
public enum WorksheetChartTextAlignment { Left, Center, Right }
public readonly record struct ChartBrush(WorksheetChartPaint Paint, byte Alpha = 255)
{
    public string? CustomColor { get; init; }
}
public readonly record struct ChartPen(ChartBrush Brush, double Thickness);
public readonly record struct ChartPoint(double X, double Y);
public readonly record struct ChartRect(double X, double Y, double Width, double Height)
{
    public double Left => X;
    public double Top => Y;
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

/// <summary>Drawing backend for chart geometry in logical pixels before page or viewport scaling.</summary>
public interface IWorksheetChartDrawing
{
    void PushClip(ChartRect bounds);
    void PopClip();
    void DrawLine(ChartPen pen, ChartPoint first, ChartPoint last);
    void DrawRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds);
    void DrawRoundedRectangle(ChartBrush brush, ChartPen? pen, ChartRect bounds, double radiusX, double radiusY);
    void DrawEllipse(ChartBrush brush, ChartPen? pen, ChartPoint center, double radiusX, double radiusY);
    void DrawPolygon(IList<ChartPoint> points, ChartBrush fill);
    void DrawText(string text, ChartRect bounds, double size, ChartBrush brush, bool bold, WorksheetChartTextAlignment alignment);
}

/// <summary>The same chart marks, axes and label placement used by the editor and fixed-page output.</summary>
public sealed partial class WorksheetChartGeometry
{
    private readonly double ActualWidth, ActualHeight;
    private readonly CultureInfo culture;
    private readonly SlideChart? slideChart;
    private readonly Func<SlideAnimationPart, IDisposable?>? beginPart;
    private static readonly SlideAnimationPart ChartBackground = new(SlideAnimationPartKind.ChartBackground);
    private static readonly ChartBrush Ink = new(WorksheetChartPaint.Ink);
    private static readonly ChartBrush Muted = new(WorksheetChartPaint.Muted);
    private static readonly ChartBrush Rule = new(WorksheetChartPaint.Rule);

    private WorksheetChartGeometry(double width, double height, CultureInfo culture, SlideChart? slideChart = null,
        Func<SlideAnimationPart, IDisposable?>? beginPart = null)
    {
        ActualWidth = width;
        ActualHeight = height;
        this.culture = culture;
        this.slideChart = slideChart;
        this.beginPart = beginPart;
    }

    private static readonly CellStyle DateLabel = new(NumberFormat: CellNumberFormat.Date);

    /// <summary>Draws a chart at its full logical extent. Callers clip independently without reflowing the chart.</summary>
    public static void Draw(IWorksheetChartDrawing context, WorksheetChartProjection projection, double width, double height,
        CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(projection);
        if (width < 120 || height < 120) return;
        var geometry = new WorksheetChartGeometry(width, height, culture ?? CultureInfo.CurrentCulture);
        geometry.DrawCore(context, projection);
    }

    internal static void Draw(IWorksheetChartDrawing context, SlideChart chart, WorksheetChartProjection projection,
        double width, double height, CultureInfo? culture, Func<SlideAnimationPart, IDisposable?>? beginPart = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var geometry = new WorksheetChartGeometry(width, height, culture ?? CultureInfo.CurrentCulture, chart, beginPart);
        geometry.DrawCore(context, projection);
    }

    private void DrawCore(IWorksheetChartDrawing context, WorksheetChartProjection projection)
    {
        context.PushClip(new ChartRect(0, 0, ActualWidth, ActualHeight));
        ChartBrush[] palette = [new(WorksheetChartPaint.SeriesOne), new(WorksheetChartPaint.SeriesTwo), new(WorksheetChartPaint.SeriesThree),
            new(WorksheetChartPaint.SeriesFour), new(WorksheetChartPaint.SeriesFive), new(WorksheetChartPaint.SeriesSix)];
        if (projection.Chart.Title.Length > 0)
            using (beginPart?.Invoke(ChartBackground))
                Text(context, projection.Chart.Title, new ChartRect(16, 12, ActualWidth - 32, 24), 15, Ink, bold: true);
        bool legend = projection.Chart.ShowLegend;
        var format = slideChart is null ? projection.Chart.Formatting : null;
        var legendPosition = format?.LegendPosition ?? WorksheetChartLegendPosition.Bottom;
        double top = projection.Chart.Title.Length > 0 ? 49 : 18;
        double bottom = ActualHeight - (legend && legendPosition == WorksheetChartLegendPosition.Bottom ? 49 : 27);
        if (legend && legendPosition == WorksheetChartLegendPosition.Top) top += 25;
        double gutter = legend && legendPosition is WorksheetChartLegendPosition.Left or WorksheetChartLegendPosition.Right
            ? Math.Min(126, ActualWidth * .3) : 0;
        double leftGutter = legendPosition == WorksheetChartLegendPosition.Left ? gutter : 0;
        bool horizontal = projection.Chart.Kind == WorksheetChartKind.Bar;
        string yTitle = (horizontal ? slideChart?.CategoryAxisTitle ?? format?.CategoryAxis?.Title
            : slideChart?.ValueAxisTitle ?? format?.ValueAxis?.Title) ?? "";
        string xTitle = (horizontal ? slideChart?.ValueAxisTitle ?? format?.ValueAxis?.Title
            : slideChart?.CategoryAxisTitle ?? format?.CategoryAxis?.Title) ?? "";
        bool dual = projection.Chart.HasSecondaryAxis;
        string rightTitle = format?.SecondaryValueAxis?.Title ?? "";
        if (yTitle.Length > 0 || rightTitle.Length > 0)
        {
            using (beginPart?.Invoke(ChartBackground))
            {
                double width = Math.Max(1, (ActualWidth - 16 - gutter) / (dual ? 2 : 1));
                if (yTitle.Length > 0)
                    Text(context, yTitle, new ChartRect(8 + leftGutter, top, width, 16), 10, Muted, bold: true);
                if (rightTitle.Length > 0)
                    Text(context, rightTitle, new ChartRect(8 + leftGutter + width, top, width, 16), 10, Muted,
                        bold: true, alignment: WorksheetChartTextAlignment.Right);
            }
            top += dual ? 25 : 17;
        }
        if (xTitle.Length > 0)
        {
            using (beginPart?.Invoke(ChartBackground))
                Text(context, xTitle, new ChartRect(16, bottom + 4, ActualWidth - 32, 16), 10, Muted, bold: true,
                    alignment: WorksheetChartTextAlignment.Center);
            bottom -= 17;
        }
        double margin = ValueMargin(dual);
        var plot = new ChartRect(margin + leftGutter, top, Math.Max(1, ActualWidth - (dual ? margin * 2 : 71) - gutter),
            Math.Max(1, bottom - top));
        var rows = ReadRows(projection);
        var table = format?.DataTable is { } options
            ? ArrangeDataTable(projection, options, leftGutter, gutter, ref plot) : null;
        bool pie = projection.Chart.Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut;
        bool drawn = pie ? DrawPie(context, projection, rows, palette, plot) :
            projection.Chart.Kind == WorksheetChartKind.Radar
                ? DrawRadar(context, projection, rows, palette, new(8 + leftGutter, top, ActualWidth - 16 - gutter, bottom - top + 12))
                : DrawCartesian(context, projection, rows, palette, plot, table?.Aligned == true);
        using (beginPart?.Invoke(ChartBackground))
        {
            if (!drawn)
                Text(context, projection.HasWarnings ? "数据源不可用" :
                    projection.Chart.Kind == WorksheetChartKind.Radar && VisibleIndices(rows).Length < 3
                        ? "雷达图至少需要三个可见类别" : "没有可绘制的数据",
                    new ChartRect(14, table is null ? ActualHeight * .45 : plot.Top + plot.Height / 2 - 11, ActualWidth - 28, 22), 12, Muted, alignment: WorksheetChartTextAlignment.Center);
            if (table is not null) DrawDataTable(context, projection.Chart, palette, table);
            if (legend && !pie)
                DrawLegend(context, projection.Series.Select((series, index) => (series.Name, SeriesBrush(projection.Chart, palette, index))),
                    legendPosition, projection.Chart.Title.Length > 0, projection.Chart);
        }
        context.PopClip();
    }

    private ChartDatum?[][] ReadRows(WorksheetChartProjection projection)
    {
        var result = new ChartDatum?[projection.Series.Length][];
        var stacks = projection.Chart.HasStackedSeries ? WorksheetChartStacking.Calculate(projection) : null;
        bool xNumeric = projection.Chart.DateAxis || projection.Chart.Kind.UsesNumericX();
        for (int s = 0; s < result.Length; s++)
        {
            var item = projection.Series[s];
            var values = item.Values.Points;
            var category = item.Categories?.Points ?? [];
            var sizes = item.BubbleSizes?.Points ?? [];
            var row = result[s] = new ChartDatum?[values.Length];
            for (int i = 0; i < row.Length; i++)
            {
                var value = values[i];
                var label = i < category.Length ? category[i] : null;
                var size = i < sizes.Length ? sizes[i] : null;
                if (!projection.IsVisible(value, label))
                    continue;
                if (projection.Chart.Kind == WorksheetChartKind.Bubble && !projection.AcceptsSize(size))
                    continue;
                double? y = value.Value.Kind == FormulaValueKind.Number ? value.Value.Number :
                    value.Value.Kind == FormulaValueKind.Blank && projection.Chart.Blanks == WorksheetChartBlankMode.Zero ? 0 : null;
                double? x = !xNumeric ? i : label?.Value.Kind == FormulaValueKind.Number ? label.Value.Number : null;
                string name = label is not null ? label.Value.Display(projection.Chart.DateAxis ? DateLabel : null, culture, projection.DateSystem) : "";
                if (name.Length == 0) name = (i + 1).ToString(culture);
                row[i] = new ChartDatum(x, y, name, value.SourceFormat, label?.SourceFormat, size, value.SourceFormatCode, stacks?[s]?[i]);
            }
        }
        return result;
    }

    // Reserve a full percentage label (including a culture-specific space) on narrow desktop previews.
    private double ValueMargin(bool dual) => dual
        ? Math.Min(ActualWidth * .24, Math.Clamp(ActualWidth * .18, 66, 78)) : 52;

    private bool DrawCartesian(IWorksheetChartDrawing context, WorksheetChartProjection projection, ChartDatum?[][] rows,
        ChartBrush[] palette, ChartRect plot, bool tableHeaders)
    {
        var chart = projection.Chart;
        bool bar = chart.Kind == WorksheetChartKind.Bar;
        bool combo = chart.Kind == WorksheetChartKind.Combo;
        bool Right(int index) => chart.Series[index].Combo?.SecondaryAxis == true;
        WorksheetChartKind Kind(int index) => chart.Series[index].Combo?.Kind ?? chart.Kind;
        var indices = Enumerable.Range(0, rows.Length);
        int columns = 0;
        var clusters = new int[rows.Length];
        int leftStack = -1, rightStack = -1;
        foreach (int i in indices)
        {
            if (!bar && Kind(i) != WorksheetChartKind.Column) continue;
            if ((chart.Series[i].Combo?.Grouping ?? chart.Grouping) == WorksheetChartGrouping.Standard)
                clusters[i] = columns++;
            else
            {
                ref int stack = ref (Right(i) ? ref rightStack : ref leftStack);
                if (stack < 0) stack = columns++;
                clusters[i] = stack;
            }
        }
        bool scatter = chart.Kind.UsesNumericX();
        bool bubble = chart.Kind == WorksheetChartKind.Bubble;
        bool xNumeric = scatter || chart.DateAxis;
        var format = slideChart is null ? chart.Formatting : null;
        var labelsFormat = format?.DataLabels;
        var valueOptions = format?.ValueAxis;
        var categoryOptions = format?.CategoryAxis;
        int[] visible = VisibleIndices(rows);
        var xValues = new List<double>();
        var yValues = new List<double>();
        var rightValues = new List<double>();
        foreach (int i in indices)
        {
            var target = Right(i) ? rightValues : yValues;
            bool logarithmic = chart.ValueAxisFor(i)?.LogarithmicBase is not null;
            foreach (var point in rows[i])
            {
                if (point is not { X: { } x, Y: { } y } ||
                    categoryOptions?.LogarithmicBase is not null && x <= 0 || logarithmic && y <= 0) continue;
                target.Add(point.Stack?.End ?? y);
                xValues.Add(x);
            }
        }
        if (xValues.Count == 0 || visible.Length == 0) return false;
        if (bar)
        {
            double left = plot.Left - 52 + Math.Min(112, ActualWidth * .25);
            plot = new ChartRect(left, plot.Top, Math.Max(1, plot.Right - left + 1), plot.Height);
        }
        var analysis = AnalyzeSeries(chart, rows, visible, xNumeric);
        bool hasPrimary = yValues.Count != 0, hasRight = rightValues.Count != 0;
        foreach (int i in indices)
            (Right(i) ? rightValues : yValues).AddRange(analysis[i].Extents);
        bool percentLeft = chart.PercentAxis(false), percentRight = chart.PercentAxis(true);
        if (percentLeft) IncludePercentRange(yValues);
        if (percentRight) IncludePercentRange(rightValues);
        var oldY = AxisScale.For(yValues, includeZero: !scatter);
        var oldX = AxisScale.For(xValues, includeZero: false);
        double radius = bubble ? Math.Min(plot.Width, plot.Height) * .105 * (chart.Bubble?.ScalePercent ?? 100) / 100 : 0;
        var yAxis = slideChart is null || chart.HasStackedSeries ? ChartNumericAxis.Create(yValues,
            PercentTicks(valueOptions, percentLeft, yValues), includeZero: !scatter,
            inset: radius / plot.Height, decimalTicks: bubble || combo || chart.HasStackedSeries) : null;
        var rightOptions = format?.SecondaryValueAxis;
        var rightAxis = hasRight ? ChartNumericAxis.Create(rightValues,
            PercentTicks(rightOptions, percentRight, rightValues), includeZero: true, decimalTicks: true) : null;
        double xInset = (combo || chart.HasStackedSeries) && columns > 0 ? Math.Min(.36, .5 / visible.Length) : radius / plot.Width;
        var xAxis = slideChart is null && xNumeric ? ChartNumericAxis.Create(xValues, categoryOptions, includeZero: false,
            inset: xInset, decimalTicks: bubble) : null;
        var majorGrid = new ChartPen(Rule, 1);
        var minorGrid = new ChartPen(Rule with { Alpha = 120 }, .7);
        double marginForTicks = ValueMargin(chart.HasSecondaryAxis);
        var yTicks = yAxis?.MajorTicks ?? [.. Enumerable.Range(0, 5).Select(tick => new ChartAxisTick(oldY.ValueAt(tick / 4d), tick / 4d))];
        var yReference = projection.Series.Where((_, i) => !Right(i)).FirstOrDefault()?.Values;
        var rightReference = projection.Series.Where((_, i) => Right(i)).FirstOrDefault()?.Values;
        var xReference = projection.Series.FirstOrDefault()?.Categories;
        using (beginPart?.Invoke(ChartBackground))
        {
            if (hasPrimary)
                foreach (var tick in yAxis?.MinorTicks ?? []) DrawValueGrid(tick.Position, minorGrid);
            double lastLeft = double.NegativeInfinity;
            foreach (var tick in yTicks)
            {
                if (!hasPrimary) break;
                double fraction = tick.Position;
                if (valueOptions?.MajorGridlines != false) DrawValueGrid(fraction, majorGrid);
                if (valueOptions?.ShowTickLabels == false ||
                    (combo || chart.HasStackedSeries) &&
                    Math.Abs(lastLeft - fraction) * (bar ? plot.Width : plot.Height) < (bar ? 43 : 14)) continue;
                lastLeft = fraction;
                string text = ValueLabel(tick.Value, percentLeft, valueOptions, yReference);
                if (bar)
                {
                    double x = plot.Left + plot.Width * fraction;
                    Text(context, text, new ChartRect(x - 28, plot.Bottom + 4, 56, 16), 10, Muted, alignment: WorksheetChartTextAlignment.Center);
                }
                else
                {
                    double y = plot.Bottom - plot.Height * fraction;
                    Text(context, text, new ChartRect(plot.Left - marginForTicks + 4, y - 8, marginForTicks - 11, 16), 10, Muted, alignment: WorksheetChartTextAlignment.Right);
                }
            }
            if (rightAxis is not null)
            {
                foreach (var tick in rightAxis.MinorTicks) DrawValueGrid(tick.Position, minorGrid);
                double lastRight = double.NegativeInfinity;
                foreach (var tick in rightAxis.MajorTicks)
                {
                    if (rightOptions?.MajorGridlines == true) DrawValueGrid(tick.Position, majorGrid);
                    if (rightOptions?.ShowTickLabels == false || Math.Abs(lastRight - tick.Position) * plot.Height < 14) continue;
                    lastRight = tick.Position;
                    string text = ValueLabel(tick.Value, percentRight, rightOptions, rightReference);
                    double y = plot.Bottom - plot.Height * tick.Position;
                    Text(context, text, new ChartRect(plot.Right + 7, y - 8, marginForTicks - 11, 16), 10, Muted);
                }
            }
            foreach (var tick in xAxis?.MinorTicks ?? []) DrawCategoryGrid(tick.Position, minorGrid);
            if (categoryOptions?.MajorGridlines == true)
            {
                if (xAxis is not null)
                    foreach (var tick in xAxis.MajorTicks) DrawCategoryGrid(tick.Position, majorGrid);
                else
                    for (int index = 0; index < visible.Length; index += Math.Max(1, visible.Length / 24))
                        DrawCategoryGrid(CategorySlot(index), majorGrid);
            }
        }

        double spacing = (bar ? plot.Height : plot.Width) / visible.Length;
        context.PushClip(plot);
        if (bubble) DrawBubbles(context, chart, rows, palette, plot, radius, ProjectX, ProjectPrimaryY);
        // Paint fills behind columns and strokes, without changing the legend, color or series identity.
        var order = combo ? indices.OrderBy(i => Kind(i) switch
        {
            WorksheetChartKind.Area => 0, WorksheetChartKind.Column => 1, _ => 2
        }) : indices;
        foreach (int s in order)
        {
            if (Right(s) ? !hasRight : !hasPrimary) continue;
            var axis = Right(s) ? rightAxis : yAxis;
            double ProjectY(double value) => axis?.Project(value) ?? oldY.Project(value);
            double zero = axis?.Baseline ?? oldY.Project(0);
            var kind = Kind(s);
            bool column = kind == WorksheetChartKind.Column;
            int cluster = clusters[s];
            bool stacked = (chart.Series[s].Combo?.Grouping ?? chart.Grouping) != WorksheetChartGrouping.Standard;
            List<ChartPoint>? lowerEdge = stacked && kind == WorksheetChartKind.Area ? [] : null;
            using var appearance = beginPart?.Invoke(new SlideAnimationPart(SlideAnimationPartKind.ChartSeries, s));
            var color = SeriesBrush(chart, palette, s);
            var line = new ChartPen(color, 2);
            var points = new List<ChartPoint>();
            var labels = new List<(ChartPoint Point, ChartDatum Datum)>();
            for (int slot = 0; slot < visible.Length; slot++)
            {
                int index = visible[slot];
                if (index >= rows[s].Length || rows[s][index] is not { X: { } x, Y: { } y } datum)
                {
                    Flush();
                    continue;
                }
                double position = xNumeric ? ProjectX(x) : CategorySlot(slot);
                double value = ProjectY(datum.Stack?.End ?? y);
                if (!double.IsFinite(position) || !double.IsFinite(value)) { Flush(); continue; }
                if (column || bar)
                {
                    double band = Math.Min(47, spacing * .72);
                    double width = band / columns;
                    double offset = -band / 2 + cluster * width;
                    double middle = offset + width / 2;
                    double start = datum.Stack is { } segment ? ProjectY(segment.Start) : zero;
                    double length = Math.Abs(value - start) * (bar ? plot.Width : plot.Height);
                    if (stacked && length == 0) continue;
                    if (!stacked) length = Math.Max(.6, length);
                    double thickness = Math.Max(.65, width - 1);
                    var bounds = bar
                        ? new ChartRect(plot.Left + plot.Width * Math.Min(start, value), plot.Top + position * plot.Height + offset,
                            length, thickness)
                        : new ChartRect(plot.Left + position * plot.Width + offset, plot.Bottom - plot.Height * Math.Max(start, value),
                            thickness, length);
                    context.DrawRectangle(color, null, bounds);
                    var endpoint = bar
                        ? new ChartPoint(plot.Left + value * plot.Width, plot.Top + position * plot.Height + middle)
                        : new ChartPoint(plot.Left + position * plot.Width + middle, plot.Bottom - value * plot.Height);
                    DrawErrorBar(context, analysis[s], color, y, endpoint, bar, plot, ProjectY, zero, datum.Stack);
                    if (ShouldLabel(labelsFormat, visible.Length, rows.Length))
                    {
                        if (!stacked) labels.Add((endpoint, datum));
                        else DrawSegmentLabel(context, bounds, plot, color, LabelText(labelsFormat, datum, projection.DateSystem,
                            projection.Series[s].Values.FormatCode));
                    }
                    continue;
                }
                var point = new ChartPoint(plot.Left + position * plot.Width, plot.Bottom - value * plot.Height);
                if (datum.Stack is { } area) lowerEdge?.Add(new(point.X, plot.Bottom - ProjectY(area.Start) * plot.Height));
                if (!scatter) points.Add(point);
                else if (!bubble) context.DrawEllipse(color, null, point, 3.2, 3.2);
                if (ShouldLabel(labelsFormat, visible.Length, rows.Length)) labels.Add((point, datum));
            }
            Flush();
            if (!column && !bar)
                for (int slot = 0; slot < visible.Length; slot++)
                {
                    int index = visible[slot];
                    if (analysis[s].ErrorBars is null || index >= rows[s].Length || rows[s][index] is not { X: { } x, Y: { } y } item) continue;
                    double horizontal = xNumeric ? ProjectX(x) : CategorySlot(slot);
                    double vertical = ProjectY(item.Stack?.End ?? y);
                    if (double.IsFinite(horizontal) && double.IsFinite(vertical))
                        DrawErrorBar(context, analysis[s], color, y,
                            new(plot.Left + horizontal * plot.Width, plot.Bottom - vertical * plot.Height), bar, plot, ProjectY, zero, item.Stack);
                }
            DrawTrend(context, analysis[s], color, bar, xNumeric, plot, ProjectX, ProjectY, CategorySlot);
            foreach (var (point, datum) in labels)
            {
                if (point.X < plot.Left || point.X > plot.Right || point.Y < plot.Top || point.Y > plot.Bottom) continue;
                double value = datum.Y!.Value;
                var placement = bubble
                    ? new ChartRect(Math.Clamp(point.X - 44, plot.Left, Math.Max(plot.Left, plot.Right - 88)), point.Y - 7, 88, 14)
                    : bar
                    ? new ChartRect(Math.Clamp(point.X + (value < 0 ? -46 : 3), plot.Left, Math.Max(plot.Left, plot.Right - 44)),
                        point.Y - 7, 44, 14)
                    : new ChartRect(point.X - 23, Math.Clamp(point.Y - (value < 0 ? -2 : 15), plot.Top,
                        Math.Max(plot.Top, plot.Bottom - 14)), 46, 14);
                Text(context, LabelText(labelsFormat, datum, projection.DateSystem, projection.Series[s].Values.FormatCode,
                    sizeCode: projection.Series[s].BubbleSizes?.FormatCode), placement, 9, Ink,
                    alignment: bar ? WorksheetChartTextAlignment.Left : WorksheetChartTextAlignment.Center);
            }

            void Flush()
            {
                if (points.Count == 0) return;
                if (kind == WorksheetChartKind.Area && points.Count > 1)
                {
                    var polygon = new List<ChartPoint>(points.Count * 2 + 2);
                    polygon.AddRange(points);
                    if (lowerEdge is not null)
                    {
                        for (int i = lowerEdge.Count - 1; i >= 0; i--) polygon.Add(lowerEdge[i]);
                    }
                    else
                    {
                        double baseline = plot.Bottom - plot.Height * zero;
                        polygon.Add(new(points[^1].X, baseline));
                        polygon.Insert(0, new(points[0].X, baseline));
                    }
                    var fill = color with { Alpha = stacked ? (byte)162 : (byte)82 };
                    Figure(context, polygon, fill);
                }
                bool markers = combo && kind == WorksheetChartKind.Line && visible.Length <= plot.Width / 12;
                for (int i = 1; i < points.Count; i++) context.DrawLine(line, points[i - 1], points[i]);
                if (markers || points.Count == 1)
                {
                    ChartPen? rim = markers ? new(new ChartBrush(WorksheetChartPaint.Rule) { CustomColor = "#FFFFFF" }, 1.2) : null;
                    foreach (var point in points) context.DrawEllipse(color, rim, point, 3, 3);
                }
                points.Clear();
                lowerEdge?.Clear();
            }
        }
        context.PopClip();

        if (tableHeaders || categoryOptions?.ShowTickLabels == false) return true;
        using var categoryAppearance = beginPart?.Invoke(ChartBackground);
        if (scatter || chart.DateAxis && xAxis is not null && categoryOptions?.MajorUnit is not null)
        {
            var xTicks = xAxis?.MajorTicks ?? [.. Enumerable.Range(0, 5).Select(tick => new ChartAxisTick(oldX.ValueAt(tick / 4d), tick / 4d))];
            foreach (var tick in xTicks)
            {
                string text = slideChart is not null ? tick.Value.ToString("G4", culture)
                    : FormatAxisValue(tick.Value, categoryOptions, xReference, projection.DateSystem, chart.DateAxis);
                if (bar)
                    Text(context, text, new ChartRect(4, plot.Top + tick.Position * plot.Height - 8, plot.Left - 12, 16),
                        10, Muted, alignment: WorksheetChartTextAlignment.Right);
                else
                    Text(context, text, new ChartRect(plot.Left + plot.Width * tick.Position - 34, plot.Bottom + 4, 68, 16),
                        10, Muted, alignment: WorksheetChartTextAlignment.Center);
            }
        }
        else
        {
            double labelWidth = 65;
            if ((combo || chart.HasStackedSeries) && !chart.DateAxis && rows[0].Length > 0)
            {
                double longest = rows[0].Max(p => p is null ? 0 : TableTextWidth(p.Label));
                labelWidth = Math.Clamp(longest * 1.2 + 6, 36, 65);
            }
            int labels = Math.Max(1, (int)((bar ? plot.Height : plot.Width) / (bar ? 26 : chart.DateAxis ? 91 : labelWidth)));
            int step = Math.Max(1, (int)Math.Ceiling((double)visible.Length / labels));
            for (int slot = 0; slot < visible.Length; slot += step)
            {
                int index = visible[slot];
                var label = rows.Where(row => index < row.Length).Select(row => row[index]).OfType<ChartDatum>().FirstOrDefault();
                if (label is null) continue;
                double position = xNumeric && label.X is { } x ? ProjectX(x) : CategorySlot(slot);
                if (!double.IsFinite(position) || position < 0 || position > 1) continue;
                string text = xNumeric && label.X is { } number && categoryOptions is not null
                    ? FormatAxisValue(number, categoryOptions, xReference, projection.DateSystem, chart.DateAxis) : label.Label;
                if (bar)
                    Text(context, text, new ChartRect(4, plot.Top + position * plot.Height - 8, plot.Left - 12, 16), 10, Muted, alignment: WorksheetChartTextAlignment.Right);
                else
                {
                    double half = Math.Clamp(spacing * step * .45, 24, 62);
                    Text(context, text, new ChartRect(plot.Left + position * plot.Width - half, plot.Bottom + 4, half * 2, 16),
                        10, Muted, alignment: WorksheetChartTextAlignment.Center);
                }
            }
        }
        return true;

        string ValueLabel(double number, bool percent, WorksheetChartAxis? options, WorksheetChartVector? reference) =>
            percent && options?.LinkNumberFormat != false ? number.ToString("0.##%", culture) :
            slideChart is not null ? number.ToString("G4", culture) :
            FormatAxisValue(number, options, reference, projection.DateSystem, isDate: false);

        WorksheetChartAxis? PercentTicks(WorksheetChartAxis? options, bool percent, List<double> values)
        {
            if (!percent || values.Count == 0 || options?.MajorUnit is not null ||
                options?.Minimum is not null || options?.Maximum is not null) return options;
            double low = values.Min(), high = values.Max();
            if (low < -1 || high > 1) return options;
            // Use steps that divide the full range, so a compact preview never drops its 100% tick.
            double intervals = (bar ? plot.Width / 46 : plot.Height / 16) / (low < 0 && high > 0 ? 2 : 1);
            double step = intervals >= 5 ? .2 : intervals >= 4 ? .25 : intervals >= 2 ? .5 : 1;
            return (options ?? new()) with { MajorUnit = step };
        }

        static void IncludePercentRange(List<double> values)
        {
            if (values.Count == 0) return;
            bool negative = values.Min() < 0;
            if (negative) values.Add(-1);
            if (!negative || values.Max() > 0) values.Add(1);
        }

        double ProjectPrimaryY(double value) => yAxis?.Project(value) ?? oldY.Project(value);
        double ProjectX(double value) => xAxis?.Project(value) ?? oldX.Project(value);
        double CategorySlot(double slot) => categoryOptions?.Reversed == true ? 1 - (slot + .5) / visible.Length : (slot + .5) / visible.Length;

        void DrawValueGrid(double fraction, ChartPen pen) => DrawGrid(fraction, pen, horizontal: !bar);
        void DrawCategoryGrid(double fraction, ChartPen pen) => DrawGrid(fraction, pen, horizontal: bar);
        void DrawGrid(double fraction, ChartPen pen, bool horizontal)
        {
            if (horizontal)
            {
                double y = bar ? plot.Top + plot.Height * fraction : plot.Bottom - plot.Height * fraction;
                context.DrawLine(pen, new(plot.Left, y), new(plot.Right, y));
            }
            else
            {
                double x = plot.Left + plot.Width * fraction;
                context.DrawLine(pen, new(x, plot.Top), new(x, plot.Bottom));
            }
        }
    }

    private static void DrawSegmentLabel(IWorksheetChartDrawing context, ChartRect bounds, ChartRect plot,
        ChartBrush fill, string text)
    {
        double left = Math.Max(bounds.Left, plot.Left), right = Math.Min(bounds.Right, plot.Right);
        double top = Math.Max(bounds.Top, plot.Top), bottom = Math.Min(bounds.Bottom, plot.Bottom);
        if (bottom - top < 13 || right - left < TableTextWidth(text) + 4) return;
        bool light = false;
        if (fill.CustomColor is { Length: 7 } code && int.TryParse(code.AsSpan(1), NumberStyles.HexNumber,
            CultureInfo.InvariantCulture, out int rgb))
        {
            static double Linear(int channel)
            {
                double n = (channel & 255) / 255d;
                return n <= .04045 ? n / 12.92 : Math.Pow((n + .055) / 1.055, 2.4);
            }
            light = .2126 * Linear(rgb >> 16) + .7152 * Linear(rgb >> 8) + .0722 * Linear(rgb) > .18;
        }
        Text(context, text, new ChartRect(left + 1, (top + bottom) / 2 - 7, right - left - 2, 14), 9,
            Ink with { CustomColor = light ? "#101820" : "#FFFFFF" }, bold: true, alignment: WorksheetChartTextAlignment.Center);
    }

    private bool DrawPie(IWorksheetChartDrawing context, WorksheetChartProjection projection, ChartDatum?[][] rows, ChartBrush[] palette, ChartRect plot)
    {
        if (rows.Length == 0) return false;
        var format = slideChart is null ? projection.Chart.Formatting : null;
        var values = rows[0].OfType<ChartDatum>().Where(item => item.Y is not null && item.Y != 0).ToArray();
        if (values.Length == 0) return false;
        double peak = values.Max(item => Math.Abs(item.Y!.Value));
        double total = values.Sum(item => Math.Abs(item.Y!.Value) / peak);
        bool sideLegend = projection.Chart.ShowLegend &&
            format?.LegendPosition is WorksheetChartLegendPosition.Left or WorksheetChartLegendPosition.Right;
        double radius = Math.Min(plot.Height, sideLegend ? plot.Width : ActualWidth - 48) * .47;
        var center = new ChartPoint(sideLegend ? plot.Left + plot.Width / 2 : ActualWidth / 2, plot.Top + plot.Height / 2);
        double inner = projection.Chart.Kind == WorksheetChartKind.Doughnut ? radius * .55 : 0;
        double angle = -Math.PI / 2;
        using (beginPart?.Invoke(new SlideAnimationPart(SlideAnimationPartKind.ChartSeries, 0)))
        {
            for (int i = 0; i < values.Length; i++)
            {
                double end = angle + Math.PI * 2 * (Math.Abs(values[i].Y!.Value) / peak) / total;
                int steps = Math.Max(2, (int)Math.Ceiling((end - angle) * 19));
                var polygon = new List<ChartPoint>(2 * (steps + 1));
                for (int j = 0; j <= steps; j++) polygon.Add(At(radius, angle + (end - angle) * j / steps));
                if (inner == 0) polygon.Add(center);
                else for (int j = steps; j >= 0; j--) polygon.Add(At(inner, angle + (end - angle) * j / steps));
                Figure(context, polygon, palette[i % palette.Length]);
                if (ShouldLabel(format?.DataLabels, values.Length, 1))
                {
                    var label = At(radius * (inner == 0 ? .63 : .77), (angle + end) / 2);
                    string text = LabelText(format?.DataLabels, values[i], projection.DateSystem, projection.Series[0].Values.FormatCode,
                        (Math.Abs(values[i].Y!.Value) / peak) / total);
                    Text(context, text, new ChartRect(label.X - 39, label.Y - 7, 78, 14), 9,
                        new ChartBrush(WorksheetChartPaint.Ink) { CustomColor = "#FFFFFF" }, bold: true,
                        alignment: WorksheetChartTextAlignment.Center);
                }
                angle = end;
            }
        }
        if (projection.Chart.ShowLegend)
            using (beginPart?.Invoke(ChartBackground))
                DrawLegend(context, values.Select((item, index) => (item.Label, palette[index % palette.Length])),
                    format?.LegendPosition ?? WorksheetChartLegendPosition.Bottom, projection.Chart.Title.Length > 0);
        return true;

        ChartPoint At(double distance, double direction) => new(center.X + distance * Math.Cos(direction), center.Y + distance * Math.Sin(direction));
    }

    private void DrawLegend(IWorksheetChartDrawing context, IEnumerable<(string Name, ChartBrush Color)> source,
        WorksheetChartLegendPosition position, bool titled, WorksheetChart? chart = null)
    {
        int index = 0;
        var entries = source.Take(6).Select((entry, i) =>
            (Name: chart?.HasSecondaryAxis == true
                ? entry.Name + (chart.Series[i].Combo?.SecondaryAxis == true ? " · 右轴" : " · 左轴")
                : entry.Name, entry.Color)).ToArray();
        if (entries.Length == 0) return;
        if (position is WorksheetChartLegendPosition.Right or WorksheetChartLegendPosition.Left)
        {
            double region = Math.Min(126, ActualWidth * .3);
            double x = position == WorksheetChartLegendPosition.Left ? 10 : ActualWidth - region + 7;
            double y = Math.Max(titled ? 50 : 14, (ActualHeight - entries.Length * 19) / 2);
            foreach (var (name, color) in entries)
            {
                Swatch(color, x, y + 4);
                Text(context, name, new ChartRect(x + 13, y, Math.Max(1, region - 25), 17), 10, Muted);
                y += 19;
            }
            return;
        }
        double labelWidth = entries.Max(entry => entry.Name.Take(24).Sum(c => char.IsAscii(c) ? 6 : 11));
        double width = Math.Min(Math.Min(116, labelWidth + 26), (ActualWidth - 24) / entries.Length);
        double left = (ActualWidth - width * entries.Length) / 2;
        double top = position == WorksheetChartLegendPosition.Top ? titled ? 42 : 13 : ActualHeight - 27;
        foreach (var (name, color) in entries)
        {
            Swatch(color, left + 2, top + 4);
            Text(context, name, new ChartRect(left + 15, top, Math.Max(1, width - 18), 17), 10, Muted);
            left += width;
        }

        void Swatch(ChartBrush color, double x, double y)
        {
            if (chart?.Series[index++].Combo?.Kind == WorksheetChartKind.Line)
            {
                context.DrawLine(new(color, 1.8), new(x - 2, y + 4), new(x + 10, y + 4));
                context.DrawEllipse(color, null, new(x + 4, y + 4), 2.6, 2.6);
            }
            else context.DrawRoundedRectangle(color, null, new ChartRect(x, y, 8, 8), 2, 2);
        }
    }

    private static void Figure(IWorksheetChartDrawing context, IList<ChartPoint> points, ChartBrush fill)
        => context.DrawPolygon(points, fill);

    private ChartBrush SeriesBrush(WorksheetChart definition, ChartBrush[] palette, int index)
    {
        var brush = palette[index % palette.Length];
        return slideChart is not { } chart ? brush with { CustomColor = definition.Series[index].Formatting?.Color } :
            brush with { CustomColor = chart.Series[index].Color ?? SlideChart.DefaultColor(index) };
    }

    private bool ShouldLabel(WorksheetChartDataLabels? options, int categories, int series) =>
        (slideChart?.ShowDataLabels == true || options is { ShowCategory: true } or { ShowValue: true } or { ShowPercentage: true } or { ShowBubbleSize: true }) &&
        categories * series <= Math.Max(8, ActualWidth * ActualHeight / 3_900);

    private string FormatAxisValue(double value, WorksheetChartAxis? options, WorksheetChartVector? source, WorkbookDateSystem dates, bool isDate)
    {
        var point = options?.LinkNumberFormat != false
            ? source?.Points.FirstOrDefault(p => p.SourceFormatCode is not null || p.SourceFormat is not (null or CellNumberFormat.General)) : null;
        var style = point?.SourceFormat;
        string? code = options?.LinkNumberFormat == false ? options.NumberFormat :
            point?.SourceFormatCode ?? (style is not null ? null : options?.NumberFormat ?? source?.FormatCode);
        if (isDate && style is null && code is null or "General") code = "yyyy-mm-dd";
        return ChartNumberFormatting.Format(value, code, culture, dates, style);
    }

    private string LabelText(WorksheetChartDataLabels? options, ChartDatum point, WorkbookDateSystem dates, string sourceCode,
        double? share = null, string? sizeCode = null)
    {
        if (options is null) return point.Y!.Value.ToString("G4", culture);
        var parts = new List<string>(3);
        if (options.ShowCategory) parts.Add(point.Label);
        if (options.ShowValue)
        {
            string? code = options.LinkNumberFormat
                ? point.YCode ?? (point.YFormat is not null ? null : options.NumberFormat ?? sourceCode)
                : options.NumberFormat;
            parts.Add(ChartNumberFormatting.Format(point.Y!.Value, code, culture, dates,
                options.LinkNumberFormat ? point.YFormat : null));
        }
        if (options.ShowPercentage && share is { } fraction)
            parts.Add(ChartNumberFormatting.Format(fraction, options.LinkNumberFormat ? "0.0%" : options.NumberFormat ?? "0.0%", culture, dates));
        if (options.ShowBubbleSize && point.Size is { } size)
            parts.Add(ChartNumberFormatting.Format(size.Value.Number, options.LinkNumberFormat ? size.SourceFormatCode ?? sizeCode : options.NumberFormat, culture, dates,
                options.LinkNumberFormat ? size.SourceFormat : null));
        return string.Join(" · ", parts);
    }

    private static void Text(IWorksheetChartDrawing context, string value, ChartRect bounds, double size, ChartBrush brush,
        bool bold = false, WorksheetChartTextAlignment alignment = WorksheetChartTextAlignment.Left)
    {
        if (value.Length > 0 && bounds.Width > 1)
            context.DrawText(value, bounds, size, brush, bold, alignment);
    }

    private static int[] VisibleIndices(ChartDatum?[][] rows) =>
        Enumerable.Range(0, rows.Length == 0 ? 0 : rows.Max(row => row.Length))
            .Where(index => rows.Any(row => index < row.Length && row[index] is not null)).ToArray();

    private sealed record ChartDatum(double? X, double? Y, string Label, CellNumberFormat? YFormat, CellNumberFormat? XFormat,
        WorksheetChartPoint? Size, string? YCode, WorksheetChartStackPoint? Stack);

    private readonly record struct AxisScale(double Minimum, double Maximum, double Unit)
    {
        internal static AxisScale For(IEnumerable<double> values, bool includeZero)
        {
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            foreach (double value in values)
            {
                min = Math.Min(min, value);
                max = Math.Max(max, value);
            }
            if (includeZero) { min = Math.Min(0, min); max = Math.Max(0, max); }
            double unit = Math.Max(Math.Abs(min), Math.Abs(max));
            if (unit == 0) return new AxisScale(0, 1, 1);
            min /= unit;
            max /= unit;
            if (min == max) { min -= .1; max += .1; }
            return new AxisScale(min, max, unit);
        }

        internal double Project(double value) => Math.Clamp((value / Unit - Minimum) / (Maximum - Minimum), 0, 1);
        internal double ValueAt(double position) => (Minimum + position * (Maximum - Minimum)) * Unit;
    }
}
