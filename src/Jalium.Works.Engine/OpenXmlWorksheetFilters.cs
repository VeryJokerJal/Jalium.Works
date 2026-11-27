using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string FilterDatabaseName = "_xlnm._FilterDatabase";

    private static WorksheetFilter? ReadWorksheetFilter(XElement? node, string location,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (node is null) return null;
        if (Attr(node, "ref") is { } reference && ParseCellRange(reference, out var range) &&
            HasOnlyAttributes(node, "ref") && TryReadFilterColumns(node, range, out var filter))
            return filter;

        notices.Add(Loss("XLS-AUTOFILTER", location, "此筛选的范围或条件超出支持范围。原文件保留筛选设置和已隐藏行。"));
        return null;
    }

    private static bool TryReadFilterColumns(XElement parent, CellRange range, out WorksheetFilter? filter)
    {
        filter = null;
        var columns = ImmutableArray.CreateBuilder<WorksheetFilterColumn>();
        var used = new HashSet<int>();
        foreach (var item in parent.Elements())
        {
            if (item.Name != parent.Name.Namespace + "filterColumn" ||
                !int.TryParse(Attr(item, "colId"), NumberStyles.None, CultureInfo.InvariantCulture, out int column) ||
                column > range.Right - range.Left || !used.Add(column) ||
                !HasOnlyAttributes(item, "colId", "hiddenButton", "showButton") ||
                Attr(item, "hiddenButton") is "1" or "true" || Attr(item, "showButton") is "0" or "false")
                return false;
            var children = item.Elements().Take(2).ToArray();
            if (children.Length == 0) continue;
            if (children.Length != 1 || children[0].Name.Namespace != parent.Name.Namespace)
                return false;
            var criteria = ReadFilterCriteria(children[0]);
            if (criteria is null || !WorksheetFilters.Valid(new WorksheetFilterColumn(column, criteria)))
                return false;
            columns.Add(new WorksheetFilterColumn(column, criteria));
        }
        filter = new WorksheetFilter(range, columns.ToImmutable());
        return WorksheetFilters.Fits(filter);
    }

    private static WorksheetFilterCriteria? ReadFilterCriteria(XElement node)
    {
        if (node.Name.LocalName == "filters" && HasOnlyAttributes(node, "blank", "calendarType") &&
            Attr(node, "calendarType") is null or "none" or "gregorian")
        {
            var values = ImmutableArray.CreateBuilder<string>();
            foreach (var child in node.Elements())
            {
                if (child.Name != node.Name.Namespace + "filter" || child.HasElements ||
                    Attr(child, "val") is not { } value || !HasOnlyAttributes(child, "val") ||
                    values.Count == WorksheetFilters.MaximumValues)
                    return null;
                values.Add(value);
            }
            return new WorksheetValueFilter(values.Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray(),
                Attr(node, "blank") is "1" or "true");
        }
        if (node.Name.LocalName != "customFilters" || !HasOnlyAttributes(node, "and"))
            return null;
        var comparisons = ImmutableArray.CreateBuilder<WorksheetFilterComparison>();
        foreach (var child in node.Elements())
        {
            if (child.Name != node.Name.Namespace + "customFilter" || child.HasElements ||
                Attr(child, "val") is not { } value || !HasOnlyAttributes(child, "val", "operator") ||
                comparisons.Count == WorksheetFilters.MaximumComparisons)
                return null;
            var operation = Attr(child, "operator") switch
            {
                null or "equal" => WorksheetFilterOperator.Equal,
                "notEqual" => WorksheetFilterOperator.NotEqual,
                "lessThan" => WorksheetFilterOperator.Less,
                "lessThanOrEqual" => WorksheetFilterOperator.LessOrEqual,
                "greaterThan" => WorksheetFilterOperator.Greater,
                "greaterThanOrEqual" => WorksheetFilterOperator.GreaterOrEqual,
                _ => (WorksheetFilterOperator?)null
            };
            if (operation is null) return null;
            comparisons.Add(new WorksheetFilterComparison(operation.Value, value));
        }
        return new WorksheetComparisonFilter(comparisons.ToImmutable(), Attr(node, "and") is "1" or "true");
    }

    private static bool HasOnlyAttributes(XElement element, params string[] names) =>
        element.Attributes().All(attribute => attribute.IsNamespaceDeclaration ||
            attribute.Name.Namespace == XNamespace.None && names.Contains(attribute.Name.LocalName, StringComparer.Ordinal));

    private static XElement? WriteWorksheetFilter(WorksheetFilter? filter)
    {
        if (filter is null) return null;
        return new XElement(S + "autoFilter", new XAttribute("ref", FilterRangeText(filter.Range)),
            filter.Columns.OrderBy(column => column.Column).Select(column => new XElement(S + "filterColumn",
                new XAttribute("colId", column.Column), WriteFilterCriteria(column.Criteria))));
    }

    private static XElement WriteFilterCriteria(WorksheetFilterCriteria criteria) => criteria switch
    {
        WorksheetValueFilter values => new XElement(S + "filters", values.IncludeBlank ? new XAttribute("blank", 1) : null,
            values.Values.Select(value => new XElement(S + "filter", new XAttribute("val", value)))),
        WorksheetComparisonFilter comparisons => new XElement(S + "customFilters", comparisons.MatchAll ? new XAttribute("and", 1) : null,
            comparisons.Comparisons.Select(item => new XElement(S + "customFilter",
                new XAttribute("operator", item.Operator switch
                {
                    WorksheetFilterOperator.Equal => "equal",
                    WorksheetFilterOperator.NotEqual => "notEqual",
                    WorksheetFilterOperator.Less => "lessThan",
                    WorksheetFilterOperator.LessOrEqual => "lessThanOrEqual",
                    WorksheetFilterOperator.Greater => "greaterThan",
                    _ => "greaterThanOrEqual"
                }), new XAttribute("val", item.Value)))),
        _ => throw new InvalidOperationException("无法写入未知的筛选条件。")
    };

    private static string FilterRangeText(CellRange range, bool absolute = false)
    {
        string Format(int row, int column) => absolute
            ? "$" + CellAddress.ColumnLabel(column) + "$" + (row + 1).ToString(CultureInfo.InvariantCulture)
            : new CellAddress(row, column).ToString();
        return Format(range.Top, range.Left) + ":" + Format(range.Bottom, range.Right);
    }

    private static IEnumerable<(int Index, bool Hidden, IEnumerable<KeyValuePair<CellAddress, Cell>> Cells)> WorksheetRowsForExport(
        Worksheet sheet, ImmutableArray<int> hidden, OutlineAxisExport outline, IReadOnlySet<CellAddress> spillDestinations)
    {
        int cursor = 0;
        var explicitRows = hidden.Concat(sheet.RowHeights.Keys).Concat(outline.Coordinates).Distinct().Order().ToArray();
        var blank = new Cell("");
        var records = sheet.Cells.Concat(sheet.Notes.Keys.Union(spillDestinations).Where(address => !sheet.Cells.ContainsKey(address))
            .Select(address => KeyValuePair.Create(address, blank)));
        foreach (var cells in records.OrderBy(item => item.Key).GroupBy(item => item.Key.Row))
        {
            while (cursor < explicitRows.Length && explicitRows[cursor] < cells.Key)
            {
                int row = explicitRows[cursor++];
                yield return (row, hidden.BinarySearch(row) >= 0, []);
            }
            if (cursor < explicitRows.Length && explicitRows[cursor] == cells.Key) cursor++;
            yield return (cells.Key, hidden.BinarySearch(cells.Key) >= 0, cells);
        }
        while (cursor < explicitRows.Length)
        {
            int row = explicitRows[cursor++];
            yield return (row, hidden.BinarySearch(row) >= 0, []);
        }
    }

    private static WorkbookDocument SeparateFilteredRows(WorkbookDocument workbook, Dictionary<Guid, ImmutableArray<int>> verifiedManualRows)
    {
        if (!workbook.Sheets.Any(sheet => sheet.AutoFilter is { Columns.IsEmpty: false } && !sheet.ManuallyHiddenRows.IsEmpty))
            return workbook;
        var calculation = new WorkbookCalculation(workbook);
        var sheets = workbook.Sheets;
        for (int i = 0; i < sheets.Length; i++)
        {
            var sheet = sheets[i];
            if (sheet.AutoFilter is not { Columns.IsEmpty: false } || sheet.ManuallyHiddenRows.IsEmpty) continue;
            var visibility = calculation.GetRowVisibility(sheet.Id);
            if (!visibility.IsComplete || visibility.FilteredRows.IsEmpty) continue;
            var explicitRows = verifiedManualRows.GetValueOrDefault(sheet.Id, []);
            var manual = sheet.ManuallyHiddenRows.Where(row => visibility.FilteredRows.BinarySearch(row) < 0 ||
                explicitRows.BinarySearch(row) >= 0).ToImmutableArray();
            if (manual.Length != sheet.ManuallyHiddenRows.Length)
                sheets = sheets.SetItem(i, sheet with { ManuallyHiddenRows = manual });
        }
        return workbook with { Sheets = sheets };
    }
}
