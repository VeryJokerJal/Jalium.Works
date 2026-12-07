using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static WorksheetDataTable? ReadDataTableDefinition(PackageReader package, XElement cell,
        XElement formula, CellAddress address, int sheet)
    {
        if (!IsNativeDataTableAnchor(cell, formula) || address.Row == 0 || address.Column == 0 ||
            !ParseDynamicRange(Attr(formula, "ref"), address, out var output) ||
            !CellAddress.TryParse(Attr(formula, "r1"), out var first) ||
            Flag(formula, "del1") || Flag(formula, "del2"))
            return null;
        CellAddress? rowInput = null, columnInput = null;
        if (Flag(formula, "dt2D"))
        {
            if (!CellAddress.TryParse(Attr(formula, "r2"), out var second)) return null;
            rowInput = first;
            columnInput = second;
        }
        else if (Flag(formula, "dtr")) rowInput = first;
        else columnInput = first;
        var table = new WorksheetDataTable(package.Identity($"dataTable:{sheet}:{address}"),
            new(new(address.Row - 1, address.Column - 1), output.End), rowInput, columnInput);
        return WorkbookDataTables.ValidDefinition(table) ? table : null;
    }

    private static bool IsNativeDataTableAnchor(XElement cell, XElement formula) =>
        Attr(formula, "t") == "dataTable" && !formula.HasElements && formula.Value.Length == 0 &&
        HasOnlyAttributes(formula, "t", "ref", "dt2D", "dtr", "r1", "r2", "ca", "del1", "del2") &&
        HasOnlyAttributes(cell, "r", "s", "t") && cell.Elements().All(child =>
            child == formula || child.Name == cell.Name.Namespace + "v" && !child.HasElements && !child.HasAttributes);

    private static ImmutableArray<WorksheetDataTable> ReadDataTableResults(PackageReader package, string part,
        List<WorksheetDataTable> definitions, ImmutableDictionary<CellAddress, Cell>.Builder cells,
        ImmutableArray<WorksheetMerge> merges, ImmutableArray<WorkbookTable> tables, ImmutableArray<WorksheetArrayFormula> arrays,
        IEnumerable<CellRange> spills, ref int count, ref int resultCount,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (definitions.Count == 0) return [];
        var result = ImmutableArray.CreateBuilder<WorksheetDataTable>();
        foreach (var table in definitions)
        {
            package.CheckCancellation();
            var range = table.Range;
            if (count >= WorkbookLegacyArrays.MaximumArrays || resultCount + table.Output.Count > WorkbookDataTables.MaximumWorkbookResults ||
                definitions.Any(other => other != table && (other.Range.Intersects(range) ||
                    other.RowInput is { } row && table.Output.Contains(row) ||
                    other.ColumnInput is { } column && table.Output.Contains(column))) ||
                merges.Any(merge => merge.Range.Intersects(range) ||
                    table.RowInput is { } row && merge.Range.Contains(row) ||
                    table.ColumnInput is { } column && merge.Range.Contains(column)) ||
                arrays.Any(array => array.Range.Intersects(range) ||
                    table.RowInput is { } row && array.Range.Contains(row) ||
                    table.ColumnInput is { } column && array.Range.Contains(column)) ||
                tables.Any(native => native.Range.Intersects(range)) || spills.Any(spill => spill.Intersects(table.Output)) ||
                WorkbookLegacyArrays.Addresses(table.Output).Any(address => cells.GetValueOrDefault(address)?.IsFormula == true))
            {
                notices.Add(Loss("XLS-DATA-TABLE", $"{part}!{table.Output.Start}", "部分模拟运算表的范围或输入格无法安全解析，原始设置保留在源文件中。"));
                continue;
            }
            var values = ImmutableArray.CreateBuilder<FormulaValue?>((int)table.Output.Count);
            foreach (var address in WorkbookLegacyArrays.Addresses(table.Output))
            {
                package.CheckCancellation();
                var cell = cells.GetValueOrDefault(address);
                values.Add(cell is { Input.Length: > 0 } or { ValueKind: not CellValueKind.Auto } ? FormulaValue.FromCell(cell) : null);
                if (cell?.Style is { } style) cells[address] = new("", Style: style);
                else cells.Remove(address);
            }
            result.Add(table with { ImportedResults = values.MoveToImmutable() });
            count++;
            resultCount += (int)table.Output.Count;
        }
        return result.ToImmutable();
    }

    private static Dictionary<CellAddress, WorksheetDataTable> DataTableOutputCells(ImmutableArray<WorksheetDataTable> tables)
    {
        var result = new Dictionary<CellAddress, WorksheetDataTable>();
        foreach (var table in tables)
            foreach (var address in WorkbookLegacyArrays.Addresses(table.Output))
                result.Add(address, table);
        return result;
    }

    private static XElement DataTableFormula(XNamespace ns, WorksheetDataTable table, bool pending) =>
        new(ns + "f", new XAttribute("t", "dataTable"), new XAttribute("ref", table.Output.ToString()),
            new XAttribute("dt2D", table.RowInput.HasValue && table.ColumnInput.HasValue ? 1 : 0),
            new XAttribute("dtr", table.RowInput.HasValue ? 1 : 0),
            new XAttribute("r1", (table.RowInput ?? table.ColumnInput)!.Value.ToString()),
            table.RowInput.HasValue && table.ColumnInput is { } column ? new XAttribute("r2", column.ToString()) : null,
            pending ? new XAttribute("ca", 1) : null);

    private static void WriteDataTableCell(XElement cell, FormulaInspection result, WorksheetDataTable table, CellAddress address)
    {
        if (address == table.Output.Start && Child(cell, "f") is null)
            cell.Add(DataTableFormula(cell.Name.Namespace, table, result.NeedsRecalculation));
        var value = result.DisplayValue;
        WriteCellValue(cell, IsPortableCache(value) ? value : FormulaValue.Blank, formula: true);
    }

    private static bool ClearNativeDataTableCell(XElement cell, CellAddress address,
        WorksheetDataTable? before, WorksheetDataTable? after)
    {
        var formula = Child(cell, "f");
        bool oldAnchor = before?.Output.Start == address;
        if (formula is not null ? !oldAnchor || !IsNativeDataTableAnchor(cell, formula) : !IsSimplePackageCell(cell))
            throw new InvalidDataException($"模拟运算表结果格 {address} 包含无法安全更新的原始内容。");
        bool shared = Attr(cell, "t") == "s";
        cell.RemoveNodes();
        cell.SetAttributeValue("t", null);
        if (formula is not null && before is not null && after is not null && before.HasSameDefinition(after))
            cell.Add(formula);
        return shared;
    }

    private static void PatchDataTableIdentities(XElement map, int sheet, WorkbookDataTablePackageEdit edit)
    {
        var changed = edit.Before.Concat(edit.After).Select(table => $"dataTable:{sheet}:{table.Output.Start}").ToHashSet();
        map.Elements(Id + "object").Where(item => Attr(item, "key") is { } key && changed.Contains(key)).Remove();
        foreach (var table in edit.After)
            map.Add(new XElement(Id + "object", new XAttribute("key", $"dataTable:{sheet}:{table.Output.Start}"), new XAttribute("id", table.Id)));
    }
}
