using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static ImmutableArray<WorkbookTable> ReadTableParts(PackageReader package, XElement sheet, string sheetPart,
        int sheetIndex, ImmutableArray<WorksheetMerge> merges, HashSet<string> names, FilterImportContext filterContext,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var tables = ImmutableArray.CreateBuilder<WorkbookTable>();
        var seenParts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in Items(Child(sheet, "tableParts"), "tablePart"))
        {
            package.CheckCancellation();
            var tablePart = RelationshipId(edge) is { } relationship ? package.Related(sheetPart, "table", relationship) : null;
            var element = tablePart is null || !seenParts.Add(tablePart) ? null : package.TryXml(tablePart);
            if (element is null || element.Name.LocalName != "table" || Integer(Attr(element, "headerRowCount"), 1) != 1 ||
                Attr(element, "tableType") is not (null or "worksheet") || !TryTableRange(Attr(element, "ref"), out var range) ||
                names.Count >= WorkbookTables.MaximumTables)
            {
                notices.Add(Loss("XLS-TABLE", sheetPart, "部分结构化表格的部件或表格类型无法保留。单元格数据仍会读取。"));
                continue;
            }
            string name = Attr(element, "displayName") ?? Attr(element, "name") ?? "";
            int totalCount = Integer(Attr(element, "totalsRowCount"));
            var columns = ImmutableArray.CreateBuilder<WorkbookTableColumn>();
            bool lossy = element.Elements().Any(e => e.Name.LocalName is not ("autoFilter" or "sortState" or "tableColumns" or "tableStyleInfo"))
                || element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && !IsSpreadsheetRevisionUid(attribute) &&
                    attribute.Name != MarkupCompatibility + "Ignorable" && attribute.Name.LocalName is not
                    ("id" or "name" or "displayName" or "ref" or "tableType" or "headerRowCount" or "totalsRowCount" or "totalsRowShown" or "published"));
            var autoFilter = Child(element, "autoFilter");
            foreach (var column in Items(Child(element, "tableColumns"), "tableColumn"))
            {
                if (columns.Count >= WorkbookTables.MaximumColumns) break;
                var calculated = TableFormula(Child(column, "calculatedColumnFormula"));
                var totalFormula = TableFormula(Child(column, "totalsRowFormula"));
                var totals = ReadTableTotalsFunction(Attr(column, "totalsRowFunction"));
                lossy |= column.Elements().Any(e => e.Name.LocalName is not ("calculatedColumnFormula" or "totalsRowFormula"))
                    || column.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && !IsSpreadsheetRevisionUid(attribute) &&
                        attribute.Name.LocalName is not ("id" or "name" or "totalsRowFunction" or "totalsRowLabel"))
                    || Child(column, "calculatedColumnFormula")?.HasAttributes == true || Child(column, "totalsRowFormula")?.HasAttributes == true;
                if (totalFormula is not null) totals = WorkbookTableTotalsFunction.Custom;
                if (!Enum.IsDefined(totals) || totals == WorkbookTableTotalsFunction.Custom && totalFormula is null)
                {
                    lossy = true;
                    totals = WorkbookTableTotalsFunction.None;
                }
                var label = totals == WorkbookTableTotalsFunction.None ? Attr(column, "totalsRowLabel") : null;
                columns.Add(new(Attr(column, "name") ?? "", calculated, totals, label, totalFormula));
            }
            var style = Child(element, "tableStyleInfo");
            var tableStyle = new WorkbookTableStyle(Attr(style, "name"), On(style, "showRowStripes"), On(style, "showColumnStripes"),
                On(style, "showFirstColumn"), On(style, "showLastColumn"));
            var table = new WorkbookTable(package.Identity(TableIdentity(sheetIndex, tables.Count)), name,
                range, columns.ToImmutable(), totalCount == 1, tableStyle) { ShowFilterButtons = autoFilter is not null };
            if (autoFilter is not null)
            {
                if (TryReadFilter(autoFilter, filterContext, out var filter) && filter is not null && filter.Range == table.FilterRange)
                    table = table with { FilterColumns = filter.Columns };
                else lossy = true;
            }
            var sort = ReadWorksheetSort(Child(element, "sortState") ?? Child(autoFilter, "sortState"), filterContext,
                table.FilterRange, tablePart ?? sheetPart, notices);
            if (sort is not null)
            {
                if (WorksheetSorting.TableData(table) is { } data && data.Contains(sort.Range.Start) && data.Contains(sort.Range.End) &&
                    sort.Options.Orientation == WorksheetSortOrientation.Rows)
                    table = table with { SortState = WorksheetSorting.ForTable(sort, table) };
                else lossy = true;
            }
            if (totalCount is < 0 or > 1 || !WorkbookTables.Valid(table) || merges.Any(merge => merge.Range.Intersects(range)) ||
                tables.Any(existing => existing.Range.Intersects(range)) || !names.Add(name))
            {
                notices.Add(Loss("XLS-TABLE", tablePart ?? sheetPart, "表格区域、列、标题或名称未通过验证。单元格数据仍会读取。"));
                continue;
            }
            tables.Add(table);
            if (lossy)
                notices.Add(Loss("XLS-TABLE-METADATA", tablePart ?? sheetPart, "表格的高级样式、扩展、排序或表级筛选条件随原件保留。"));
        }
        return tables.ToImmutable();

        static bool On(XElement? element, string name) => Attr(element, name) is "1" or "true";

        static string? TableFormula(XElement? element)
            => element?.Value is { Length: > 0 } value ?
                "=" + WorkbookReferences.FutureFunctions(value.TrimStart('='), toOpenXml: false) : null;
    }

    private static XElement? WriteTableParts(PackageWriter package, WorkbookDocument workbook, Worksheet sheet, WorkbookCalculation calculation,
        IReadOnlyDictionary<WorksheetColorFilter, int> differential, IReadOnlyDictionary<WorksheetColorFilter, int> sortDifferential,
        int sheetIndex, List<(string Id, string Type, string Target)> relationships, ref int nextId)
    {
        var tables = sheet.Tables;
        if (tables.IsDefaultOrEmpty) return null;
        var entries = new XElement(S + "tableParts", new XAttribute("count", tables.Length));
        for (int index = 0; index < tables.Length; index++)
        {
            var table = tables[index];
            int id = ++nextId;
            string filename = $"table{id}.xml";
            string relationId = $"rIdTable{index + 1}";
            package.Identity(TableIdentity(sheetIndex, index), table.Id);
            var style = table.Style ?? new WorkbookTableStyle();
            var filters = ExportTableSlicerFilters(workbook, sheet, table, calculation);
            package.Add($"xl/tables/{filename}", new XElement(S + "table",
                new XAttribute("id", id), new XAttribute("name", table.Name), new XAttribute("displayName", table.Name),
                new XAttribute("ref", Range(table.Range)), table.HasTotalsRow ? new XAttribute("totalsRowCount", 1) : new XAttribute("totalsRowShown", 0),
                table.ShowFilterButtons || !filters.IsEmpty
                    ? WriteWorksheetFilter(new WorksheetFilter(table.FilterRange, filters), calculation, sheet.Id, differential) : null,
                WriteWorksheetSort(table.SortState, sortDifferential),
                new XElement(S + "tableColumns", new XAttribute("count", table.Columns.Length), table.Columns.Select((column, i) =>
                    new XElement(S + "tableColumn", new XAttribute("id", i + 1), new XAttribute("name", column.Title),
                        column.TotalsFunction == WorkbookTableTotalsFunction.None ? null :
                            new XAttribute("totalsRowFunction", WriteTableTotalsFunction(column.TotalsFunction)),
                        column.TotalsLabel is null ? null : new XAttribute("totalsRowLabel", column.TotalsLabel),
                        Formula("calculatedColumnFormula", column.CalculatedFormula), Formula("totalsRowFormula", column.TotalsFormula)))),
                new XElement(S + "tableStyleInfo", style.Name is { Length: > 0 } name ? new XAttribute("name", name) : null,
                    new XAttribute("showFirstColumn", style.HighlightFirst ? 1 : 0), new XAttribute("showLastColumn", style.HighlightLast ? 1 : 0),
                    new XAttribute("showRowStripes", style.RowStripes ? 1 : 0), new XAttribute("showColumnStripes", style.ColumnStripes ? 1 : 0))),
                SheetMime + "table+xml");
            entries.Add(new XElement(S + "tablePart", new XAttribute(R + "id", relationId)));
            relationships.Add((relationId, "table", $"../tables/{filename}"));
        }
        return entries;

        static string Range(CellRange range) => range.Start == range.End ? range.Start.ToString() : $"{range.Start}:{range.End}";
        static XElement? Formula(string element, string? value) => value is null ? null :
            new XElement(S + element, WorkbookReferences.FutureFunctions(value[1..], toOpenXml: true));
    }

    private static bool TryTableRange(string? value, out CellRange range)
    {
        range = default;
        if (value is null) return false;
        var parts = value.Split(':');
        if (parts.Length is < 1 or > 2 || !CellAddress.TryParse(parts[0], out var start) || !CellAddress.TryParse(parts[^1], out var end) ||
            start.Row > end.Row || start.Column > end.Column)
            return false;
        range = new(start, end);
        return true;
    }

    private static string TableIdentity(int sheet, int index) => $"sheet:{sheet}:table:{index}";

    private static WorkbookTableTotalsFunction ReadTableTotalsFunction(string? value) => value switch
    {
        null or "none" => WorkbookTableTotalsFunction.None, "sum" => WorkbookTableTotalsFunction.Sum,
        "min" => WorkbookTableTotalsFunction.Min, "max" => WorkbookTableTotalsFunction.Max, "average" => WorkbookTableTotalsFunction.Average,
        "count" => WorkbookTableTotalsFunction.Count, "countNums" => WorkbookTableTotalsFunction.CountNumbers,
        "stdDev" => WorkbookTableTotalsFunction.StdDev, "var" => WorkbookTableTotalsFunction.Variance,
        "custom" => WorkbookTableTotalsFunction.Custom, _ => (WorkbookTableTotalsFunction)(-1)
    };

    private static string WriteTableTotalsFunction(WorkbookTableTotalsFunction value) => value switch
    {
        WorkbookTableTotalsFunction.Sum => "sum", WorkbookTableTotalsFunction.Min => "min",
        WorkbookTableTotalsFunction.Max => "max", WorkbookTableTotalsFunction.Average => "average",
        WorkbookTableTotalsFunction.Count => "count", WorkbookTableTotalsFunction.CountNumbers => "countNums",
        WorkbookTableTotalsFunction.StdDev => "stdDev", WorkbookTableTotalsFunction.Variance => "var",
        WorkbookTableTotalsFunction.Custom => "custom", _ => "none"
    };
}
