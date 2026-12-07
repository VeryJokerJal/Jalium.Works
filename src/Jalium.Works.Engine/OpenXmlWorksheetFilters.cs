using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string FilterDatabaseName = "_xlnm._FilterDatabase";

    private static WorksheetFilter? ReadWorksheetFilter(XElement? node, FilterImportContext context, string location,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (node is null) return null;
        if (TryReadFilter(node, context, out var filter)) return filter;

        notices.Add(Loss("XLS-AUTOFILTER", location, "此筛选的范围或条件超出支持范围。原文件保留筛选设置和已隐藏行。"));
        return null;
    }

    private static bool TryReadFilter(XElement node, FilterImportContext context, out WorksheetFilter? filter)
    {
        filter = null;
        return Attr(node, "ref") is { } reference && ParseCellRange(reference, out var range) &&
            node.Attributes().All(attribute => attribute.IsNamespaceDeclaration || attribute.Name == "ref" || IsSpreadsheetRevisionUid(attribute)) &&
            TryReadFilterColumns(node, range, context, out filter);
    }

    private static bool TryReadFilterColumns(XElement parent, CellRange range, FilterImportContext context, out WorksheetFilter? filter)
    {
        filter = null;
        var columns = ImmutableArray.CreateBuilder<WorksheetFilterColumn>();
        var used = new HashSet<int>();
        foreach (var item in parent.Elements())
        {
            if (item.Name == parent.Name.Namespace + "sortState") continue;
            if (item.Name != parent.Name.Namespace + "filterColumn" ||
                !int.TryParse(Attr(item, "colId"), NumberStyles.None, CultureInfo.InvariantCulture, out int column) ||
                column > range.Right - range.Left || !used.Add(column) ||
                !HasOnlyAttributes(item, "colId", "hiddenButton", "showButton") ||
                Attr(item, "hiddenButton") is "1" or "true" || Attr(item, "showButton") is "0" or "false")
                return false;
            var children = item.Elements().Take(2).ToArray();
            if (children.Length == 0) continue;
            if (children.Length != 1)
                return false;
            var condition = children[0].Name.Namespace == parent.Name.Namespace
                ? children[0] : ReadX14Choice(children[0], "iconFilter");
            if (condition is null) return false;
            if (condition.Name.LocalName == "dynamicFilter" && !condition.HasElements &&
                Attr(condition, "type") == "null" && HasOnlyAttributes(condition, "type")) continue;
            var criteria = ReadFilterCriteria(condition, context);
            if (criteria is null || !WorksheetFilters.Valid(new WorksheetFilterColumn(column, criteria)))
                return false;
            columns.Add(new WorksheetFilterColumn(column, criteria));
        }
        filter = new WorksheetFilter(range, columns.ToImmutable());
        return WorksheetFilters.Fits(filter);
    }

    private static WorksheetFilterCriteria? ReadFilterCriteria(XElement node, FilterImportContext context)
    {
        if (node.Name.LocalName == "filters" && HasOnlyAttributes(node, "blank", "calendarType") &&
            Attr(node, "calendarType") is null or "none" or "gregorian")
        {
            var values = ImmutableArray.CreateBuilder<string>();
            var dates = ImmutableArray.CreateBuilder<WorksheetFilterDateGroup>();
            foreach (var child in node.Elements())
            {
                if (child.Name.Namespace != node.Name.Namespace || child.HasElements ||
                    values.Count + dates.Count >= WorksheetFilters.MaximumValues) return null;
                if (child.Name.LocalName == "filter" && Attr(child, "val") is { } value && HasOnlyAttributes(child, "val"))
                    values.Add(value);
                else if (child.Name.LocalName == "dateGroupItem" && ReadFilterDate(child) is { } group)
                    dates.Add(group);
                else return null;
            }
            return new WorksheetValueFilter(values.Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray(),
                Attr(node, "blank") is "1" or "true") { DateGroups = [.. dates.Distinct()] };
        }
        if (node.Name.LocalName == "top10")
        {
            if (node.HasElements || !HasOnlyAttributes(node, "top", "percent", "val", "filterVal") ||
                !double.TryParse(Attr(node, "val"), NumberStyles.Float, CultureInfo.InvariantCulture, out double count) ||
                count is < 1 or > 500 || count != Math.Truncate(count) ||
                Attr(node, "top") is not (null or "0" or "1" or "false" or "true") ||
                Attr(node, "percent") is not (null or "0" or "1" or "false" or "true")) return null;
            return new WorksheetRankFilter((int)count, Attr(node, "top") is not ("0" or "false"), Attr(node, "percent") is "1" or "true");
        }
        if (!node.HasElements)
        {
            if (node.Name.LocalName == "colorFilter") return context.ReadColor(node);
            if (node.Name.LocalName == "iconFilter") return ReadIconFilter(node);
            if (node.Name.LocalName == "dynamicFilter") return context.ReadDynamic(node);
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

    private static WorksheetFilterDateGroup? ReadFilterDate(XElement element)
    {
        if (!HasOnlyAttributes(element, "year", "month", "day", "hour", "minute", "second", "dateTimeGrouping") ||
            Part("year") is not { } year) return null;
        var group = new WorksheetFilterDateGroup(year, Part("month"), Part("day"), Part("hour"), Part("minute"), Part("second"));
        if (Attr(element, "dateTimeGrouping") != DateLevelToken(group.Level) ||
            (int)group.Level != element.Attributes().Count(attribute => !attribute.IsNamespaceDeclaration &&
                attribute.Name.LocalName is not ("year" or "dateTimeGrouping"))) return null;
        return group;

        int? Part(string name) => int.TryParse(Attr(element, name), NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;
    }

    private static string DateLevelToken(WorksheetFilterDateLevel level) => level.ToString().ToLowerInvariant();

    private static bool IsSpreadsheetRevisionUid(XAttribute attribute) => attribute.Name.LocalName == "uid" &&
        attribute.Name.NamespaceName is "http://schemas.microsoft.com/office/spreadsheetml/2014/revision" or
            "http://schemas.microsoft.com/office/spreadsheetml/2016/revision3";

    private static bool HasOnlyAttributes(XElement element, params string[] names) =>
        element.Attributes().All(attribute => attribute.IsNamespaceDeclaration ||
            attribute.Name.Namespace == XNamespace.None && names.Contains(attribute.Name.LocalName, StringComparer.Ordinal));

    private static XElement? WriteWorksheetFilter(WorksheetFilter? filter, WorkbookCalculation calculation, Guid sheetId,
        IReadOnlyDictionary<WorksheetColorFilter, int> differential)
    {
        if (filter is null) return null;
        return new XElement(S + "autoFilter", new XAttribute("ref", FilterRangeText(filter.Range)),
            filter.Columns.OrderBy(column => column.Column).Select(column => new XElement(S + "filterColumn",
                new XAttribute("colId", column.Column), WriteFilterCriteria(column.Criteria,
                    column.Criteria is WorksheetRankFilter or WorksheetDynamicFilter
                        ? calculation.GetFilterBounds(sheetId, filter.Range, column.Column, column.Criteria) : null, differential))));
    }

    private static XElement WriteFilterCriteria(WorksheetFilterCriteria criteria, WorksheetFilterBounds? bounds,
        IReadOnlyDictionary<WorksheetColorFilter, int> differential) => criteria switch
    {
        WorksheetValueFilter values => new XElement(S + "filters", values.IncludeBlank ? new XAttribute("blank", 1) : null,
            values.Values.Select(value => new XElement(S + "filter", new XAttribute("val", value))),
            values.DateGroups.Select(date => new XElement(S + "dateGroupItem", new XAttribute("year", date.Year),
                date.Month is { } month ? new XAttribute("month", month) : null, date.Day is { } day ? new XAttribute("day", day) : null,
                date.Hour is { } hour ? new XAttribute("hour", hour) : null, date.Minute is { } minute ? new XAttribute("minute", minute) : null,
                date.Second is { } second ? new XAttribute("second", second) : null, new XAttribute("dateTimeGrouping", DateLevelToken(date.Level))))),
        WorksheetRankFilter rank => new XElement(S + "top10", new XAttribute("top", rank.Top ? 1 : 0),
            new XAttribute("percent", rank.Percent ? 1 : 0), new XAttribute("val", rank.Count),
            bounds is { } rankBounds ? new XAttribute("filterVal", rankBounds.Minimum) : null),
        WorksheetDynamicFilter time => new XElement(S + "dynamicFilter", new XAttribute("type", DynamicFilterToken(time.Kind)),
            bounds is { } dynamicBounds ? new XAttribute("val", dynamicBounds.Minimum) : null,
            bounds?.Maximum is { } maximum ? new XAttribute("maxVal", maximum) : null),
        WorksheetColorFilter color => new XElement(S + "colorFilter", new XAttribute("dxfId", differential[color]),
            color.Target == WorksheetFilterVisualKind.FontColor ? new XAttribute("cellColor", 0) : null),
        WorksheetIconFilter icon => WriteIconFilter(icon),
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
        var explicitRows = hidden.Concat(sheet.RowHeights.Keys).Concat(sheet.AutomaticRowHeights?.Keys ?? [])
            .Concat(outline.Coordinates).Distinct().Order().ToArray();
        var blank = new Cell("");
        var records = sheet.Cells.Concat(sheet.Notes.Keys.Union(sheet.CommentThreads.Keys).Union(spillDestinations).Where(address => !sheet.Cells.ContainsKey(address))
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

    private static WorkbookDocument SeparateFilteredRows(WorkbookDocument workbook, Dictionary<Guid, ImmutableArray<int>> verifiedManualRows,
        IReadOnlyDictionary<WorksheetDynamicFilter, WorksheetFilterBounds> dynamicBounds)
    {
        if (!workbook.Sheets.Any(sheet => HasFilters(sheet) && !sheet.ManuallyHiddenRows.IsEmpty))
            return workbook;
        var calculation = new WorkbookCalculation(workbook, dynamicBounds);
        var sheets = workbook.Sheets;
        for (int i = 0; i < sheets.Length; i++)
        {
            var sheet = sheets[i];
            if (!HasFilters(sheet) || sheet.ManuallyHiddenRows.IsEmpty) continue;
            var visibility = calculation.GetRowVisibility(sheet.Id);
            if (!visibility.IsComplete || visibility.FilteredRows.IsEmpty) continue;
            var explicitRows = verifiedManualRows.GetValueOrDefault(sheet.Id, []);
            var manual = sheet.ManuallyHiddenRows.Where(row => visibility.FilteredRows.BinarySearch(row) < 0 ||
                explicitRows.BinarySearch(row) >= 0).ToImmutableArray();
            if (manual.Length != sheet.ManuallyHiddenRows.Length)
                sheets = sheets.SetItem(i, sheet with { ManuallyHiddenRows = manual });
        }
        return workbook with { Sheets = sheets };

        bool HasFilters(Worksheet sheet) => WorksheetFilters.HasActive(sheet) || !WorkbookSlicers.TableFilters(workbook, sheet).IsEmpty;
    }
}
