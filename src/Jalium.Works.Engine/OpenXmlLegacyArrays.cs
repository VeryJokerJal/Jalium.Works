using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string LegacyFormulaExtensionUri = "{F40C6DA2-3B3B-42A5-9977-A42F878DAE51}";
    private static readonly XNamespace LegacyFormulaNamespace = "urn:jalium:works:spreadsheet:formula-settings:1";

    private static bool IsLegacyFormulaExtension(XElement element) =>
        Attr(element, "uri") == LegacyFormulaExtensionUri && element.Elements().Take(2).ToArray() is [var setting] &&
        setting.Name == LegacyFormulaNamespace + "formulaSettings";

    private static bool ReadLegacyFormulaMode(XElement workbook) =>
        Items(Child(workbook, "extLst"), "ext").FirstOrDefault(IsLegacyFormulaExtension)?.Element(LegacyFormulaNamespace + "formulaSettings")
            is { } setting && Attr(setting, "implicitIntersection") is "1" or "true";

    private static XElement? WriteLegacyFormulaMode(bool enabled) => !enabled ? null :
        new XElement(S + "extLst", new XElement(S + "ext", new XAttribute("uri", LegacyFormulaExtensionUri),
            new XElement(LegacyFormulaNamespace + "formulaSettings", new XAttribute("implicitIntersection", 1))));

    private static bool TryLegacyArray(XElement cell, XElement formula, CellAddress address, out CellRange range)
    {
        range = default;
        return Attr(formula, "t") == "array" && Attr(cell, "cm") is null or "0" &&
            ParseDynamicRange(Attr(formula, "ref"), address, out range) && WorkbookLegacyArrays.IsRange(range);
    }

    private static ImmutableArray<WorksheetArrayFormula> ReadLegacyArrays(PackageReader package, string part, int sheetIndex,
        ImmutableDictionary<CellAddress, Cell>.Builder cells, List<CellRange> ranges, ImmutableArray<WorksheetMerge> merges,
        ImmutableArray<WorkbookTable> tables, ref int total, ref int totalCells, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var declarations = ImmutableArray.CreateBuilder<WorksheetArrayFormula>();
        foreach (var range in ranges)
        {
            package.CheckCancellation();
            if (total >= WorkbookLegacyArrays.MaximumArrays || totalCells + range.Count > WorkbookLegacyArrays.MaximumWorkbookArrayCells ||
                declarations.Any(item => item.Range.Intersects(range)) || merges.Any(item => item.Range.Intersects(range)) ||
                tables.Any(item => item.Range.Intersects(range)) ||
                WorkbookLegacyArrays.Addresses(range).Any(address => address != range.Start && cells.GetValueOrDefault(address)?.IsFormula == true))
            {
                if (!notices.Any(notice => notice.Code == "XLS-CSE-LIMITED" && notice.Location == part))
                    notices.Add(Loss("XLS-CSE-LIMITED", part, "重叠或超出预算的固定数组保留在原始文件中。"));
                continue;
            }
            var cache = ImmutableDictionary.CreateBuilder<CellAddress, FormulaValue>();
            foreach (var address in WorkbookLegacyArrays.Addresses(range))
            {
                if (!cells.TryGetValue(address, out var cell)) continue;
                if (address == range.Start)
                {
                    if (cell.ImportedCache is { } imported)
                        cache.Add(address, FormulaValue.FromCell(new(imported, cell.ImportedCacheKind ?? CellValueKind.Auto)));
                    continue;
                }
                var value = FormulaValue.FromCell(cell);
                if (value.Kind != FormulaValueKind.Blank) cache.Add(address, value);
                if (cell.Style is { } style) cells[address] = new Cell("", Style: style);
                else cells.Remove(address);
            }
            declarations.Add(new(package.Identity($"cse:{sheetIndex}:{range.Start}"), range) { ImportedResults = cache.ToImmutable() });
            total++;
            totalCells += (int)range.Count;
        }
        return declarations.ToImmutable();
    }
}
