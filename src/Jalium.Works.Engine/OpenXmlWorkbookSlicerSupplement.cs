using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal sealed record SupplementalSlicerTable(Guid SheetId, Guid TableId, ImmutableArray<WorksheetFilterColumn> OriginalColumns);
internal sealed record SupplementalSlicers(ImmutableArray<WorkbookSlicer> Slicers, ImmutableArray<SupplementalSlicerTable> Tables)
{
    internal static SupplementalSlicers Empty { get; } = new([], []);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, MaxDepth = 24, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(SupplementalSlicers))]
internal sealed partial class SupplementalSlicersJson : JsonSerializerContext;

internal static partial class OpenXmlFormat
{
    private const string SupplementalSlicerExtension = "{D793A276-0168-4BFA-B91A-C6536B9DBA00}";
    private const int SupplementalSlicerBudget = 2 * 1024 * 1024;
    private static readonly XNamespace SupplementalSlicerNamespace = "urn:jalium:works:spreadsheet:slicers:1";

    private static bool IsSupplementalSlicerExtension(XElement extension) =>
        IsNativeExtension(extension, SupplementalSlicerExtension, SupplementalSlicerNamespace + "slicers");

    private static XElement WriteSupplementalSlicers(WorkbookDocument workbook, ImmutableArray<WorkbookSlicer> slicers)
    {
        var tables = slicers.SelectMany(slicer => slicer.Connections).Where(link => link.Kind == WorkbookSlicerTargetKind.Table)
            .Distinct().Select(link => new SupplementalSlicerTable(link.SheetId, link.TableId,
                WorkbookSlicers.Resolve(workbook, link)!.Table!.FilterColumns)).ToImmutableArray();
        string json = JsonSerializer.Serialize(new SupplementalSlicers(slicers, tables), SupplementalSlicersJson.Default.SupplementalSlicers);
        if (json.Length > SupplementalSlicerBudget) throw new InvalidDataException("切片器连接元数据超出写入预算。");
        return Extension(SupplementalSlicerExtension, new XElement(SupplementalSlicerNamespace + "slicers", json));
    }

    private static SupplementalSlicers ReadSupplementalSlicers(XElement workbook, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var entries = Items(Child(workbook, "extLst"), "ext").Where(IsSupplementalSlicerExtension).Take(2).ToArray();
        if (entries.Length == 0) return SupplementalSlicers.Empty;
        try
        {
            if (entries is not [var entry] || entry.Element(SupplementalSlicerNamespace + "slicers") is not { HasElements: false } body ||
                body.Value.Length > SupplementalSlicerBudget ||
                JsonSerializer.Deserialize(body.Value, SupplementalSlicersJson.Default.SupplementalSlicers) is not { } manifest ||
                manifest.Slicers.IsDefault || manifest.Slicers.Length > WorkbookSlicers.MaximumSlicers || manifest.Tables.IsDefault ||
                manifest.Tables.Length > WorkbookTables.MaximumTables || manifest.Slicers.Any(slicer => slicer is null ||
                    slicer.Connections.IsDefaultOrEmpty || slicer.Connections.Any(link => link is null) ||
                    slicer.Views.IsDefault || slicer.SelectedItems.IsDefault || !WorkbookSlicers.ValidLabel(slicer.Field)) ||
                manifest.Tables.Any(table => table is null || table.OriginalColumns.IsDefault))
                throw new InvalidDataException("切片器元数据无效。");
            return manifest;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            notices.Add(Loss("XLS-SLICER-METADATA", part, "工作簿的扩展切片器连接无法读取。保存的单元格与筛选结果仍可查看。"));
            return SupplementalSlicers.Empty;
        }
    }

    private static ImmutableArray<WorksheetFilterColumn> ExportTableSlicerFilters(WorkbookDocument workbook, Worksheet sheet,
        WorkbookTable table, WorkbookCalculation calculation)
    {
        var sliceFilters = WorkbookSlicers.TableCriteria(workbook, sheet.Id, table);
        if (sliceFilters.IsEmpty) return table.FilterColumns;
        var columns = table.FilterColumns.ToDictionary(column => column.Column);
        foreach (var group in sliceFilters.GroupBy(item => item.Column))
        {
            var tests = group.Select(item => WorkbookSlicers.Compile(item.Criterion, workbook.DateSystem)).ToArray();
            var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dates = new HashSet<WorksheetFilterDateGroup>();
            bool includeBlank = false;
            WorksheetRowVisibility? manualVisibility = null;
            if (columns.TryGetValue(group.Key, out var manual))
            {
                var unlinked = sheet with
                {
                    AutoFilter = null, AdvancedFilter = null,
                    Tables = [table with { FilterColumns = [manual] }]
                };
                int index = DocumentValidation.IndexOf(workbook.Sheets, item => item.Id == sheet.Id);
                var manualWorkbook = workbook with { Sheets = workbook.Sheets.SetItem(index, unlinked), Slicers = [] };
                manualVisibility = new WorkbookCalculation(manualWorkbook).GetRowVisibility(sheet.Id);
            }
            for (int row = table.FirstDataRow; row <= table.LastDataRow; row++)
            {
                if (manualVisibility?.FilteredRows.BinarySearch(row) >= 0) continue;
                var address = new CellAddress(row, table.Range.Left + group.Key);
                var value = calculation.Value(sheet.Id, address);
                if (tests.Any(test => !test(value))) continue;
                var style = sheet.Cells.GetValueOrDefault(address)?.Style;
                if (value.Kind == FormulaValueKind.Blank || value is { Kind: FormulaValueKind.Text, Text.Length: 0 }) includeBlank = true;
                else if (WorksheetNumberFormatting.UsesCalendarDate(value, style) &&
                    WorkbookPivots.TryPivotDate(value.Number, workbook.DateSystem, out var date))
                    dates.Add(new(date.Year, date.Month, date.Day, date.Hour, date.Minute, date.Second));
                else values.Add(value.Display(style, CultureInfo.InvariantCulture, workbook.DateSystem));
            }
            WorksheetFilterCriteria criteria = values.Count == 0 && dates.Count == 0 && !includeBlank ?
                new WorksheetComparisonFilter([new(WorksheetFilterOperator.Equal, "0"), new(WorksheetFilterOperator.NotEqual, "0")], true) :
                new WorksheetValueFilter([.. values.Order(StringComparer.OrdinalIgnoreCase)], includeBlank)
                {
                    DateGroups = [.. dates.OrderBy(date => date.Year).ThenBy(date => date.Month).ThenBy(date => date.Day)
                        .ThenBy(date => date.Hour).ThenBy(date => date.Minute).ThenBy(date => date.Second)]
                };
            columns[group.Key] = new(group.Key, criteria);
        }
        return [.. columns.Values.OrderBy(column => column.Column)];
    }
}
