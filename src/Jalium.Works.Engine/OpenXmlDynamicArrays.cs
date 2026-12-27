using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string DynamicArrayType = "XLDAPR";
    // Excel's metadata reader expects the lowercase extension URI used by its own writer.
    private const string DynamicArrayExtension = "{bdbb8cdc-fa1e-496e-a857-3c3f30c029c3}";
    private static readonly XNamespace DynamicArrayNamespace = "http://schemas.microsoft.com/office/spreadsheetml/2017/dynamicarray";

    private static XElement WriteDynamicArrayMetadata() => new(S + "metadata",
        new XAttribute(XNamespace.Xmlns + "xda", DynamicArrayNamespace),
        new XElement(S + "metadataTypes", new XAttribute("count", 1),
            new XElement(S + "metadataType", new XAttribute("name", DynamicArrayType),
                new XAttribute("minSupportedVersion", 120000), new XAttribute("copy", 1), new XAttribute("pasteAll", 1),
                new XAttribute("pasteValues", 1), new XAttribute("merge", 1), new XAttribute("splitFirst", 1),
                new XAttribute("rowColShift", 1), new XAttribute("clearFormats", 1), new XAttribute("clearComments", 1),
                new XAttribute("assign", 1), new XAttribute("coerce", 1), new XAttribute("cellMeta", 1))),
        new XElement(S + "futureMetadata", new XAttribute("name", DynamicArrayType), new XAttribute("count", 1),
            new XElement(S + "bk", new XElement(S + "extLst", new XElement(S + "ext",
                new XAttribute("uri", DynamicArrayExtension), new XElement(DynamicArrayNamespace + "dynamicArrayProperties",
                    new XAttribute("fDynamic", 1), new XAttribute("fCollapsed", 0)))))),
        new XElement(S + "cellMetadata", new XAttribute("count", 1),
            new XElement(S + "bk", new XElement(S + "rc", new XAttribute("t", 1), new XAttribute("v", 0)))));

    private static (HashSet<int> CellIndexes, bool HasUnsupportedMetadata) ReadDynamicArrayMetadata(XElement? metadata)
    {
        if (metadata is null) return ([], false);
        string?[] types = Items(Child(metadata, "metadataTypes"), "metadataType").Select(item => Attr(item, "name")).ToArray();
        int type = Array.IndexOf(types, DynamicArrayType) + 1;
        bool rich = types.Contains(RichMetadataType);
        bool other = types.Length != (rich ? 1 : 0) + (type > 0 ? 1 : 0) || !rich && Child(metadata, "valueMetadata") is not null;
        if (type == 0) return ([], other || !rich || Child(metadata, "cellMetadata") is not null);
        var future = Items(metadata, "futureMetadata").FirstOrDefault(item => Attr(item, "name") == DynamicArrayType);
        var dynamicIndexes = Items(future, "bk").Select((item, index) => (item, index)).Where(pair =>
            Items(Child(pair.item, "extLst"), "ext").Any(extension =>
                string.Equals(Attr(extension, "uri"), DynamicArrayExtension, StringComparison.OrdinalIgnoreCase) &&
                Attr(extension.Element(DynamicArrayNamespace + "dynamicArrayProperties"), "fDynamic") is "1" or "true"))
            .Select(pair => pair.index).ToHashSet();
        var result = new HashSet<int>();
        int cellIndex = 0;
        foreach (var block in Items(Child(metadata, "cellMetadata"), "bk"))
        {
            cellIndex++;
            if (Items(block, "rc").Any(item => Integer(Attr(item, "t"), -1) == type &&
                    dynamicIndexes.Contains(Integer(Attr(item, "v"), -1))))
                result.Add(cellIndex);
        }
        return (result, result.Count == 0 || other);
    }

    private static (Dictionary<CellAddress, CellRange> Anchors, HashSet<CellAddress> Destinations) ReadDynamicArrayCaches(
        PackageReader package, XElement sheet, HashSet<int> metadataIndexes, IReadOnlySet<string>? callableNames)
    {
        var anchors = new Dictionary<CellAddress, CellRange>();
        var destinations = new HashSet<CellAddress>();
        if (metadataIndexes.Count == 0 || callableNames is null) return (anchors, destinations);
        foreach (var row in Items(Child(sheet, "sheetData"), "row"))
        {
            package.CheckCancellation();
            foreach (var cell in Items(row, "c"))
            {
                if (!metadataIndexes.Contains(Integer(Attr(cell, "cm"), 0)) ||
                    !CellAddress.TryParse(Attr(cell, "r"), out var anchor) ||
                    Child(cell, "f") is not { } formula || Attr(formula, "t") != "array" ||
                    !WorkbookCalculation.IsSupportedSpillFormula("=" + formula.Value, callableNames) ||
                    !ParseDynamicRange(Attr(formula, "ref"), anchor, out var range) ||
                    range.Count > DocumentValidation.MaximumCells - destinations.Count)
                    continue;
                if (!anchors.TryAdd(anchor, range)) continue;
                for (int r = range.Top; r <= range.Bottom; r++)
                    for (int c = range.Left; c <= range.Right; c++)
                    {
                        var destination = new CellAddress(r, c);
                        if (destination != anchor) destinations.Add(destination);
                    }
            }
        }
        return (anchors, destinations);
    }

    private static bool ParseDynamicRange(string? value, CellAddress anchor, out CellRange range)
    {
        range = default;
        if (value is null) return false;
        int separator = value.IndexOf(':');
        if (!CellAddress.TryParse(separator < 0 ? value : value.AsSpan(0, separator), out var first) || first != anchor ||
            !CellAddress.TryParse(separator < 0 ? value : value.AsSpan(separator + 1), out var last) ||
            last.Row < anchor.Row || last.Column < anchor.Column)
            return false;
        range = new(anchor, last);
        return true;
    }
}
