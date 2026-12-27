using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    internal static WorksheetDrawingPassthrough AdvancedChartDrawing(Worksheet sheet, Guid id, WorksheetAdvancedChartKind kind,
        string title, string[][] labels, string[] names, double[][] values, WorksheetChartAnchor anchor, WorksheetAdvancedChartOptions options)
    {
        const string reference = "rIdChart";
        const string path = "xl/charts/chart.xml";
        bool stock = kind == WorksheetAdvancedChartKind.Stock;
        int order = sheet.Charts.Select(item => item.DrawingOrder).Concat(sheet.Drawings.Select(item => item.DrawingOrder))
            .Concat(sheet.DrawingPassthrough.Select(item => item.DrawingOrder)).DefaultIfEmpty(-1).Max() + 1;
        var claimed = sheet.Charts.Select(item => item.NativeNonvisualId).Concat(sheet.Drawings.Select(item => item.NativeNonvisualId))
            .Concat(sheet.DrawingPassthrough.SelectMany(item => XElement.Parse(item.Xml).Descendants(WorksheetDrawing + "cNvPr"))
                .Select(props => uint.TryParse((string?)props.Attribute("id"), out uint value) ? value : 0)).ToHashSet();
        uint number = 1;
        while (claimed.Contains(number)) number++;
        var frame = WriteWorksheetChartFrame(number, reference, string.IsNullOrEmpty(options.Description) ? title : options.Description);
        frame.Descendants(WorksheetDrawing + "cNvPr").Single().SetAttributeValue("name", title);
        var element = CreateWorksheetAnchor(anchor, frame, options.PrintWithSheet);
        element.Add(new XAttribute(XNamespace.Xmlns + "xdr", WorksheetDrawing),
            new XAttribute(XNamespace.Xmlns + "a", A), new XAttribute(XNamespace.Xmlns + "r", R));
        if (!stock)
        {
            var cx = WorksheetAdvancedCharts.Cx;
            var graphic = frame.Descendants(A + "graphicData").Single();
            graphic.SetAttributeValue("uri", cx.NamespaceName);
            graphic.Element(ChartXml + "chart")!.Name = cx + "chart";
            element.Add(new XAttribute(XNamespace.Xmlns + "cx", cx));
        }
        else element.Add(new XAttribute(XNamespace.Xmlns + "c", ChartXml));

        var chart = stock ? StockChart(title, labels[0], names, values) : ExtendedChart(kind, title, labels, names, values, options);
        byte[] content = Encoding.UTF8.GetBytes(chart.ToString(System.Xml.Linq.SaveOptions.DisableFormatting));
        var link = new WorksheetDrawingRelationship(reference, stock ? OfficeRelationship + "chart" : WorksheetAdvancedCharts.Relationship, path);
        var part = new WorksheetDrawingPart(path, stock ? ChartMime : WorksheetAdvancedCharts.ContentType, ImmutableArray.Create(content), []);
        return new(id, order, element.ToString(System.Xml.Linq.SaveOptions.DisableFormatting), [link], [part], anchor);
    }

    private static XElement ExtendedChart(WorksheetAdvancedChartKind kind, string title, string[][] labels, string[] names,
        double[][] values, WorksheetAdvancedChartOptions options)
    {
        var ns = WorksheetAdvancedCharts.Cx;
        var data = new XElement(ns + "chartData");
        var region = new XElement(ns + "plotAreaRegion");
        var plot = new XElement(ns + "plotArea", region);
        bool axes = kind is not (WorksheetAdvancedChartKind.Treemap or WorksheetAdvancedChartKind.Sunburst or WorksheetAdvancedChartKind.Funnel);
        var layout = kind switch
        {
            WorksheetAdvancedChartKind.Waterfall => "waterfall",
            WorksheetAdvancedChartKind.Histogram or WorksheetAdvancedChartKind.Pareto => "clusteredColumn",
            WorksheetAdvancedChartKind.BoxAndWhisker => "boxWhisker",
            WorksheetAdvancedChartKind.Treemap => "treemap",
            WorksheetAdvancedChartKind.Sunburst => "sunburst",
            WorksheetAdvancedChartKind.Funnel => "funnel",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        for (int index = 0; index < values.Length; index++)
        {
            var points = values[index];
            var category = labels.Length == 0 ? null : new XElement(ns + "strDim", new XAttribute("type", "cat"),
                labels.Reverse().Select(items => new XElement(ns + "lvl", new XAttribute("ptCount", items.Length),
                    items.Select((item, i) => new XElement(ns + "pt", new XAttribute("idx", i), item)))));
            data.Add(new XElement(ns + "data", new XAttribute("id", index), category,
                new XElement(ns + "numDim", new XAttribute("type", "val"),
                    new XElement(ns + "lvl", new XAttribute("ptCount", points.Length), new XAttribute("name", names[index]),
                        points.Select((point, i) => new XElement(ns + "pt", new XAttribute("idx", i), point))))));
            XElement? properties = kind switch
            {
                WorksheetAdvancedChartKind.Pareto => new(ns + "aggregation"),
                WorksheetAdvancedChartKind.Histogram => new(ns + "binning", new XAttribute("intervalClosed", "r"),
                    new XElement(ns + "binCount", options.BinCount ?? Math.Clamp((int)Math.Ceiling(Math.Sqrt(points.Length)), 1, 32))),
                WorksheetAdvancedChartKind.Waterfall when !options.Subtotals.IsEmpty => new(ns + "subtotals",
                    options.Subtotals.Order().Select(i => new XElement(ns + "idx", new XAttribute("val", i)))),
                WorksheetAdvancedChartKind.BoxAndWhisker => new(ns + "statistics",
                    new XAttribute("quartileMethod", options.InclusiveMedian ? "inclusive" : "exclusive")),
                _ => null
            };
            region.Add(new XElement(ns + "series", new XAttribute("layoutId", layout), Text(names[index]),
                new XElement(ns + "dataId", new XAttribute("val", index)),
                properties is null ? null : new XElement(ns + "layoutPr", properties),
                axes ? new XElement(ns + "axisId", 0) : null, axes ? new XElement(ns + "axisId", 1) : null));
        }
        if (axes)
        {
            plot.Add(new XElement(ns + "axis", new XAttribute("id", 0), new XElement(ns + "catScaling"), new XElement(ns + "tickLabels")),
                new XElement(ns + "axis", new XAttribute("id", 1), new XElement(ns + "valScaling"),
                    new XElement(ns + "majorGridlines"), new XElement(ns + "tickLabels")));
        }
        if (kind == WorksheetAdvancedChartKind.Pareto)
        {
            region.Add(new XElement(ns + "series", new XAttribute("layoutId", "paretoLine"), new XAttribute("ownerIdx", 0),
                new XElement(ns + "axisId", 0), new XElement(ns + "axisId", 2)));
            plot.Add(new XElement(ns + "axis", new XAttribute("id", 2), new XElement(ns + "valScaling",
                new XAttribute("min", 0), new XAttribute("max", 1)), new XElement(ns + "tickLabels"),
                new XElement(ns + "numFmt", new XAttribute("formatCode", "0%"), new XAttribute("sourceLinked", 0))));
        }
        return new XElement(ns + "chartSpace", new XAttribute(XNamespace.Xmlns + "cx", ns), data,
            new XElement(ns + "chart", new XElement(ns + "title", Text(title)), plot));

        XElement Text(string value) => new(ns + "tx", new XElement(ns + "txData", new XElement(ns + "v", value)));
    }

    private static XElement StockChart(string title, string[] labels, string[] names, double[][] columns)
    {
        var ns = ChartXml;
        const int categories = 123101, values = 123102;
        var stock = new XElement(ns + "stockChart");
        for (int index = 0; index < columns.Length; index++)
        {
            stock.Add(new XElement(ns + "ser", ChartValue("idx", index), ChartValue("order", index),
                new XElement(ns + "tx", new XElement(ns + "v", names[index])),
                new XElement(ns + "spPr", new XElement(A + "ln", new XElement(A + "noFill"))),
                new XElement(ns + "marker", ChartValue("symbol", index == columns.Length - 1 && columns.Length == 3 ? "dash" : "none")),
                new XElement(ns + "cat", new XElement(ns + "strLit", ChartValue("ptCount", labels.Length),
                    labels.Select((label, i) => Point(i, label)))),
                new XElement(ns + "val", new XElement(ns + "numLit", ChartValue("ptCount", labels.Length),
                    columns[index].Select((number, i) => Point(i, number))))));
        }
        stock.Add(new XElement(ns + "hiLowLines"));
        if (columns.Length == 4) stock.Add(new XElement(ns + "upDownBars", ChartValue("gapWidth", 80),
            new XElement(ns + "upBars"), new XElement(ns + "downBars")));
        stock.Add(ChartValue("axId", categories), ChartValue("axId", values));
        var plot = new XElement(ns + "plotArea", stock, ChartAxis("catAx", categories, values, "b", null),
            ChartAxis("valAx", values, categories, "l", null, grid: true, crossesCategories: true));
        return new XElement(ns + "chartSpace", new XAttribute(XNamespace.Xmlns + "a", A), new XAttribute(XNamespace.Xmlns + "c", ns),
            new XElement(ns + "chart", WriteChartTitle(title), plot, ChartValue("plotVisOnly", 1)));

        XElement Point(int index, object value) => new(ns + "pt", new XAttribute("idx", index), new XElement(ns + "v", value));
    }
}
