using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    // Axis identities, rather than the physical order of chart groups, determine the scale of each series.
    // Return false for combinations that cannot be represented faithfully so drawing passthrough keeps them.
    private static bool TryReadChartCombination(XElement plot, XElement[] groups,
        out Dictionary<XElement, WorksheetComboSeries> assignments, out XElement? secondary)
    {
        assignments = [];
        secondary = null;
        var axes = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var axis in plot.Elements().Where(x => x.Name.Namespace == ChartXml &&
            x.Name.LocalName is "catAx" or "dateAx" or "valAx"))
        {
            if (axes.Count == 4 || Val(axis, "axId") is not { } id || !axes.TryAdd(id, axis)) return false;
        }
        var values = axes.Values.Where(a => a.Name == ChartXml + "valAx").ToArray();
        if (values.Length is < 1 or > 2 || axes.Count - values.Length is < 1 or > 2) return false;
        if (values.Length == 2)
        {
            var right = values.Where(a => Val(a, "axPos") == "r").ToArray();
            if (right.Length == 0) right = values.Where(a => Val(a, "crosses") == "max").ToArray();
            if (right.Length != 1) return false;
            secondary = right[0];
        }

        var used = new HashSet<XElement>();
        XElement? shared = null;
        foreach (var group in groups)
        {
            var kind = group.Name.LocalName switch
            {
                "barChart" when Val(group, "barDir") == "col" => WorksheetChartKind.Column,
                "areaChart" => WorksheetChartKind.Area,
                "lineChart" => WorksheetChartKind.Line,
                _ => (WorksheetChartKind?)null
            };
            if (kind is null || !Enum.IsDefined(ReadGrouping(group)) ||
                group.Element(ChartXml + "ser") is null) return false;
            var ids = group.Elements(ChartXml + "axId").Take(3).Select(x => Attr(x, "val")).ToArray();
            if (ids.Length != 2 || !axes.TryGetValue(ids[0] ?? "", out var category) ||
                !axes.TryGetValue(ids[1] ?? "", out var value)) return false;
            if (category.Name == ChartXml + "valAx") (value, category) = (category, value);
            if (category.Name == ChartXml + "valAx" || value.Name != ChartXml + "valAx" ||
                Val(value, "crossAx") != Val(category, "axId") || ChartFlag(value, "delete") ||
                Val(value, "axPos") is not ("l" or "r")) return false;
            if (shared is not null && shared != category)
            {
                if (shared.Name != category.Name || !SameScale(shared, category)) return false;
            }
            shared ??= category;
            used.Add(value);
            used.Add(category);
            bool secondaryGroup = value == secondary;
            if (assignments.Values.Any(a => a.Kind == kind && a.SecondaryAxis == secondaryGroup)) return false;
            assignments.Add(group, new(kind.Value, secondaryGroup) { Grouping = ReadGrouping(group) });
        }
        return used.Count == axes.Count;

        static bool SameScale(XElement first, XElement second)
        {
            var a = first.Element(ChartXml + "scaling");
            var b = second.Element(ChartXml + "scaling");
            return (Val(a, "orientation") ?? "minMax") == (Val(b, "orientation") ?? "minMax") &&
                ChartNumber(a, "min") == ChartNumber(b, "min") && ChartNumber(a, "max") == ChartNumber(b, "max");
        }
    }
}
