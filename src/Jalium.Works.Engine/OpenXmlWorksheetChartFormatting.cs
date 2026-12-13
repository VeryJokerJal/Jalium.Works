using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static WorksheetChartFormatting? ReadWorksheetChartFormatting(XElement chart, XElement plot, XElement group,
        WorksheetChartKind kind, bool dates, XElement? secondaryAxis, Dictionary<XElement, WorksheetComboSeries>? assignments)
    {
        bool pie = kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut;
        WorksheetChartAxis? category = null, value = null;
        if (!pie)
        {
            var ids = group.Elements(ChartXml + "axId").Select(item => Attr(item, "val")).ToArray();
            var categoryKind = kind.UsesNumericX() ? "valAx" : dates ? "dateAx" : "catAx";
            if (kind == WorksheetChartKind.Combo && ids.Length == 2 &&
                plot.Elements(ChartXml + "valAx").Any(a => Val(a, "axId") == ids[0])) Array.Reverse(ids);
            var categoryElement = FindAxis(categoryKind, ids.FirstOrDefault());
            var valueElement = FindAxis("valAx", ids.Skip(1).FirstOrDefault(), categoryElement);
            category = ReadAxis(categoryElement, defaultGrid: kind == WorksheetChartKind.Radar, fallbackFormat: dates ? "yyyy-mm-dd" : null,
                numeric: dates || kind.UsesNumericX(), logarithmic: kind.UsesNumericX());
            value = ReadAxis(valueElement, defaultGrid: true, fallbackFormat: null, numeric: true, logarithmic: true);
        }
        var labels = kind == WorksheetChartKind.Combo ? ReadCombinationLabels(group) :
            ReadChartLabels(group.Element(ChartXml + "dLbls"), pie, kind == WorksheetChartKind.Bubble);
        var legend = Val(chart.Element(ChartXml + "legend"), "legendPos") switch
        {
            "t" => WorksheetChartLegendPosition.Top, "l" => WorksheetChartLegendPosition.Left,
            "r" or "tr" => WorksheetChartLegendPosition.Right, _ => WorksheetChartLegendPosition.Bottom
        };
        var secondary = ReadAxis(secondaryAxis, defaultGrid: false, fallbackFormat: null, numeric: true, logarithmic: true);
        var table = plot.Element(ChartXml + "dTable");
        // A linked percentage is cached on the axis for other readers. Switching back to a regular
        // chart must restore the cell format instead of reusing this cached percentage.
        WorksheetChartAxis? Normalize(WorksheetChartAxis? axis, bool right)
        {
            bool percent = assignments is null ? !right && ReadGrouping(group) == WorksheetChartGrouping.PercentStacked :
                assignments.Values.Any(a => a.SecondaryAxis == right && a.Grouping == WorksheetChartGrouping.PercentStacked);
            if (!percent || axis is not { LinkNumberFormat: true, NumberFormat: "0%" }) return axis;
            var normalized = axis with { NumberFormat = null };
            return normalized == new WorksheetChartAxis() ? null : normalized;
        }
        var result = new WorksheetChartFormatting(category, Normalize(value, false), labels, legend)
        {
            SecondaryValueAxis = Normalize(secondary, true),
            DataTable = table is null ? null : new(TableFlag("showKeys"), TableFlag("showHorzBorder"),
                TableFlag("showVertBorder"), TableFlag("showOutline"))
        };
        return result == new WorksheetChartFormatting() ? null : result;

        bool TableFlag(string name) => table?.Element(ChartXml + name) is { } child && Attr(child, "val") is not ("0" or "false");

        XElement? FindAxis(string name, string? id, XElement? exclude = null)
        {
            var axes = plot.Elements(ChartXml + name).Where(item => item != exclude).ToArray();
            return id is null ? axes.FirstOrDefault() : axes.FirstOrDefault(item => Val(item, "axId") == id) ?? axes.FirstOrDefault();
        }
    }

    private static WorksheetChartAxis? ReadAxis(XElement? xml, bool defaultGrid, string? fallbackFormat, bool numeric, bool logarithmic)
    {
        if (xml is null) return null;
        var scaling = xml.Element(ChartXml + "scaling");
        var numberFormat = xml.Element(ChartXml + "numFmt");
        string? code = Attr(numberFormat, "formatCode");
        bool linked = numberFormat is null || Attr(numberFormat, "sourceLinked") is not ("0" or "false");
        if (code == fallbackFormat && !linked)
        {
            code = null;
            linked = true;
        }
        bool grid = xml.Element(ChartXml + "majorGridlines") is not null;
        var parsed = new WorksheetChartAxis(
            ChartTitle(xml.Element(ChartXml + "title")), ChartNumber(scaling, "min"), ChartNumber(scaling, "max"),
            ChartNumber(xml, "majorUnit"), ChartNumber(xml, "minorUnit"),
            ChartNumber(scaling, "logBase"), Val(scaling, "orientation") == "maxMin",
            grid == defaultGrid ? null : grid, xml.Element(ChartXml + "minorGridlines") is not null,
            Val(xml, "tickLblPos") != "none", code, linked);
        return parsed == new WorksheetChartAxis() || !ChartFormattingRules.Axis(parsed, numeric, logarithmic) ? null : parsed;
    }

    // A linked numFmt is the individual group's cache, not a global override for the other groups.
    private static WorksheetChartDataLabels? ReadCombinationLabels(XElement group)
    {
        var labels = ReadChartLabels(group.Element(ChartXml + "dLbls"), false, false);
        return labels is { LinkNumberFormat: true } ? labels with { NumberFormat = null } : labels;
    }

    private static WorksheetChartDataLabels? ReadChartLabels(XElement? xml, bool pie, bool bubble)
    {
        if (xml is null || Val(xml, "delete") is "1" or "true") return null;
        var text = xml.Element(ChartXml + "numFmt");
        bool value = ChartFlag(xml, "showVal"), category = ChartFlag(xml, "showCatName");
        bool percentage = pie && ChartFlag(xml, "showPercent");
        bool size = bubble && ChartFlag(xml, "showBubbleSize");
        return value || category || percentage || size ? new WorksheetChartDataLabels(value, category, percentage, Attr(text, "formatCode"),
            Attr(text, "sourceLinked") is not ("0" or "false")) { ShowBubbleSize = size } : null;
    }

    private static WorksheetChartSeriesFormatting? ReadWorksheetSeriesFormatting(XElement xml, WorksheetChartKind kind)
    {
        var style = xml.Element(ChartXml + "spPr");
        var rgb = style?.Descendants(A + "srgbClr").FirstOrDefault() ??
            xml.Element(ChartXml + "marker")?.Element(ChartXml + "spPr")?.Descendants(A + "srgbClr").FirstOrDefault();
        string? color = Attr(rgb, "val") is { Length: 6 } hex && hex.All(Uri.IsHexDigit) ? "#" + hex.ToUpperInvariant() : null;
        var trends = xml.Elements(ChartXml + "trendline").ToArray();
        WorksheetChartLinearTrend? trend = null;
        if (kind is not (WorksheetChartKind.Area or WorksheetChartKind.Pie or WorksheetChartKind.Doughnut) &&
            trends is [var line] && Val(line, "trendlineType") == "linear")
            trend = new(line.Element(ChartXml + "name")?.Value);
        WorksheetChartErrorBars? errors = null;
        var errorElements = xml.Elements(ChartXml + "errBars").ToArray();
        if (kind is not (WorksheetChartKind.Pie or WorksheetChartKind.Doughnut) && errorElements is [var element] &&
            (Val(element, "errDir") is null or "y" || kind == WorksheetChartKind.Bar && Val(element, "errDir") == "x") &&
            ChartNumber(element, "val") is >= 0 and double amount)
        {
            WorksheetChartErrorKind? mode = Val(element, "errValType") switch
            {
                "fixedVal" => WorksheetChartErrorKind.Fixed, "percentage" => WorksheetChartErrorKind.Percentage,
                "stdDev" => WorksheetChartErrorKind.StandardDeviation, _ => null
            };
            if (mode is { } errorKind)
                errors = new(errorKind, amount, Val(element, "errBarType") switch
                {
                    "plus" => WorksheetChartErrorDirection.Plus, "minus" => WorksheetChartErrorDirection.Minus,
                    _ => WorksheetChartErrorDirection.Both
                }, !ChartFlag(element, "noEndCap"));
        }
        return color is null && trend is null && errors is null ? null : new(color, trend, errors);
    }

    private static XElement? WriteWorksheetSeriesPaint(WorksheetChartSeriesFormatting? options, WorksheetChartKind kind)
    {
        if (options?.Color is not { } color) return null;
        var fill = new XElement(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", color[1..])));
        return new XElement(ChartXml + "spPr", kind is WorksheetChartKind.Line or WorksheetChartKind.Scatter
            ? new XElement(A + "ln", fill) : fill);
    }

    private static XElement? WriteWorksheetTrend(WorksheetChartSeriesFormatting? options) =>
        options?.LinearTrend is { } trend ? new XElement(ChartXml + "trendline",
            string.IsNullOrEmpty(trend.Name) ? null : new XElement(ChartXml + "name", trend.Name),
            ChartValue("trendlineType", "linear")) : null;

    private static XElement? WriteWorksheetErrorBars(WorksheetChartSeriesFormatting? options, WorksheetChartKind kind) =>
        options?.ErrorBars is { } errors ? new XElement(ChartXml + "errBars",
            ChartValue("errDir", kind == WorksheetChartKind.Bar ? "x" : "y"),
            ChartValue("errBarType", errors.Direction switch
            {
                WorksheetChartErrorDirection.Plus => "plus", WorksheetChartErrorDirection.Minus => "minus", _ => "both"
            }),
            ChartValue("errValType", errors.Kind switch
            {
                WorksheetChartErrorKind.Percentage => "percentage", WorksheetChartErrorKind.StandardDeviation => "stdDev", _ => "fixedVal"
            }),
            errors.EndCaps ? null : ChartValue("noEndCap", 1),
            ChartValue("val", errors.Amount)) : null;

    private static XElement? WriteChartLabels(WorksheetChartDataLabels? labels, string sourceFormat) =>
        labels is null ? null : new XElement(ChartXml + "dLbls",
            WriteChartNumbering(labels.NumberFormat, labels.LinkNumberFormat, sourceFormat),
            ChartValue("showLegendKey", 0), ChartValue("showVal", labels.ShowValue ? 1 : 0),
            ChartValue("showCatName", labels.ShowCategory ? 1 : 0), ChartValue("showSerName", 0),
            ChartValue("showPercent", labels.ShowPercentage ? 1 : 0),
            labels.ShowBubbleSize ? ChartValue("showBubbleSize", 1) : null);

    private static XElement? WriteChartNumbering(string? code, bool linked, string? fallback = null)
    {
        if (string.IsNullOrEmpty(code)) code = fallback;
        return string.IsNullOrEmpty(code) ? null : new XElement(ChartXml + "numFmt",
            new XAttribute("formatCode", code), new XAttribute("sourceLinked", linked ? 1 : 0));
    }

    private static XElement? WriteChartTitle(string? text) => string.IsNullOrEmpty(text) ? null : new XElement(ChartXml + "title",
        new XElement(ChartXml + "tx", new XElement(ChartXml + "rich", new XElement(A + "bodyPr"),
            new XElement(A + "lstStyle"), new XElement(A + "p", new XElement(A + "r", new XElement(A + "t", text))))));

    private static string ChartTitle(XElement? title) => string.Concat(title?.Descendants(A + "t").Select(item => item.Value) ?? []);
    private static bool ChartFlag(XElement? item, string name) => Val(item, name) is "1" or "true";
    private static double? ChartNumber(XElement? parent, string name) =>
        double.TryParse(Val(parent, name), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
            ? number : null;
}
