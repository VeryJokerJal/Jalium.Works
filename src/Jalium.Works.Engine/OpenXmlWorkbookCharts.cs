using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace ChartXml = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly XNamespace WorksheetDrawing = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly XNamespace StrictWorksheetDrawing = "http://purl.oclc.org/ooxml/drawingml/spreadsheetDrawing";
    private const string ChartMime = "application/vnd.openxmlformats-officedocument.drawingml.chart+xml";
    private const string DrawingMime = "application/vnd.openxmlformats-officedocument.drawing+xml";

    private static bool TryReadChartAnchor(XElement element, out WorksheetChartAnchor anchor)
    {
        anchor = null!;
        var ns = element.Name.Namespace;
        if (ns != WorksheetDrawing && ns != StrictWorksheetDrawing) return false;
        if (element.Name == ns + "absoluteAnchor" && element.Element(ns + "pos") is { } position &&
            TryLong(Attr(position, "x"), out long absoluteX) && TryLong(Attr(position, "y"), out long absoluteY) &&
            TryReadExtent(element, out long absoluteWidth, out long absoluteHeight))
        {
            anchor = new(default, Width: absoluteWidth, Height: absoluteHeight, Absolute: new(absoluteX, absoluteY));
            return true;
        }
        if (!ReadMarker(element.Element(ns + "from"), out var from)) return false;
        if (element.Name == ns + "twoCellAnchor" && ReadMarker(element.Element(ns + "to"), out var to))
        {
            var behavior = Attr(element, "editAs") switch
            {
                "oneCell" => WorksheetChartAnchorBehavior.MoveOnly,
                "absolute" => WorksheetChartAnchorBehavior.Fixed,
                _ => WorksheetChartAnchorBehavior.MoveAndResize
            };
            anchor = new WorksheetChartAnchor(from, to, Behavior: behavior);
            return true;
        }
        if (element.Name != ns + "oneCellAnchor" || !TryReadExtent(element, out long width, out long height))
            return false;
        anchor = new WorksheetChartAnchor(from, Width: width, Height: height);
        return true;

        static bool TryReadExtent(XElement element, out long width, out long height)
        {
            var extent = Child(element, "ext");
            bool validWidth = TryLong(Attr(extent, "cx"), out width);
            return TryLong(Attr(extent, "cy"), out height) && validWidth;
        }

        static bool ReadMarker(XElement? marker, out WorksheetChartMarker result)
        {
            result = default;
            if (marker is null || !TryLong(Child(marker, "colOff")?.Value, out long x) ||
                !TryLong(Child(marker, "rowOff")?.Value, out long y)) return false;
            var cell = new CellAddress(Integer(Child(marker, "row")?.Value, -1), Integer(Child(marker, "col")?.Value, -1));
            if (!cell.IsValid) return false;
            result = new WorksheetChartMarker(cell, x, y);
            return true;
        }
    }

    private static WorksheetChartGrouping ReadGrouping(XElement group) => Val(group, "grouping") switch
    {
        null or "standard" or "clustered" => WorksheetChartGrouping.Standard,
        "stacked" => WorksheetChartGrouping.Stacked,
        "percentStacked" => WorksheetChartGrouping.PercentStacked,
        _ => (WorksheetChartGrouping)(-1)
    };

    private static WorksheetChart? ReadWorksheetChart(PackageReader package, XElement space, string file, string identity,
        WorksheetChartAnchor anchor, bool printWithSheet, ImmutableArray<CompatibilityNotice>.Builder notices,
        bool reportWorksheetDesign = true, PivotChartImport? pivotCharts = null)
    {
        var pivot = pivotCharts is null ? null : ReadPivotChartReference(space, file);
        int maxSeries = pivot is null ? WorkbookCharts.MaximumSeries : WorkbookPivotCharts.MaximumSeries;
        int maxPoints = pivot is null ? WorkbookCharts.MaximumPoints : WorkbookPivotCharts.MaximumPoints;
        var chart = space.Element(ChartXml + "chart");
        var plot = chart?.Element(ChartXml + "plotArea");
        if (plot is null) return null;
        var groups = plot.Elements().Where(element => element.Name.Namespace == ChartXml &&
            element.Name.LocalName.EndsWith("Chart", StringComparison.Ordinal)).ToArray();
        if (groups.Length is 0 or > WorkbookCharts.MaximumSeries) return null;
        var group = groups[0];
        Dictionary<XElement, WorksheetComboSeries>? assignments = null;
        XElement? secondaryAxis = null;
        if (groups.Length > 1)
        {
            if (!reportWorksheetDesign || pivot is not null ||
                !TryReadChartCombination(plot, groups, out assignments, out secondaryAxis)) return null;
            group = groups.First(g => !assignments[g].SecondaryAxis);
        }
        var kind = assignments is not null ? WorksheetChartKind.Combo : group.Name.LocalName switch
        {
            "barChart" when Val(group, "barDir") == "bar" => WorksheetChartKind.Bar,
            "barChart" when Val(group, "barDir") == "col" => WorksheetChartKind.Column,
            "lineChart" => WorksheetChartKind.Line,
            "areaChart" => WorksheetChartKind.Area,
            "pieChart" => WorksheetChartKind.Pie,
            "doughnutChart" => WorksheetChartKind.Doughnut,
            "scatterChart" => WorksheetChartKind.Scatter,
            "bubbleChart" => WorksheetChartKind.Bubble,
            "radarChart" => WorksheetChartKind.Radar,
            _ => (WorksheetChartKind)(-1)
        };
        if (!Enum.IsDefined(kind) || pivot is not null && kind.UsesNumericX()) return null;
        WorksheetBubbleOptions? bubble = null;
        var radarStyle = WorksheetRadarStyle.Standard;
        if (kind == WorksheetChartKind.Bubble)
        {
            string scale = Val(group, "bubbleScale") ?? "100";
            if (!int.TryParse(scale.EndsWith('%') ? scale[..^1] : scale, NumberStyles.None,
                CultureInfo.InvariantCulture, out int percent) || percent > 300 ||
                Val(group, "sizeRepresents") is not (null or "area" or "w")) return null;
            var options = new WorksheetBubbleOptions(percent, ChartFlag(group, "showNegBubbles"), Val(group, "sizeRepresents") == "w");
            if (options != new WorksheetBubbleOptions()) bubble = options;
        }
        if (kind == WorksheetChartKind.Radar)
        {
            radarStyle = Val(group, "radarStyle") switch
            {
                "standard" or null => WorksheetRadarStyle.Standard, "marker" => WorksheetRadarStyle.Marker,
                "filled" => WorksheetRadarStyle.Filled, _ => (WorksheetRadarStyle)(-1)
            };
            if (!Enum.IsDefined(radarStyle)) return null;
        }
        bool dates = pivot is null && plot.Element(ChartXml + "dateAx") is not null;
        if (plot.Element(ChartXml + "dTable") is not null && (!reportWorksheetDesign || !kind.SupportsDataTable())) return null;
        var series = ImmutableArray.CreateBuilder<WorksheetChartSeries>();
        var items = groups.SelectMany(g => g.Elements(ChartXml + "ser")).Take(maxSeries + 1).ToArray();
        if (items.Length > maxSeries) return null;
        // Series interleaved across chart groups must still use their workbook order and stable IDs.
        bool ordered = assignments is not null || ReadGrouping(group) != WorksheetChartGrouping.Standard;
        foreach (var item in ordered ?
            items.OrderBy(item => SeriesOrder(item, "order")).ThenBy(item => SeriesOrder(item, "idx")) : items.AsEnumerable())
        {
            bool numericX = kind.UsesNumericX();
            if (!TryReadChartSource(item.Element(ChartXml + (numericX ? "yVal" : "val")), out var values, maxPoints, pivot is not null) || values is null ||
                !TryReadChartSource(item.Element(ChartXml + (numericX ? "xVal" : "cat")), out var categories, maxPoints, pivot is not null) ||
                !TryReadChartSource(item.Element(ChartXml + "bubbleSize"), out var sizes, maxPoints, false))
                return null;
            var title = item.Element(ChartXml + "tx");
            WorksheetChartSource? nameSource = null;
            if (title is not null && (title.Element(ChartXml + "strRef") is not null ||
                pivot is not null && title.Element(ChartXml + "multiLvlStrRef") is not null) &&
                !TryReadChartSource(title, out nameSource, 1, pivot is not null)) return null;
            string name = title?.Element(ChartXml + "v")?.Value ?? nameSource?.Cache.FirstOrDefault().Text ?? $"系列 {series.Count + 1}";
            var combo = assignments?[item.Parent!];
            series.Add(new WorksheetChartSeries(package.Identity(identity + ":series:" + series.Count), name, values, categories, nameSource)
            {
                BubbleSizes = sizes, Combo = combo,
                Formatting = reportWorksheetDesign ? ReadWorksheetSeriesFormatting(item, combo?.Kind ?? kind) : null
            });
        }
        string titleText = string.Concat(chart!.Element(ChartXml + "title")?.Descendants(A + "t").Select(item => item.Value) ?? []);
        var result = new WorksheetChart(package.Identity(identity), titleText, kind, anchor, series.ToImmutable(),
            ShowLegend: chart.Element(ChartXml + "legend") is not null,
            IncludeHiddenRows: Val(chart, "plotVisOnly") is "0" or "false", DateAxis: dates,
            Blanks: Val(chart, "dispBlanksAs") == "zero" ? WorksheetChartBlankMode.Zero : WorksheetChartBlankMode.Gap,
            PrintWithSheet: printWithSheet)
        {
            Bubble = bubble, RadarStyle = radarStyle, Grouping = assignments is null ? ReadGrouping(group) : default,
            Formatting = reportWorksheetDesign ? ReadWorksheetChartFormatting(chart, plot, group, kind, dates, secondaryAxis, assignments) : null
        };
        if (!WorkbookCharts.Valid(result, pivotImport: pivot is not null)) return null;
        if (pivot is not null) pivotCharts!.Attach(result.Id, pivot with { Paints = ReadPivotChartPaints(chart!, kind) });
        if (reportWorksheetDesign && (groups.Any(g => g.Name == ChartXml + "barChart" && Val(g, "overlap") is { } overlap &&
                overlap != (ReadGrouping(g) == WorksheetChartGrouping.Standard ? "0" : "100")) ||
            Val(group, "scatterStyle") is { } style && style != "marker" ||
            kind == WorksheetChartKind.Bubble && (ChartFlag(group, "bubble3D") ||
                group.Elements(ChartXml + "ser").Any(s => ChartFlag(s, "bubble3D") || ChartFlag(s, "invertIfNegative"))) ||
            kind == WorksheetChartKind.Radar && group.Descendants(ChartXml + "marker").Any(marker =>
                Val(marker, "symbol") is not (null or "auto" or "circle" or "none")) ||
            Val(chart, "dispBlanksAs") == "span" ||
            assignments is not null && groups.Any(g => ReadCombinationLabels(g) != result.Formatting?.DataLabels) ||
            space.Descendants().Any(item => item.Name.Namespace == ChartXml && (item.Name.LocalName is
                "externalData" or "style" ||
                item.Name.LocalName == "dTable" && item.Elements().Any(child =>
                    child.Name.LocalName is not ("showHorzBorder" or "showVertBorder" or "showOutline" or "showKeys")) ||
                pivot is null && item.Name.LocalName is ("multiLvlStrRef" or "pivotSource") ||
                item.Name.LocalName == "dLbls" && (item.Parent is null || !groups.Contains(item.Parent) || item.Elements(ChartXml + "dLbl").Any() ||
                    ChartFlag(item, "showSerName") || ChartFlag(item, "showLegendKey")) ||
                item.Name.LocalName == "trendline" && (Val(item, "trendlineType") != "linear" || item.Elements().Any(child =>
                    child.Name.LocalName is not ("name" or "trendlineType") &&
                    !(child.Name.LocalName is "dispRSqr" or "dispEq" && Attr(child, "val") is "0" or "false"))) ||
                item.Name.LocalName == "errBars" && (Val(item, "errValType") is not ("fixedVal" or "percentage" or "stdDev") ||
                    (Val(item, "errDir") == "x" && kind != WorksheetChartKind.Bar)) ||
                item.Name.LocalName == "spPr" && (item.Parent?.Name.LocalName is not ("ser" or "marker") ||
                    !item.Descendants(A + "srgbClr").Any()))) ||
            chart.Element(ChartXml + "title")?.Descendants(ChartXml + "strRef").Any() == true ||
            plot.Elements(ChartXml + "valAx").Count() > (kind.UsesNumericX() || secondaryAxis is not null ? 2 : 1)))
            notices.Add(Loss("XLS-CHART-DESIGN", file, "图表已载入，部分原始样式、标签或专业坐标轴设置仅随原文件保留。"));
        return result;

        static uint SeriesOrder(XElement series, string key) =>
            uint.TryParse(Val(series, key), NumberStyles.None, CultureInfo.InvariantCulture, out uint order) ? order : uint.MaxValue;
    }

    private static bool TryReadChartSource(XElement? container, out WorksheetChartSource? result, int maximumPoints, bool pivot)
    {
        result = null;
        if (container is null) return true;
        if (container.Elements().FirstOrDefault() is not { } node || node.Name.Namespace != ChartXml ||
            container.Elements().Skip(1).Any()) return false;
        string name = node.Name.LocalName;
        if (pivot && name == "multiLvlStrRef") return TryReadPivotChartLabels(node, maximumPoints, out result);
        bool numbers = name is "numRef" or "numLit";
        bool reference = name is "numRef" or "strRef";
        if (!numbers && name is not ("strRef" or "strLit")) return false;
        string? formula = reference ? node.Element(ChartXml + "f")?.Value : null;
        if (reference && !pivot && string.IsNullOrWhiteSpace(formula)) return false;
        var cache = reference ? node.Element(ChartXml + (numbers ? "numCache" : "strCache")) : node;
        int count = Integer(Val(cache, "ptCount"));
        if (count < 0 || count > maximumPoints) return false;
        var points = new FormulaValue[count];
        var unique = new HashSet<int>();
        foreach (var point in cache?.Elements(ChartXml + "pt") ?? [])
        {
            int position = Integer(Attr(point, "idx"), -1);
            if (position < 0 || position >= count || !unique.Add(position)) return false;
            string token = point.Element(ChartXml + "v")?.Value ?? "";
            points[position] = numbers ? double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                ? FormulaValue.Numeric(value) : token.StartsWith('#') ? FormulaValue.Error(token) : FormulaValue.Blank
                : FormulaValue.String(token);
        }
        result = new WorksheetChartSource(pivot || formula is null ? null :
            "=" + WorkbookReferences.FutureFunctions(formula.TrimStart('='), toOpenXml: false),
            numbers ? WorksheetChartDataKind.Numbers : WorksheetChartDataKind.Labels)
        {
            Cache = [.. points],
            FormatCode = cache?.Element(ChartXml + "formatCode")?.Value ?? "General"
        };
        return true;
    }

    private static XElement WriteWorksheetChartFrame(uint id, string relation, string? description = null)
        => new(WorksheetDrawing + "graphicFrame",
            new XElement(WorksheetDrawing + "nvGraphicFramePr",
                new XElement(WorksheetDrawing + "cNvPr", new XAttribute("id", id), new XAttribute("name", $"Chart {id}"),
                    string.IsNullOrEmpty(description) ? null : new XAttribute("descr", description)),
                new XElement(WorksheetDrawing + "cNvGraphicFramePr")),
            new XElement(WorksheetDrawing + "xfrm",
                new XElement(A + "off", new XAttribute("x", 0), new XAttribute("y", 0)),
                new XElement(A + "ext", new XAttribute("cx", 0), new XAttribute("cy", 0))),
            new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", ChartXml.NamespaceName),
                new XElement(ChartXml + "chart", new XAttribute(R + "id", relation)))));

    private static XElement WriteWorksheetChart(WorksheetChartProjection projection, PivotChartOutput? pivot = null)
    {
        var chart = projection.Chart;
        var format = chart.Formatting;
        bool numericX = chart.Kind.UsesNumericX();
        bool radar = chart.Kind == WorksheetChartKind.Radar;
        bool horizontal = chart.Kind == WorksheetChartKind.Bar;
        bool pie = chart.Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut;
        const int categoryAxis = 123101, valueAxis = 123102, secondaryCategory = 123103, secondaryValue = 123104;
        var plot = new XElement(ChartXml + "plotArea");
        var indices = Enumerable.Range(0, chart.Series.Length);
        if (chart.Kind == WorksheetChartKind.Combo)
        {
            foreach (var group in indices.GroupBy(i => chart.Series[i].Combo!).OrderBy(g => g.Key.SecondaryAxis)
                .ThenBy(g => g.Key.Kind switch { WorksheetChartKind.Area => 0, WorksheetChartKind.Column => 1, _ => 2 }))
            {
                bool right = group.Key.SecondaryAxis;
                plot.Add(WriteWorksheetChartGroup(projection, group.Key.Kind, group.Key.Grouping, group,
                    right ? secondaryCategory : categoryAxis, right ? secondaryValue : valueAxis, null));
            }
        }
        else plot.Add(WriteWorksheetChartGroup(projection, chart.Kind, chart.Grouping, indices, categoryAxis, valueAxis, pivot));

        string SourceFormat(bool right) => projection.Series.Where((_, i) =>
            (chart.Series[i].Combo?.SecondaryAxis == true) == right).FirstOrDefault()?.Values.FormatCode ?? "General";
        if (!pie)
        {
            string dateFormat = projection.Series.FirstOrDefault()?.Categories?.FormatCode ?? "yyyy-mm-dd";
            if (dateFormat == "General") dateFormat = "yyyy-mm-dd";
            plot.Add(ChartAxis(numericX ? "valAx" : chart.DateAxis ? "dateAx" : "catAx", categoryAxis, valueAxis,
                horizontal ? "l" : "b", chart.DateAxis ? dateFormat : null, grid: radar, options: format?.CategoryAxis),
                ChartAxis("valAx", valueAxis, categoryAxis, horizontal ? "b" : "l", null, grid: true,
                    crossesCategories: !numericX, options: format?.ValueAxis, sourceFormat: SourceFormat(false), percent: chart.PercentAxis(false)));
            if (chart.HasSecondaryAxis)
            {
                var mirror = (format?.CategoryAxis ?? new()) with
                {
                    Title = "", ShowTickLabels = false, MajorGridlines = false, MinorGridlines = false
                };
                plot.Add(ChartAxis(chart.DateAxis ? "dateAx" : "catAx", secondaryCategory, secondaryValue,
                        "b", chart.DateAxis ? dateFormat : null, options: mirror, hidden: true),
                    ChartAxis("valAx", secondaryValue, secondaryCategory, "r", null, crossesCategories: true,
                        options: format?.SecondaryValueAxis, sourceFormat: SourceFormat(true), crossAtMaximum: true, percent: chart.PercentAxis(true)));
            }
        }
        if (format?.DataTable is { } table)
            plot.Add(new XElement(ChartXml + "dTable", ChartValue("showHorzBorder", table.HorizontalBorders ? 1 : 0),
                ChartValue("showVertBorder", table.VerticalBorders ? 1 : 0), ChartValue("showOutline", table.Outline ? 1 : 0),
                ChartValue("showKeys", table.ShowLegendKeys ? 1 : 0)));
        return new XElement(ChartXml + "chartSpace", new XAttribute(XNamespace.Xmlns + "a", A),
            ChartValue("date1904", projection.DateSystem == WorkbookDateSystem.Excel1904 ? 1 : 0),
            pivot?.Source(), new XElement(ChartXml + "chart",
                WriteChartTitle(chart.Title),
                ChartValue("autoTitleDeleted", chart.Title.Length == 0 ? 1 : 0), pivot?.Paints(), plot,
                chart.ShowLegend ? new XElement(ChartXml + "legend", ChartValue("legendPos", format?.LegendPosition switch
                {
                    WorksheetChartLegendPosition.Top => "t", WorksheetChartLegendPosition.Left => "l",
                    WorksheetChartLegendPosition.Right => "r", _ => "b"
                })) : null,
                ChartValue("plotVisOnly", chart.IncludeHiddenRows ? 0 : 1),
                ChartValue("dispBlanksAs", chart.Blanks == WorksheetChartBlankMode.Zero ? "zero" : "gap")), pivot?.Extensions());
    }

    private static XElement WriteWorksheetChartGroup(WorksheetChartProjection projection, WorksheetChartKind kind,
        WorksheetChartGrouping grouping, IEnumerable<int> indices, int categoryAxis, int valueAxis, PivotChartOutput? pivot)
    {
        var chart = projection.Chart;
        var format = chart.Formatting;
        bool scatter = kind == WorksheetChartKind.Scatter;
        bool numericX = kind.UsesNumericX();
        bool radar = kind == WorksheetChartKind.Radar;
        bool horizontal = kind == WorksheetChartKind.Bar;
        bool pie = kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut;
        bool bar = kind is WorksheetChartKind.Bar or WorksheetChartKind.Column;
        var group = new XElement(ChartXml + (kind switch
        {
            WorksheetChartKind.Line => "lineChart", WorksheetChartKind.Area => "areaChart",
            WorksheetChartKind.Pie => "pieChart", WorksheetChartKind.Doughnut => "doughnutChart",
            WorksheetChartKind.Scatter => "scatterChart", WorksheetChartKind.Bubble => "bubbleChart",
            WorksheetChartKind.Radar => "radarChart", _ => "barChart"
        }),
            bar ? ChartValue("barDir", horizontal ? "bar" : "col") : null,
            !pie && !numericX && !radar ? ChartValue("grouping", grouping switch
            {
                WorksheetChartGrouping.Stacked => "stacked", WorksheetChartGrouping.PercentStacked => "percentStacked",
                _ => bar ? "clustered" : "standard"
            }) : null,
            scatter ? ChartValue("scatterStyle", "marker") : null,
            radar ? ChartValue("radarStyle", chart.RadarStyle switch
            {
                WorksheetRadarStyle.Marker => "marker", WorksheetRadarStyle.Filled => "filled", _ => "standard"
            }) : null,
            ChartValue("varyColors", pie ? 1 : 0));
        foreach (int index in indices)
        {
            var item = chart.Series[index];
            var values = projection.Series[index];
            group.Add(new XElement(ChartXml + "ser", ChartValue("idx", index), ChartValue("order", index),
                pivot is not null ? pivot.Source("tx", index, new WorksheetChartSource(null, WorksheetChartDataKind.Labels),
                    new WorksheetChartVector([new(FormulaValue.String(values.Name), false)], "General")) :
                item.NameSource is { } names && names.Formula is not null
                    ? WriteChartSource("tx", names, new WorksheetChartVector([new(FormulaValue.String(values.Name), false)], "General"))
                    : new XElement(ChartXml + "tx", new XElement(ChartXml + "v", values.Name)),
                WriteWorksheetSeriesPaint(item.Formatting, radar && chart.RadarStyle != WorksheetRadarStyle.Filled
                    ? WorksheetChartKind.Line : kind),
                scatter || radar && chart.RadarStyle == WorksheetRadarStyle.Marker
                    ? new XElement(ChartXml + "marker", ChartValue("symbol", "circle"), ChartValue("size", 6),
                    WriteWorksheetSeriesPaint(item.Formatting, WorksheetChartKind.Column)) : null,
                WriteWorksheetTrend(item.Formatting), WriteWorksheetErrorBars(item.Formatting, kind),
                item.Categories is { } categories && values.Categories is { } category
                    ? pivot is not null ? pivot.Source("cat", index, categories, category) :
                        WriteChartSource(numericX ? "xVal" : "cat", categories, category) : null,
                pivot is not null ? pivot.Source("val", index, item.Values, values.Values) :
                    WriteChartSource(numericX ? "yVal" : "val", item.Values, values.Values),
                item.BubbleSizes is { } sizes && values.BubbleSizes is { } points
                    ? WriteChartSource("bubbleSize", sizes, points) : null));
        }
        string sourceFormat = projection.Series.ElementAtOrDefault(indices.FirstOrDefault())?.Values.FormatCode ?? "General";
        group.Add(WriteChartLabels(format?.DataLabels, sourceFormat));
        if (kind == WorksheetChartKind.Bubble)
        {
            var bubble = chart.Bubble ?? new();
            group.Add(ChartValue("bubble3D", 0), ChartValue("bubbleScale", bubble.ScalePercent),
                ChartValue("showNegBubbles", bubble.ShowNegative ? 1 : 0),
                ChartValue("sizeRepresents", bubble.SizeIsWidth ? "w" : "area"));
        }
        if (bar && grouping != WorksheetChartGrouping.Standard) group.Add(ChartValue("overlap", 100));
        if (kind == WorksheetChartKind.Doughnut) group.Add(ChartValue("holeSize", 55));
        if (!pie) group.Add(ChartValue("axId", categoryAxis), ChartValue("axId", valueAxis));
        return group;
    }

    private static XElement ChartAxis(string kind, int id, int cross, string position, string? format, bool grid = false,
        bool crossesCategories = false, WorksheetChartAxis? options = null, string? sourceFormat = null,
        bool hidden = false, bool crossAtMaximum = false, bool percent = false) => new(ChartXml + kind,
        ChartValue("axId", id), new XElement(ChartXml + "scaling",
            options?.LogarithmicBase is { } basis ? ChartValue("logBase", basis) : null,
            ChartValue("orientation", options?.Reversed == true ? "maxMin" : "minMax"),
            options?.Maximum is { } max ? ChartValue("max", max) : null,
            options?.Minimum is { } min ? ChartValue("min", min) : null),
        ChartValue("delete", hidden ? 1 : 0), ChartValue("axPos", position),
        (options?.MajorGridlines ?? grid) ? new XElement(ChartXml + "majorGridlines") : null,
        options?.MinorGridlines == true ? new XElement(ChartXml + "minorGridlines") : null,
        WriteChartTitle(options?.Title),
        percent && options?.LinkNumberFormat != false ? WriteChartNumbering("0%", linked: true) :
        options is null ? WriteChartNumbering(format, linked: false) :
            WriteChartNumbering(options.NumberFormat, options.LinkNumberFormat, format ?? (options.LinkNumberFormat ? sourceFormat : "General")),
        ChartValue("tickLblPos", options?.ShowTickLabels == false ? "none" : "nextTo"),
        ChartValue("crossAx", cross), ChartValue("crosses", crossAtMaximum ? "max" : "autoZero"),
        kind is "catAx" or "dateAx" ? ChartValue("auto", 1) : null,
        kind == "catAx" ? ChartValue("lblAlgn", "ctr") : null,
        kind is "catAx" or "dateAx" ? ChartValue("lblOffset", 100) : null,
        kind == "dateAx" ? ChartValue("baseTimeUnit", "days") : null,
        crossesCategories ? ChartValue("crossBetween", "between") : null,
        options?.MajorUnit is { } major ? ChartValue("majorUnit", major) : null,
        kind == "dateAx" && options?.MajorUnit is not null ? ChartValue("majorTimeUnit", "days") : null,
        options?.MinorUnit is { } minor ? ChartValue("minorUnit", minor) : null,
        kind == "dateAx" && options?.MinorUnit is not null ? ChartValue("minorTimeUnit", "days") : null);

    private static XElement WriteChartSource(string container, WorksheetChartSource source, WorksheetChartVector vector)
    {
        bool numbers = source.Kind == WorksheetChartDataKind.Numbers && container != "tx";
        string type = numbers ? "num" : "str";
        var cache = new XElement(ChartXml + (type + (source.Formula is null ? "Lit" : "Cache")),
            numbers ? new XElement(ChartXml + "formatCode", vector.FormatCode) : null,
            ChartValue("ptCount", vector.Points.Length));
        for (int index = 0; index < vector.Points.Length; index++)
        {
            var value = vector.Points[index].Value;
            string? text = numbers ? value.Kind == FormulaValueKind.Number ? value.Number.ToString("R", CultureInfo.InvariantCulture) : null
                : value.Kind is FormulaValueKind.Blank or FormulaValueKind.Error ? null : value.Display(culture: CultureInfo.InvariantCulture);
            if (text is not null)
                cache.Add(new XElement(ChartXml + "pt", new XAttribute("idx", index), new XElement(ChartXml + "v", text)));
        }
        return new XElement(ChartXml + container, source.Formula is { } formula
            ? new XElement(ChartXml + (type + "Ref"), new XElement(ChartXml + "f",
                WorkbookReferences.FutureFunctions(formula[1..], toOpenXml: true)), cache)
            : cache);
    }

    private static XElement ChartValue(string name, object value) => new(ChartXml + name, new XAttribute("val", value));
    private static string? Val(XElement? parent, string name) => Attr(parent?.Element(ChartXml + name), "val");
    private static string ChartIdentity(int sheetIndex, int index) => $"sheet:{sheetIndex}:chart:{index}";
    private static bool TryLong(string? text, out long result) =>
        long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
}
