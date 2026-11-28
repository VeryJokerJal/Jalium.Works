using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string AdvancedCriteriaName = "_xlnm.Criteria";
    private const string AdvancedExtractName = "_xlnm.Extract";
    private const string AdvancedFilterRelationship = "https://works.jalium.app/relationships/worksheet-advanced-filter";
    private static readonly XNamespace AdvancedFilterXml = "https://works.jalium.app/worksheet-advanced-filter/1";

    private static WorkbookDocument ReadAdvancedFilters(PackageReader package, WorkbookDocument workbook,
        XElement? definedNames, IReadOnlyList<Guid?> scopes, IReadOnlyList<(string Part, bool InPlace)> marks,
        IReadOnlyDictionary<Guid, ImmutableArray<int>> verifiedManualRows, HashSet<XElement> consumed,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var names = new Dictionary<(Guid Sheet, string Name), (WorksheetRangeAddress Address, XElement Node)>();
        foreach (var item in Items(definedNames, "definedName"))
        {
            string name = (Attr(item, "name") ?? "").ToUpperInvariant();
            if (name != FilterDatabaseName.ToUpperInvariant() && name != AdvancedCriteriaName.ToUpperInvariant() &&
                name != AdvancedExtractName.ToUpperInvariant()) continue;
            int scope = Integer(Attr(item, "localSheetId"), -1);
            if (scope < 0 || scope >= scopes.Count || scopes[scope] is not { } sheet ||
                !WorksheetRangeAddress.TryParse(workbook, sheet, item.Value, out var address)) continue;
            names.TryAdd((sheet, name), (address, item));
        }

        var databaseSheets = names.Keys.Where(key => key.Name == FilterDatabaseName.ToUpperInvariant())
            .Select(key => key.Sheet).ToHashSet();
        var foreignExtracts = names.Where(item => item.Key.Name == AdvancedExtractName.ToUpperInvariant() &&
            !databaseSheets.Contains(item.Key.Sheet)).Select(item => item.Value).Take(2).ToArray();
        var sheets = workbook.Sheets;
        var sheetIds = sheets.Select(sheet => sheet.Id).ToHashSet();
        for (int index = 0; index < sheets.Length; index++)
        {
            package.CheckCancellation();
            var sheet = sheets[index];
            var (part, inPlace) = marks[index];
            var imported = package.Related(part, AdvancedFilterRelationship) is { } supplemental
                ? ReadAdvancedFilterSupplement(package.TryXml(supplemental), workbook, sheet, inPlace) : null;
            names.TryGetValue((sheet.Id, FilterDatabaseName.ToUpperInvariant()), out var database);
            names.TryGetValue((sheet.Id, AdvancedCriteriaName.ToUpperInvariant()), out var criteria);
            names.TryGetValue((sheet.Id, AdvancedExtractName.ToUpperInvariant()), out var extract);
            if (extract.Node is null && databaseSheets.Count == 1 && foreignExtracts is [var unmatched])
                extract = unmatched;

            if (imported is null && database.Node is not null && database.Address.SheetId == sheet.Id)
            {
                bool active = inPlace && sheet.AutoFilter is null &&
                    (criteria.Node is not null || !WorksheetFilters.HasColumnFilters(sheet));
                if (active || criteria.Node is not null || extract.Node is not null)
                {
                    var source = database.Address.Range;
                    var manual = verifiedManualRows.TryGetValue(sheet.Id, out var rows) ? rows : [];
                    var masked = active ? sheet.ManuallyHiddenRows.Where(row =>
                        row > source.Top && row <= source.Bottom && manual.BinarySearch(row) < 0).ToImmutableArray() : [];
                    imported = new(source, criteria.Node is null ? null : criteria.Address)
                    {
                        IsActive = active, FilteredRows = masked, ExtractHeaders = extract.Node is null ? null : extract.Address
                    };
                }
            }
            if (imported is null) continue;
            if (!WorksheetAdvancedFilters.Valid(sheet, imported, sheetIds))
            {
                notices.Add(Loss("XLS-ADVANCED-FILTER", part, "高级筛选的区域或引用无法识别，原始隐藏行仍保留。"));
                continue;
            }
            if (criteria.Node is not null) consumed.Add(criteria.Node);
            if (extract.Node is not null) consumed.Add(extract.Node);
            sheets = sheets.SetItem(index, sheet with { AdvancedFilter = imported });
        }
        return workbook with { Sheets = sheets };
    }

    private static WorksheetAdvancedFilter? ReadAdvancedFilterSupplement(XElement? node, WorkbookDocument workbook, Worksheet sheet, bool inPlace)
    {
        if (node?.Name != AdvancedFilterXml + "advancedFilter" || Attr(node, "source") is not { } text ||
            !ParseCellRange(text, out var source)) return null;
        bool active = Flag(node, "active");
        if (active && (!inPlace || sheet.AutoFilter is not null)) return null;
        WorksheetRangeAddress? criteria = null, headers = null;
        CellRange? output = null;
        if (Attr(node, "criteria") is { } condition)
        {
            if (!WorksheetRangeAddress.TryParse(workbook, sheet.Id, condition, out var found)) return null;
            criteria = found;
        }
        if (Attr(node, "extract") is { } destination)
        {
            if (!WorksheetRangeAddress.TryParse(workbook, sheet.Id, destination, out var found)) return null;
            headers = found;
        }
        if (Attr(node, "output") is { } previous)
        {
            if (!ParseCellRange(previous, out var found)) return null;
            output = found;
        }
        var excluded = node.Elements(AdvancedFilterXml + "row").Select(row => Integer(Attr(row, "r"), 0) - 1).ToImmutableArray();
        var collapsed = sheet.Outline?.CollapsedPositions(WorksheetAxis.Row) ?? [];
        if (excluded.Any(row => sheet.ManuallyHiddenRows.BinarySearch(row) < 0 && collapsed.BinarySearch(row) < 0)) return null;
        return new(source, criteria, Flag(node, "unique"))
        { IsActive = active, ExtractHeaders = headers, LastExtract = output, FilteredRows = excluded };
    }

    private static void WriteAdvancedFilterSupplement(PackageWriter package, WorkbookDocument workbook, Worksheet sheet, int sheetIndex,
        List<(string Id, string Type, string Target)> relationships)
    {
        if (sheet.AdvancedFilter is not { } state) return;
        string filename = $"advanced-filter{sheetIndex + 1}.xml";
        package.Add("xl/jalium/" + filename, new XElement(AdvancedFilterXml + "advancedFilter",
            new XAttribute("source", state.Source),
            state.IsActive ? new XAttribute("active", 1) : null, state.UniqueOnly ? new XAttribute("unique", 1) : null,
            state.Criteria is { } rules ? new XAttribute("criteria", QualifiedRange(workbook, rules)) : null,
            state.ExtractHeaders is { } destination ? new XAttribute("extract", QualifiedRange(workbook, destination)) : null,
            state.LastExtract is { } output ? new XAttribute("output", output) : null,
            state.FilteredRows.Select(row => new XElement(AdvancedFilterXml + "row", new XAttribute("r", row + 1)))),
            "application/vnd.jalium.works.worksheet-advanced-filter+xml");
        relationships.Add(("rIdWorksAdvancedFilter", AdvancedFilterRelationship, "../jalium/" + filename));
    }

    private static IEnumerable<(Guid Scope, string Name, WorksheetRangeAddress Address, bool Hidden)> NativeFilterNames(WorkbookDocument workbook)
    {
        var extracts = new Dictionary<Guid, WorksheetRangeAddress>();
        foreach (var sheet in workbook.Sheets)
        {
            var configured = sheet.AdvancedFilter;
            if ((sheet.AutoFilter?.Range ?? configured?.Source) is { } source)
                yield return (sheet.Id, FilterDatabaseName, new(sheet.Id, source), true);
            if (configured?.Criteria is { } criteria)
                yield return (sheet.Id, AdvancedCriteriaName, criteria, false);
            if (configured?.ExtractHeaders is { } output)
                extracts[output.SheetId] = output;
        }
        foreach (var (sheet, output) in extracts)
            yield return (sheet, AdvancedExtractName, output, false);
    }

    private static string QualifiedRange(WorkbookDocument workbook, WorksheetRangeAddress address)
    {
        string sheet = workbook.Sheets.First(item => item.Id == address.SheetId).Name;
        string formula = FilterRangeText(address.Range, absolute: true);
        if (address.Range.Count == 1) formula = formula[..formula.IndexOf(':')];
        return "'" + sheet.Replace("'", "''", StringComparison.Ordinal) + "'!" + formula;
    }
}
