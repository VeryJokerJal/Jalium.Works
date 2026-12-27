using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void PatchWorkbookRenames(PackageReader package, string workbookPart, XElement workbook,
        WorkbookWorksheetRename rename, Dictionary<string, XElement> parts)
    {
        var definitions = Items(Child(workbook, "sheets"), "sheet").Take(rename.Baseline.Sheets.Length).ToArray();
        if (definitions.Length != rename.Baseline.Sheets.Length)
            throw new InvalidDataException("源工作表列表无法匹配重命名。");
        var originalParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < definitions.Length; index++)
        {
            package.CheckCancellation();
            var definition = definitions[index];
            var sheet = rename.Baseline.Sheets[index];
            if (Attr(definition, "name") is not { } previous ||
                rename.Names.GetValueOrDefault(previous, previous) != sheet.Name ||
                RelationshipId(definition) is not { } id ||
                package.Related(workbookPart, sheet.IsChartSheet ? "chartsheet" : "worksheet", id) is not { } path)
                throw new InvalidDataException("无法匹配待重命名的源工作表。");
            if (previous != sheet.Name) definition.SetAttributeValue("name", sheet.Name);
            originalParts.Add(path);
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in originalParts)
        {
            Patch(path);
            foreach (var type in new[] { "table", "pivotTable", "chart", "chartEx", WorksheetAdvancedCharts.Relationship })
                foreach (var related in package.RelatedParts(path, type))
                {
                    Patch(related);
                    if (type == "pivotTable")
                        foreach (var cache in package.RelatedParts(related, "pivotCacheDefinition")) Patch(cache);
                }
            foreach (var drawing in package.RelatedParts(path, "drawing"))
                foreach (var type in new[] { "chart", "chartEx", WorksheetAdvancedCharts.Relationship })
                    foreach (var chart in package.RelatedParts(drawing, type)) Patch(chart);
        }
        foreach (var cache in package.RelatedParts(workbookPart, "pivotCacheDefinition")) Patch(cache);
        foreach (var name in Items(Child(workbook, "definedNames"), "definedName")) RewriteText(name);
        if (package.Related("", "extended-properties") is { } app &&
            (parts.GetValueOrDefault(app) ?? package.TryXml(app)) is { } properties &&
            PatchWorkbookSheetTitles(properties, rename))
            parts[app] = properties;
        parts[workbookPart] = workbook;

        void Patch(string path)
        {
            if (!visited.Add(path)) return;
            var xml = parts.GetValueOrDefault(path) ?? package.Xml(path);
            bool changed = false;
            int checkedNodes = 0;
            foreach (var node in xml.Descendants())
            {
                if ((checkedNodes++ & 2047) == 0) package.CheckCancellation();
                var ns = node.Name.Namespace;
                string local = node.Name.LocalName;
                if (ns == workbook.Name.Namespace && local == "hyperlink" && RelationshipId(node) is null)
                    changed |= RewriteAttribute(node.Attribute("location"), rename.Rewrite);
                if (ns == workbook.Name.Namespace && local == "cfvo" && Attr(node, "type") == "formula")
                    changed |= RewriteAttribute(node.Attribute("val"), rename.Rewrite);
                if (ns == workbook.Name.Namespace && local is ("worksheetSource" or "rangeSet") &&
                    (RelationshipId(node) is not { } reference ||
                     package.Related(path, "worksheet", reference) is { } owner && originalParts.Contains(owner)))
                {
                    changed |= RewriteAttribute(node.Attribute("sheet"), name => rename.Names.GetValueOrDefault(name, name));
                    changed |= RewriteAttribute(node.Attribute("name"), rename.Rewrite);
                }
                if (!node.HasElements && IsWorksheetRenameFormula(node.Name, workbook.Name.Namespace))
                    changed |= RewriteText(node);
            }
            if (changed) parts[path] = xml;
        }

        bool RewriteText(XElement node)
        {
            if (node.HasElements) return false;
            string original = node.Value;
            string rewritten = rename.Rewrite(original);
            if (rewritten == original) return false;
            node.Value = rewritten;
            return true;
        }
    }

    private static bool IsWorksheetRenameFormula(XName name, XNamespace spreadsheet)
    {
        if (name.Namespace == spreadsheet)
            return name.LocalName is "f" or "formula" or "formula1" or "formula2" or "calculatedColumnFormula" or "totalsRowFormula";
        if (name.Namespace == ChartXml || name.Namespace == StrictChartXml || name.Namespace == Chart2010 ||
            name.Namespace == Chart2014 || name.NamespaceName == "http://schemas.microsoft.com/office/drawing/2014/chartex")
            return name.LocalName == "f";
        return name.NamespaceName is ("http://schemas.microsoft.com/office/excel/2006/main" or
            "http://schemas.microsoft.com/office/spreadsheetml/2009/9/main" or
            "http://schemas.microsoft.com/office/spreadsheetml/2010/11/main") &&
            name.LocalName is ("f" or "formula" or "formula1" or "formula2");
    }

    private static bool RewriteAttribute(XAttribute? attribute, Func<string, string> transform)
    {
        if (attribute is null) return false;
        string value = transform(attribute.Value);
        if (value == attribute.Value) return false;
        attribute.Value = value;
        return true;
    }

    private static bool PatchWorkbookSheetTitles(XElement properties, WorkbookWorksheetRename rename) =>
        PatchWorkbookPartTitles(properties, (category, title) => category switch
        {
            "Worksheets" or "Charts" => rename.Names.GetValueOrDefault(title, title),
            "Named Ranges" => rename.Rewrite(title),
            _ => title
        });

    private static bool PatchWorkbookPartTitles(XElement properties, Func<string?, string, string?> rewrite)
    {
        XNamespace ns = properties.Name.Namespace;
        XNamespace variants = "http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes";
        var headings = properties.Element(ns + "HeadingPairs")?.Element(variants + "vector")?.Elements(variants + "variant").ToArray();
        var vector = properties.Element(ns + "TitlesOfParts")?.Element(variants + "vector");
        if (headings is null || vector is null || headings.Length % 2 != 0) return false;
        var titles = vector.Elements().ToArray();
        var counts = new int[headings.Length / 2];
        int total = 0;
        for (int group = 0; group < counts.Length; group++)
        {
            if (!int.TryParse(headings[group * 2 + 1].Element(variants + "i4")?.Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out int count) || count > titles.Length - total)
                return false;
            counts[group] = count;
            total += count;
        }
        if (total != titles.Length) return false;

        bool changed = false;
        int offset = 0;
        for (int group = 0; group < counts.Length; group++)
        {
            string? category = headings[group * 2].Element(variants + "lpstr")?.Value;
            int removed = 0, count = counts[group];
            for (int index = offset; index < offset + count; index++)
            {
                var item = titles[index];
                if (item.Name != variants + "lpstr" && item.Name != variants + "lpwstr") continue;
                var next = rewrite(category, item.Value);
                if (next == item.Value) continue;
                changed = true;
                if (next is null)
                {
                    item.Remove();
                    removed++;
                }
                else item.Value = next;
            }
            if (removed != 0)
            {
                headings[group * 2 + 1].Element(variants + "i4")!.Value = (count - removed).ToString(CultureInfo.InvariantCulture);
                total -= removed;
            }
            offset += count;
        }
        if (total != titles.Length) vector.SetAttributeValue("size", total);
        return changed;
    }
}
