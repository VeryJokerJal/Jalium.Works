using System.Collections.Immutable;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    internal static byte[] WriteChartTemplate(WorksheetChartTemplate template, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var design = template.Design;
        var empty = new WorksheetChartVector([], "General");
        var view = new WorksheetChartProjection(design, [.. design.Series.Select(s =>
            new WorksheetChartSeriesProjection("", empty, s.Categories is null ? null : empty)
            { BubbleSizes = s.BubbleSizes is null ? null : empty })], WorkbookDateSystem.Excel1900);
        var xml = WriteWorksheetChart(view);
        foreach (var series in xml.Descendants(ChartXml + "ser"))
        {
            series.Element(ChartXml + "tx")?.Remove();
            foreach (var source in TemplateSources(series))
            {
                bool strings = source.Element(ChartXml + "strLit") is not null;
                source.ReplaceNodes(new XElement(ChartXml + (strings ? "strRef" : "numRef")));
            }
        }
        using var output = new MemoryStream();
        using (var writer = new PackageWriter(output, Guid.Empty, token))
        {
            writer.Main("chart/chart.xml", ChartMime, xml);
            writer.CompleteChartTemplate();
        }
        return output.ToArray();
    }

    internal static WorksheetChartTemplate ReadChartTemplate(byte[] bytes, CancellationToken token)
    {
        try
        {
            using var package = new PackageReader(bytes, token);
            string path = package.Related("", "officeDocument") ?? throw new InvalidDataException("模板缺少图表关系。");
            if (package.ContentTypeOf(path) != ChartMime) throw new InvalidDataException("请选择 CRTX 图表模板。");
            var xml = package.Xml(path);
            if (xml.Name != ChartXml + "chartSpace" || xml.Element(ChartXml + "chart")?.Element(ChartXml + "plotArea") is not { } plot ||
                xml.Element(ChartXml + "pivotSource") is not null || xml.Element(ChartXml + "externalData") is not null)
                throw new InvalidDataException("模板需要普通的内嵌图表。");
            if (plot.Descendants(ChartXml + "grouping").Any(g => Attr(g, "val") is not ("standard" or "clustered")))
                throw new InvalidDataException("暂不支持堆叠图表模板。");

            // CRTX stores empty reference placeholders. Strip any actual formulas and caches before
            // sharing the ordinary chart reader. No linked workbooks or preview objects are opened.
            int count = 0;
            foreach (var series in plot.Elements().Elements(ChartXml + "ser"))
            {
                if (++count > WorkbookCharts.MaximumSeries) throw new InvalidDataException("模板系列超过上限。");
                series.Elements(ChartXml + "tx").Remove();
                foreach (var source in TemplateSources(series))
                {
                    bool labels = source.Name == ChartXml + "cat" && plot.Element(ChartXml + "dateAx") is null;
                    source.ReplaceNodes(new XElement(ChartXml + (labels ? "strLit" : "numLit"), ChartValue("ptCount", 0)));
                }
            }
            if (count == 0) throw new InvalidDataException("模板不包含系列。");
            var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
            var chart = ReadWorksheetChart(package, xml, path, "template", new(new(default(CellAddress))), true, notices)
                ?? throw new InvalidDataException("无法应用此图表类型、坐标轴或系列结构。");
            bool unsupported = notices.Count != 0 || package.Parts.Any(part =>
                part.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && part != path && part != "[Content_Types].xml");
            return WorksheetChartTemplate.Capture(chart, unsupported);
        }
        catch (XmlException ex) { throw new InvalidDataException("图表模板 XML 无效。", ex); }
    }

    private static IEnumerable<XElement> TemplateSources(XElement series) =>
        series.Elements().Where(e => e.Name.Namespace == ChartXml && e.Name.LocalName is "cat" or "val" or "xVal" or "yVal" or "bubbleSize");
}
