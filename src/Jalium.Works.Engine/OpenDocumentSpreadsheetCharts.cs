using System.Collections.Immutable;
using System.Xml.Linq;
using static Jalium.Works.Engine.OpenDocumentStyles;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentSpreadsheet
{
    private const string ChartMediaType = "application/vnd.oasis.opendocument.chart";
    private const double EmusPerPoint = WorksheetGridLayout.EmusPerPixel / WorksheetGridLayout.PointsPerPixel;

    private sealed partial class Reader
    {
        private ImmutableArray<WorksheetChart> ReadCharts(Worksheet sheet, string key, List<(XElement Frame, CellAddress? Anchor)> frames)
        {
            var result = ImmutableArray.CreateBuilder<WorksheetChart>();
            int frameIndex = 0;
            foreach (var (frame, anchor) in frames)
            {
                token.ThrowIfCancellationRequested();
                string chartKey = $"{key}:chart:{frameIndex++}";
                var document = frame.Element(Draw + "object");
                string? href = Attr(document, Link + "href");
                string? path = OpenDocumentPackage.ResourcePath(href?.TrimEnd('/'));
                XElement? root = path is null ? document?.Element(Office + "document") : package.Xml(path + "/content.xml");
                if (root?.Element(Office + "body")?.Element(Office + "chart")?.Element(Chart + "chart") is not { } source ||
                    source.Element(Chart + "plot-area") is not { } plot || result.Count >= WorkbookCharts.MaximumChartsPerSheet)
                {
                    Loss("ODS-DRAWING", sheet.Name, "图形、外部对象或此类型的嵌入图表需要源文件保留。");
                    continue;
                }
                var chartStyles = new StyleCatalog(path is null ? null : package.Xml(path + "/styles.xml"), root);
                var plotStyle = chartStyles.Get("chart", Attr(plot, Chart + "style-name"));
                string? kind = Class(source);
                WorksheetChartKind? type = kind switch
                {
                    "bar" => True(plotStyle[Chart + "vertical"]) ? WorksheetChartKind.Bar : WorksheetChartKind.Column,
                    "line" => WorksheetChartKind.Line, "area" => WorksheetChartKind.Area, "circle" => WorksheetChartKind.Pie,
                    "ring" => WorksheetChartKind.Doughnut, "scatter" => WorksheetChartKind.Scatter,
                    "bubble" => WorksheetChartKind.Bubble, "radar" or "filled-radar" => WorksheetChartKind.Radar, _ => null
                };
                if (type is null)
                {
                    Loss("ODS-CHART-TYPE", sheet.Name, "此图表类型当前需要原件保留。");
                    continue;
                }
                var axes = plot.Elements(Chart + "axis").ToArray();
                var xAxis = axes.FirstOrDefault(item => Attr(item, Chart + "dimension") == "x");
                var yAxis = axes.FirstOrDefault(item => Attr(item, Chart + "dimension") == "y");
                var right = axes.Where(item => Attr(item, Chart + "dimension") == "y").Skip(1).FirstOrDefault();
                string? rightName = Attr(right, Chart + "name");
                bool combo = type is WorksheetChartKind.Column or WorksheetChartKind.Line or WorksheetChartKind.Area &&
                    plot.Elements(Chart + "series").Any(item =>
                        Class(item) is "bar" or "line" or "area" && Class(item) != kind ||
                        rightName is not null && Attr(item, Chart + "attached-axis") == rightName);
                if (combo) type = WorksheetChartKind.Combo;
                var grouping = True(plotStyle[Chart + "percentage"]) ? WorksheetChartGrouping.PercentStacked :
                    True(plotStyle[Chart + "stacked"]) ? WorksheetChartGrouping.Stacked : WorksheetChartGrouping.Standard;
                if (axes.Length > (combo && rightName is not null ? 3 : 2) ||
                    True(plotStyle[Chart + "three-dimensional"]) || source.Element(Chart + "subtitle") is not null ||
                    source.Element(Chart + "footer") is not null)
                    Loss("ODS-CHART-STYLE", sheet.Name, "三维布局、额外坐标轴或副标题需要原件保留。");
                bool numericX = type.Value.UsesNumericX();
                bool bubble = type == WorksheetChartKind.Bubble;
                bool dates = !numericX && type is not (WorksheetChartKind.Radar or WorksheetChartKind.Pie or WorksheetChartKind.Doughnut) &&
                    Attr(xAxis, Chart + "axis-type") == "date";
                string? category = Attr(xAxis?.Element(Chart + "categories"), Table + "cell-range-address");
                var series = ImmutableArray.CreateBuilder<WorksheetChartSeries>();
                bool omitted = false;
                var chartId = Id(frame, chartKey);
                foreach (var item in plot.Elements(Chart + "series"))
                {
                    // ODF 1.3 §11.13 stores size as the main value and orders the two domains Y, X.
                    var domains = item.Elements(Chart + "domain").Take(3).ToArray();
                    var main = Source(Attr(item, Chart + "values-cell-range-address"), WorksheetChartDataKind.Numbers);
                    var values = bubble ? Source(Attr(domains.FirstOrDefault(), Table + "cell-range-address"), WorksheetChartDataKind.Numbers) : main;
                    var categories = Source(numericX ? Attr(domains.ElementAtOrDefault(bubble ? 1 : 0), Table + "cell-range-address") : category,
                        numericX || dates ? WorksheetChartDataKind.Numbers : WorksheetChartDataKind.Labels);
                    string? axisName = Attr(item, Chart + "attached-axis");
                    var seriesKind = (Class(item) ?? kind) switch
                    {
                        "bar" => WorksheetChartKind.Column, "line" => WorksheetChartKind.Line,
                        "area" => WorksheetChartKind.Area, _ => (WorksheetChartKind?)null
                    };
                    if (values is null || main is null || bubble && domains.Length != 2 ||
                        (numericX || dates) && categories is null || !combo && Class(item) is { } seriesType && seriesType != kind ||
                        combo && (seriesKind is null || axisName is not null && axisName != Attr(yAxis, Chart + "name") && axisName != rightName) ||
                        series.Count == WorkbookCharts.MaximumSeries || (type is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut && series.Count == 1))
                    {
                        omitted = true;
                        continue;
                    }
                    var header = Source(Attr(item, Chart + "label-cell-address"), WorksheetChartDataKind.Labels);
                    string title = $"系列 {series.Count + 1}";
                    if (header?.Formula is { } reference && CellAddress.TryParse(reference.AsSpan(reference.LastIndexOf('!') + 1), out var cell) &&
                        sheet.Cells.TryGetValue(cell, out var label) && !label.IsFormula && label.Input.Length is > 0 and <= 255)
                        title = label.Input;
                    var formats = chartStyles.Get("chart", Attr(item, Chart + "style-name"));
                    string? color = Color(formats[Draw + "fill-color"] ?? formats[Svg + "stroke-color"]);
                    if (item.Elements().Any(child => child.Name != Chart + "domain" && child.Name != Chart + "data-point") ||
                        item.Elements(Chart + "data-point").Any(point => Attr(point, Chart + "style-name") is not null) ||
                        formats[Chart + "data-label-number"] is not (null or "none") || True(formats[Chart + "data-label-text"]))
                        Loss("ODS-CHART-STYLE", sheet.Name, "单个数据点样式、数据标签或趋势和误差设置需要原件保留。");
                    series.Add(new(Id(null, ChartSeriesKey(chartId, series.Count)), title, values, categories, header)
                        {
                            Combo = combo ? new(seriesKind!.Value, rightName is not null && axisName == rightName)
                            {
                                Grouping = Attr(item, SeriesGrouping) switch
                                {
                                    "stacked" => WorksheetChartGrouping.Stacked,
                                    "percentStacked" => WorksheetChartGrouping.PercentStacked,
                                    "standard" => WorksheetChartGrouping.Standard, _ => grouping
                                }
                            } : null,
                            BubbleSizes = bubble ? main : null, Formatting = color is null ? null : new(Color: color)
                        });
                }
                if (omitted || series.Count == 0)
                    Loss("ODS-CHART-SOURCE", sheet.Name, "无法绑定到本工作簿或超出预算的图表系列需要源文件保留。");
                if (series.Count == 0) continue;
                var position = Position(frame, anchor, source);
                var legend = source.Element(Chart + "legend");
                var legendPosition = Attr(legend, Chart + "legend-position") switch
                {
                    "top" => WorksheetChartLegendPosition.Top, "start" => WorksheetChartLegendPosition.Left,
                    "end" => WorksheetChartLegendPosition.Right, _ => WorksheetChartLegendPosition.Bottom
                };
                string? description = frame.Element(Svg + "desc")?.Value;
                if (description is { Length: > 2048 })
                {
                    description = description[..2048];
                    Loss("ODS-CHART-STYLE", sheet.Name, "过长的图表说明已缩短，全文需要原件保留。");
                }
                var categoryAxis = type is WorksheetChartKind.Doughnut or WorksheetChartKind.Pie ? null : ReadAxis(xAxis, dates || numericX, chartStyles);
                // ODF polar coordinates increase counterclockwise. The worksheet model starts clockwise.
                if (type == WorksheetChartKind.Radar)
                    categoryAxis = (categoryAxis ?? new()) with { Reversed = categoryAxis?.Reversed != true };
                var formatting = new WorksheetChartFormatting(
                    categoryAxis,
                    type is WorksheetChartKind.Doughnut or WorksheetChartKind.Pie ? null : ReadAxis(yAxis, true, chartStyles),
                    LegendPosition: legendPosition, Description: string.IsNullOrEmpty(description) ? null : description)
                {
                    SecondaryValueAxis = combo ? ReadAxis(right, true, chartStyles) : null
                };
                string nativeTitle = source.Element(Chart + "title") is { } titleElement ? ReadText(titleElement) : "";
                if (nativeTitle.Length > 255)
                {
                    nativeTitle = nativeTitle[..255];
                    Loss("ODS-CHART-STYLE", sheet.Name, "过长的图表标题已缩短，全文需要原件保留。");
                }
                var chart = new WorksheetChart(chartId, nativeTitle, type.Value, position, series.ToImmutable(),
                    ShowLegend: legend is not null, DateAxis: dates)
                {
                    Grouping = combo ? default : grouping,
                    RadarStyle = kind == "filled-radar" ? WorksheetRadarStyle.Filled :
                        kind == "radar" && plotStyle[Chart + "symbol-type"] is "automatic" or "named-symbol"
                            ? WorksheetRadarStyle.Marker : WorksheetRadarStyle.Standard,
                    Formatting = formatting == new WorksheetChartFormatting() ? null : formatting,
                    DrawingOrder = Math.Max(result.Count, Integer(Attr(frame, Draw + "z-index"), result.Count))
                };
                if (!WorkbookCharts.Valid(chart))
                {
                    Loss("ODS-CHART-STYLE", sheet.Name, "此图表的坐标或格式超出编辑器的支持范围。");
                    continue;
                }
                result.Add(chart);
                foreach (var preview in frame.Elements(Draw + "image"))
                    package.MarkRead(OpenDocumentPackage.ResourcePath(Attr(preview, Link + "href")));
            }
            return result.ToImmutable();

            WorksheetChartSource? Source(string? reference, WorksheetChartDataKind kind)
            {
                string? value = WorkbookReferences.ReadOpenRange(reference, SheetName, sheet.Name);
                return value is null ? null : new("=" + value, kind);
            }

            string? Class(XElement owner)
            {
                string? value = Attr(owner, Chart + "class");
                int marker = value?.IndexOf(':') ?? -1;
                return marker > 0 && owner.GetNamespaceOfPrefix(value![..marker]) == Chart ? value[(marker + 1)..] : null;
            }
        }

        private static WorksheetChartAxis? ReadAxis(XElement? axis, bool numeric, StyleCatalog styles)
        {
            if (axis is null) return null;
            var format = styles.Get("chart", Attr(axis, Chart + "style-name"));
            var settings = new WorksheetChartAxis(axis.Element(Chart + "title") is { } title ? ReadText(title) : "",
                numeric ? Bound("minimum") : null, numeric ? Bound("maximum") : null,
                numeric && Bound("interval-major") is > 0 and var step ? step : null,
                LogarithmicBase: numeric && True(format[Chart + "logarithmic"]) ? 10 : null,
                Reversed: True(format[Chart + "reverse-direction"]),
                MajorGridlines: axis.Elements(Chart + "grid").Any(element => Attr(element, Chart + "class") == "major"),
                MinorGridlines: axis.Elements(Chart + "grid").Any(element => Attr(element, Chart + "class") == "minor"),
                ShowTickLabels: format[Chart + "display-label"] != "false");
            return settings == new WorksheetChartAxis() ? null : settings;

            double? Bound(string name) => Real(format[Chart + name]) is var value && double.IsFinite(value) ? value : null;
        }
    }

    private static WorksheetChartAnchor Position(XElement frame, CellAddress? anchor, XElement chart)
    {
        long x = ToEmus(Attr(frame, Svg + "x"), 0);
        long y = ToEmus(Attr(frame, Svg + "y"), 0);
        long width = ToEmus(Attr(frame, Svg + "width") ?? Attr(chart, Svg + "width"), 4_572_000);
        long height = ToEmus(Attr(frame, Svg + "height") ?? Attr(chart, Svg + "height"), 2_743_200);
        return anchor is { } cell
            ? new(new(cell, x, y), Width: Math.Max(1, width), Height: Math.Max(1, height), Behavior: WorksheetChartAnchorBehavior.MoveOnly)
            : new(default, Width: Math.Max(1, width), Height: Math.Max(1, height), Absolute: new(x, y));

        static long ToEmus(string? value, long fallback) => Length(value) is var points && double.IsFinite(points)
            ? (long)Math.Round(Math.Clamp(points * EmusPerPoint, 0, int.MaxValue)) : fallback;
    }

    private static bool TryChartAddresses(WorksheetChart chart, string sheet, out string? category,
        out (string Values, string? Label, string? Domain, string? Sizes)[] addresses)
    {
        addresses = new (string, string?, string?, string?)[chart.Series.Length];
        category = null;
        for (int index = 0; index < chart.Series.Length; index++)
        {
            var series = chart.Series[index];
            string? values = WorkbookReferences.WriteOpenRange(series.Values.Formula, sheet, absoluteSheet: false);
            string? label = WorkbookReferences.WriteOpenRange(series.NameSource?.Formula, sheet, absoluteSheet: false);
            string? x = WorkbookReferences.WriteOpenRange(series.Categories?.Formula, sheet, absoluteSheet: false);
            string? sizes = WorkbookReferences.WriteOpenRange(series.BubbleSizes?.Formula, sheet, absoluteSheet: false);
            if (values is null || (series.Categories is not null || chart.Kind.UsesNumericX()) && x is null ||
                chart.Kind == WorksheetChartKind.Bubble && sizes is null)
                return false;
            if (!chart.Kind.UsesNumericX())
            {
                if (index == 0) category = x;
                else if (x != category) return false;
            }
            addresses[index] = (values, label, chart.Kind.UsesNumericX() ? x : null, sizes);
        }
        return true;
    }

    // ODF defines stacking at plot level. Preserve mixed chart groups for Works without changing the source cells.
    private static readonly XName SeriesGrouping = XName.Get("grouping", "urn:jalium:works:chart:1.0");

    private static bool MixedGrouping(WorksheetChart chart) => chart.Kind == WorksheetChartKind.Combo &&
        chart.Series.Any(s => s.Combo!.Grouping != chart.Series[0].Combo!.Grouping);

    private static string ChartSeriesKey(Guid chart, int index) => $"series:{chart:N}:{index}";

    private sealed partial class Writer
    {
        private XElement? ChartFrame(Worksheet sheet, WorksheetChart chart, WorksheetGridLayout grid)
        {
            if (!TryChartAddresses(chart, sheet.Name, out string? category, out var addresses)) return null;
            var bounds = grid.ChartBounds(chart.Anchor);
            if (bounds.Width <= 0 || bounds.Height <= 0) return null;
            string path = $"Object {_objects.Count + 1}";
            string kind = ChartClass(chart.Kind == WorksheetChartKind.Combo
                ? chart.Series.First(s => s.Combo?.SecondaryAxis == false).Combo!.Kind : chart.Kind);
            string ChartClass(WorksheetChartKind type) => type switch
            {
                WorksheetChartKind.Line => "line", WorksheetChartKind.Area => "area", WorksheetChartKind.Pie => "circle",
                WorksheetChartKind.Doughnut => "ring", WorksheetChartKind.Scatter => "scatter",
                WorksheetChartKind.Bubble => "bubble",
                WorksheetChartKind.Radar => chart.RadarStyle == WorksheetRadarStyle.Filled ? "filled-radar" : "radar", _ => "bar"
            };
            bool mixed = MixedGrouping(chart);
            var grouping = mixed ? WorksheetChartGrouping.Standard : chart.Series.FirstOrDefault()?.Combo?.Grouping ?? chart.Grouping;
            var styles = new XElement(Office + "automatic-styles");
            styles.Add(new XElement(Style + "style", Attribute(Style + "name", "Plot"), Attribute(Style + "family", "chart"),
                new XElement(Style + "chart-properties", Attribute(Chart + "vertical", chart.Kind == WorksheetChartKind.Bar ? "true" : "false"),
                    grouping != WorksheetChartGrouping.Standard ? Attribute(Chart + "stacked", "true") : null,
                    grouping == WorksheetChartGrouping.PercentStacked ? Attribute(Chart + "percentage", "true") : null,
                    chart.Kind == WorksheetChartKind.Radar ? Attribute(Chart + "symbol-type",
                        chart.RadarStyle == WorksheetRadarStyle.Marker ? "automatic" : "none") : null)));
            var plot = new XElement(Chart + "plot-area", Attribute(Chart + "style-name", "Plot"));
            var format = chart.Formatting;
            plot.Add(Axis("x", format?.CategoryAxis, category, chart.DateAxis), Axis("y", format?.ValueAxis, null, false));
            if (chart.HasSecondaryAxis) plot.Add(Axis("y", format?.SecondaryValueAxis, null, false, secondary: true));
            for (int index = 0; index < chart.Series.Length; index++)
            {
                var series = chart.Series[index];
                var binding = addresses[index];
                _ids[ChartSeriesKey(chart.Id, index)] = series.Id;
                string? style = null;
                if (series.Formatting?.Color is { } color)
                {
                    style = $"Series{index + 1}";
                    styles.Add(new XElement(Style + "style", Attribute(Style + "name", style), Attribute(Style + "family", "chart"),
                        new XElement(Style + "graphic-properties", Attribute(Draw + "fill", "solid"), Attribute(Draw + "fill-color", color),
                            Attribute(Draw + "stroke", "solid"), Attribute(Svg + "stroke-color", color))));
                }
                string seriesClass = series.Combo is { } combo ? ChartClass(combo.Kind) : kind;
                plot.Add(new XElement(Chart + "series", Attribute(Chart + "class", "chart:" + seriesClass),
                    mixed ? Attribute(SeriesGrouping, series.Combo!.Grouping switch
                    {
                        WorksheetChartGrouping.PercentStacked => "percentStacked", WorksheetChartGrouping.Stacked => "stacked",
                        _ => "standard"
                    }) : null,
                    Attribute(Chart + "style-name", style), Attribute(Chart + "attached-axis", series.Combo?.SecondaryAxis == true ? "secondary-y" : "primary-y"),
                    Attribute(Chart + "values-cell-range-address", binding.Sizes ?? binding.Values), Attribute(Chart + "label-cell-address", binding.Label),
                    binding.Sizes is null ? null : new XElement(Chart + "domain", Attribute(Table + "cell-range-address", binding.Values)),
                    binding.Domain is null ? null : new XElement(Chart + "domain", Attribute(Table + "cell-range-address", binding.Domain))));
            }
            // Chart geometry is stored both on the worksheet frame and in the editable chart subdocument.
            string width = Point(bounds.Width * WorksheetGridLayout.PointsPerPixel);
            string height = Point(bounds.Height * WorksheetGridLayout.PointsPerPixel);
            var component = new XElement(Chart + "chart", Attribute(Chart + "class", "chart:" + kind),
                Attribute(Svg + "width", width), Attribute(Svg + "height", height),
                chart.Title.Length == 0 ? null : new XElement(Chart + "title", Paragraph(chart.Title)),
                chart.ShowLegend ? new XElement(Chart + "legend", Attribute(Chart + "legend-position", format?.LegendPosition switch
                {
                    WorksheetChartLegendPosition.Left => "start", WorksheetChartLegendPosition.Right => "end",
                    WorksheetChartLegendPosition.Top => "top", _ => "bottom"
                })) : null, plot);
            _objects.Add(path, new(ChartMediaType,
                Root(Office + "document-content", styles, new XElement(Office + "body", new XElement(Office + "chart", component))),
                Root(Office + "document-styles", new XElement(Office + "styles"))));
            double x = chart.Anchor.Absolute is { } absolute ? absolute.X / EmusPerPoint : chart.Anchor.From.ColumnOffset / EmusPerPoint;
            double y = chart.Anchor.Absolute is { } point ? point.Y / EmusPerPoint : chart.Anchor.From.RowOffset / EmusPerPoint;
            return new XElement(Draw + "frame", XmlId(chart.Id), Attribute(Draw + "name", chart.Title.Length == 0 ? path : chart.Title),
                Attribute(Draw + "z-index", chart.DrawingOrder), Attribute(Svg + "x", Point(x)), Attribute(Svg + "y", Point(y)),
                Attribute(Svg + "width", width), Attribute(Svg + "height", height),
                new XElement(Draw + "object", Attribute(Link + "href", path + "/"), Attribute(Link + "type", "simple"),
                    Attribute(Link + "show", "embed"), Attribute(Link + "actuate", "onLoad")),
                format?.Description is { Length: > 0 } description ? new XElement(Svg + "desc", description) : null);

            XElement Axis(string dimension, WorksheetChartAxis? axis, string? categories, bool date, bool secondary = false)
            {
                if (dimension == "x" && chart.Kind == WorksheetChartKind.Radar)
                    axis = (axis ?? new()) with { Reversed = axis?.Reversed != true, MajorGridlines = axis?.MajorGridlines ?? true };
                string? style = null;
                if (axis is not null)
                {
                    style = secondary ? "SecondaryY" : "Axis" + dimension;
                    styles.Add(new XElement(Style + "style", Attribute(Style + "name", style), Attribute(Style + "family", "chart"),
                        new XElement(Style + "chart-properties", Attribute(Chart + "minimum", axis.Minimum),
                            Attribute(Chart + "maximum", axis.Maximum), Attribute(Chart + "interval-major", axis.MajorUnit),
                            Attribute(Chart + "logarithmic", axis.LogarithmicBase is null ? "false" : "true"),
                            Attribute(Chart + "reverse-direction", axis.Reversed ? "true" : "false"),
                            Attribute(Chart + "display-label", axis.ShowTickLabels ? "true" : "false"))));
                }
                return new XElement(Chart + "axis", Attribute(Chart + "dimension", dimension),
                    Attribute(Chart + "name", secondary ? "secondary-y" : "primary-" + dimension), Attribute(Chart + "style-name", style),
                    Attribute(Chart + "axis-type", date ? "date" : null),
                    axis is { Title.Length: > 0 } ? new XElement(Chart + "title", Paragraph(axis.Title)) : null,
                    categories is null ? null : new XElement(Chart + "categories", Attribute(Table + "cell-range-address", categories)),
                    (axis?.MajorGridlines ?? (chart.Kind == WorksheetChartKind.Combo && dimension == "y" && !secondary))
                        ? new XElement(Chart + "grid", Attribute(Chart + "class", "major")) : null,
                    axis?.MinorGridlines == true ? new XElement(Chart + "grid", Attribute(Chart + "class", "minor")) : null);
            }
        }
    }
}
