using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static ImmutableArray<Worksheet> ReadPivotTables(PackageReader package, string workbookPart, XElement workbook,
        ImmutableArray<Worksheet> sheets, IReadOnlyList<string> sheetParts, ImmutableArray<CompatibilityNotice>.Builder notices,
        IReadOnlyDictionary<int, string> numberFormats, WorkbookDateSystem dateSystem, NativeSlicers slicers, PivotChartImport pivotCharts)
    {
        var links = new Dictionary<int, string>();
        foreach (var pivotCache in Items(Child(workbook, "pivotCaches"), "pivotCache"))
            if (links.Count < WorkbookPivots.MaximumTables && Integer(Attr(pivotCache, "cacheId"), -1) is >= 0 and var index &&
                RelationshipId(pivotCache) is { } id && package.Related(workbookPart, "pivotCacheDefinition", id) is { } target)
                links.TryAdd(index, target);

        var scope = sheets.ToDictionary(sheet => sheet.Name, StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var caches = new Dictionary<int, NativePivotCache?>();
        var updated = sheets;
        int processed = 0, totalCells = 0;
        for (int sheetIndex = 0; sheetIndex < sheets.Length; sheetIndex++)
        {
            var sheet = sheets[sheetIndex];
            var sheetPart = sheetParts[sheetIndex];
            var instances = ImmutableArray.CreateBuilder<WorkbookPivotTable>();
            foreach (var part in package.RelatedParts(sheetPart, "pivotTable").Distinct(StringComparer.OrdinalIgnoreCase))
            {
                package.CheckCancellation();
                int slot = processed++;
                var pivot = slot < WorkbookPivots.MaximumTables ? package.TryXml(part) : null;
                var result = pivot is null ? null : ParseTable(pivot, part);
                if (result is null || names.Contains(result.Definition.Name) ||
                    instances.Any(table => table.Output.Intersects(result.Output)) ||
                    sheet.Tables.Any(table => table.Range.Intersects(result.Output)) ||
                    sheet.ArrayFormulas.Any(array => array.Range.Intersects(result.Output)) ||
                    sheet.Merges.Any(merge => merge.Range.Intersects(result.Output)) ||
                    result.Definition.Source.SheetId == sheet.Id && result.Definition.Source.Range.Intersects(result.Output) ||
                    totalCells + WorkbookPivots.CacheCellCount(result.Cache) > WorkbookPivots.MaximumWorkbookCacheCells)
                {
                    if (!notices.Any(notice => notice.Code == "XLS-PIVOT-LIMITED" && notice.Location == sheetPart))
                        notices.Add(Loss("XLS-PIVOT-LIMITED", sheetPart, "不支持的透视表布局、数据源或缓存保留为原文件中的内容；可继续查看工作表中的汇总值。"));
                    continue;
                }
                totalCells += WorkbookPivots.CacheCellCount(result.Cache);
                names.Add(result.Definition.Name);
                instances.Add(result);
            }
            if (instances.Count > 0) updated = updated.SetItem(sheetIndex, sheet with { PivotTables = instances.ToImmutable() });

            WorkbookPivotTable? ParseTable(XElement table, string part)
            {
                if (table.Name.LocalName != "pivotTableDefinition" || Attr(table, "name") is not { } name ||
                    Attr(table, "dataOnRows") is "1" or "true" ||
                    table.Elements().Any(element => element.Name.LocalName is not
                        ("location" or "pivotFields" or "rowFields" or "rowItems" or "colFields" or "colItems" or "pageFields" or
                         "dataFields" or "chartFormats" or "pivotTableStyleInfo" or "filters") && !IsPivotLayoutExtension(element)) ||
                    !TryPivotRange(Attr(Child(table, "location"), "ref"), out var location) ||
                    Integer(Attr(table, "cacheId"), -1) is not (>= 0 and var cacheId) || !links.TryGetValue(cacheId, out var cachePart) ||
                    !string.Equals(package.Related(part, "pivotCacheDefinition"), cachePart, StringComparison.OrdinalIgnoreCase))
                    return null;
                if (!caches.TryGetValue(cacheId, out var stored))
                    caches[cacheId] = stored = ReadPivotCache(package, cachePart, scope, dateSystem);
                if (stored is null) return null;
                var (source, cache, members, dateGroups, calculations, calculatedItems, fieldOrder, missingItemsLimit, nativeSlicerId) = stored;
                var normalized = NormalizePivotFields(table, fieldOrder);
                if (normalized is null) return null;
                table = normalized;
                var names = cache.Fields.AddRange(dateGroups.Where(group => !group.InSourceField).Select(group => group.Name))
                    .AddRange(calculations.Select(field => field.Name));
                var metadata = Items(Child(table, "pivotFields"), "pivotField").ToArray();
                if (metadata.Length != members.Length) return null;
                var pivotId = package.Identity($"pivot:{sheetIndex}:{instances.Count}");
                var sliceFilters = slicers.PivotFilters(sheet.Id, pivotId, name, nativeSlicerId, table, names, metadata, members, cache.DateSystem);
                if (metadata.Any(field => Attr(field, "multipleItemSelectionAllowed") is "1" or "true")) return null;
                var rowFields = ReadAxis("rowFields");
                if (ReadPivotReportLayout(table, rowFields, metadata) is not { } layout) return null;
                // Keep the original materialization rules for packages written by earlier Works releases.
                bool legacy = layout.Form == WorkbookPivotReportForm.Tabular && layout.RowFields.IsEmpty &&
                    Integer(Attr(table, "updatedVersion"), 0) <= 3;
                var colFields = ReadAxis("colFields");
                if (!colFields.IsEmpty && colFields[^1] == -2) colFields = colFields.RemoveAt(colFields.Length - 1);
                var data = ImmutableArray.CreateBuilder<WorkbookPivotMeasure>();
                foreach (var field in Items(Child(table, "dataFields"), "dataField"))
                {
                    int column = Integer(Attr(field, "fld"), -1);
                    WorkbookPivotAggregate? aggregate = Attr(field, "subtotal") switch
                    {
                        null or "sum" => WorkbookPivotAggregate.Sum,
                        "count" => WorkbookPivotAggregate.Count,
                        "average" => WorkbookPivotAggregate.Average,
                        _ => null
                    };
                    if (column < 0 || column >= names.Length || aggregate is null ||
                        ReadPivotValueOptions(field, new(column, aggregate.Value), numberFormats) is not { } item) return null;
                    string? caption = Attr(field, "name");
                    if (caption is not null && caption != WorkbookPivots.Caption(item, names)) item = item with { Caption = caption };
                    data.Add(item);
                }
                var filters = ImmutableArray.CreateBuilder<WorkbookPivotFilter>();
                foreach (var page in Items(Child(table, "pageFields"), "pageField"))
                {
                    int field = Integer(Attr(page, "fld"), -1);
                    if ((uint)field >= (uint)members.Length) return null;
                    if (Attr(page, "item") is not { } index)
                    {
                        filters.Add(new(field, FormulaValue.Blank) { AllMembers = true });
                        continue;
                    }
                    int item = Integer(index, -1);
                    if (item < 0 || Items(Child(metadata[field], "items"), "item").Skip(item).FirstOrDefault() is not { } selected)
                        return null;
                    int member = Integer(Attr(selected, "x"), -1);
                    if (member < 0 || member >= members[field].Length) return null;
                    filters.Add(new(field, members[field][member]));
                }
                int filterRows = filters.Count == 0 ? 0 : filters.Count + 1;
                if (location.Top < filterRows) return null;
                var anchor = new CellAddress(location.Top - filterRows, location.Left);
                var (across, down) = ReadPivotGrandTotals(table, rowFields, colFields);
                var definition = new WorkbookPivotDefinition(pivotId, name, source, anchor,
                    rowFields, colFields, data.ToImmutable())
                {
                    Filters = filters.ToImmutable(), RowTotals = across, ColumnTotals = down,
                    ReportLayout = legacy ? null : layout, DateGroups = dateGroups, CalculatedFields = calculations,
                    CalculatedItems = calculatedItems, MissingItemsLimit = missingItemsLimit
                };
                if (ReadCollapsedPivotMembers(definition, metadata, members) is not { } collapsed ||
                    ReadPivotAxisOptions(table, definition, cache with { Fields = names }, metadata, members) is not { } options) return null;
                definition = definition with { CollapsedMembers = collapsed, AxisOptions = options.IsEmpty ? null : options };
                var summary = new CellRange(anchor, location.End);
                try
                {
                    var dates = WorkbookPivots.PrepareDates(dateGroups, cache);
                    definition = definition with { CollapsedMembers = WorkbookPivots.RetainCollapsedMembers(definition, dates.Values) };
                    var state = WorkbookPivots.Project(definition, cache, dates: dates, slicerCriteria: sliceFilters);
                    if (dateGroups.IsEmpty && calculatedItems.IsEmpty && options.IsEmpty && Matches(state) &&
                        PivotValuesMatch(sheet, state, nativeOrder: false))
                    {
                        pivotCharts.RememberFormats(definition, table, metadata, members, fieldOrder);
                        return new(definition, cache, summary) { SlicerCriteria = sliceFilters };
                    }
                    if (ReadPivotNativeView(table, definition, metadata, members) is not { } native) return null;
                    state = WorkbookPivots.Project(definition, cache, native.View, dates: dates, slicerCriteria: sliceFilters);
                    if (!Matches(state) || !PivotRowsMatch(state, native.Rows) || !PivotValuesMatch(sheet, state, nativeOrder: true))
                        return null;
                    pivotCharts.RememberFormats(definition, table, metadata, members, fieldOrder);
                    return new WorkbookPivotTable(definition, cache, summary) { NativeView = native.View, SlicerCriteria = sliceFilters };
                }
                catch (WorksheetPivotException) { return null; }

                bool Matches(WorkbookPivots.ProjectionState state) => state.Projection.Range == summary && state.FilterRows == filterRows &&
                    Integer(Attr(Child(table, "location"), "firstDataRow"), -1) == state.HeaderRows &&
                    Integer(Attr(Child(table, "location"), "firstDataCol"), -1) == state.LabelColumns;

                ImmutableArray<int> ReadAxis(string tag) =>
                    [.. Items(Child(table, tag), "field").Select(item => Integer(Attr(item, "x"), -1))];
            }
        }
        return updated;
    }

    private static (bool Across, bool Down) ReadPivotGrandTotals(XElement table, ImmutableArray<int> rows, ImmutableArray<int> columns)
    {
        bool across = PivotDefaultOn(Attr(table, "colGrandTotals"));
        bool down = PivotDefaultOn(Attr(table, "rowGrandTotals"));
        if (across == down) return (across, down);

        // Earlier Works versions wrote the flags in the opposite order. Their item lists still describe the saved axes.
        bool? bottom = rows.IsEmpty ? null : HasGrand("rowItems");
        bool? right = columns.IsEmpty ? null : HasGrand("colItems");
        bool Matches(bool acrossValue, bool downValue) => (bottom is null || bottom == downValue) &&
            (right is null || right == acrossValue);
        return !Matches(across, down) && Matches(down, across) ? (down, across) : (across, down);

        bool? HasGrand(string tag) => Child(table, tag) is { } items
            ? Items(items, "i").Any(item => Attr(item, "t") == "grand") : null;
    }

    private sealed record NativePivotCache(WorkbookPivotSource Source, WorkbookPivotCache Cache, FormulaValue[][] Members,
        ImmutableArray<WorkbookPivotDateGroup> DateGroups, ImmutableArray<WorkbookPivotCalculatedField> CalculatedFields,
        ImmutableArray<WorkbookPivotCalculatedItem> CalculatedItems, int[] FieldOrder, int? MissingItemsLimit, uint? NativeSlicerId);

    private static NativePivotCache? ReadPivotCache(PackageReader package, string part, IReadOnlyDictionary<string, Worksheet> sheets,
        WorkbookDateSystem dateSystem)
    {
        if (package.TryXml(part) is not { } root || root.Name.LocalName != "pivotCacheDefinition" ||
            Child(root, "calculatedMembers") is { HasElements: true } ||
            Child(root, "cacheSource") is not { } cacheSource || Attr(cacheSource, "type") != "worksheet" ||
            Child(cacheSource, "worksheetSource") is not { } worksheet || Attr(worksheet, "sheet") is not { } name ||
            RelationshipId(worksheet) is not null || !sheets.TryGetValue(name, out var source) ||
            !TryPivotRange(Attr(worksheet, "ref"), out var range) || !WorkbookPivots.ValidSource(range) ||
            (RelationshipId(root) is { } id ? package.Related(part, "pivotCacheRecords", id) : package.Related(part, "pivotCacheRecords")) is not { } recordPart ||
            package.TryXml(recordPart) is not { } records || records.Name.LocalName != "pivotCacheRecords")
            return null;

        int? missingItemsLimit = Attr(root, "missingItemsLimit") is { } limit ? Integer(limit, -1) : null;
        if (missingItemsLimit is < 0 or > WorkbookPivots.MaximumMissingItemsPerField) return null;

        int sourceCount = range.Right - range.Left + 1;
        var fields = Items(Child(root, "cacheFields"), "cacheField").Take(WorkbookPivots.MaximumLayoutFields + 1).ToArray();
        if (fields.Length < sourceCount || fields.Length > WorkbookPivots.MaximumLayoutFields ||
            fields.Take(sourceCount).Any(field => Attr(field, "formula") is not null)) return null;
        // Excel appends derived fields in creation order. The model places calendar groups before measures.
        var order = Enumerable.Range(0, fields.Length).OrderBy(index => Attr(fields[index], "formula") is not null).ToArray();
        var mapping = new int[fields.Length];
        for (int index = 0; index < order.Length; index++) mapping[order[index]] = index;
        var calendars = order.TakeWhile(index => Attr(fields[index], "formula") is null).Select(index => fields[index]).ToArray();
        if (order.Where((index, target) => index != target).Any())
        {
            calendars = [.. calendars.Select(field => new XElement(field))];
            foreach (var field in calendars)
                if (Child(field, "fieldGroup") is { } group && Attr(group, "par") is { } parent)
                {
                    int index = Integer(parent, -1);
                    if ((uint)index >= (uint)mapping.Length) return null;
                    group.SetAttributeValue("par", mapping[index]);
                }
        }
        if (ReadPivotDateGroups(calendars, sourceCount) is not { } dateGroups) return null;
        var calculations = ImmutableArray.CreateBuilder<WorkbookPivotCalculatedField>();
        foreach (int index in order.Skip(calendars.Length))
        {
            var field = fields[index];
            if (Attr(field, "formula") is not { Length: > 0 and < 8192 } formula ||
                PivotDefaultOn(Attr(field, "databaseField")) || field.HasElements) return null;
            calculations.Add(new(Attr(field, "name") ?? "", formula.StartsWith('=') ? formula : "=" + formula));
        }
        int cachedMembers = 0, cacheText = 0;
        var dateFields = dateGroups.Select(group => group.SourceField).ToHashSet();
        var members = new FormulaValue[fields.Length][];
        var marked = new HashSet<(int Field, int Member)>();
        for (int field = 0; field < sourceCount; field++)
        {
            var group = new List<FormulaValue>();
            var shared = Child(fields[field], "sharedItems");
            if (shared is not null)
                foreach (var entry in shared.Elements())
                {
                    if (++cachedMembers > WorkbookPivots.MaximumCacheCells * 2 + WorkbookPivots.MaximumFields ||
                        ParsePivotValue(entry, dateSystem) is not { } item) return null;
                    if (PivotFlag(Attr(entry, "f")))
                    {
                        if (entry.Name != S + "s") return null;
                        marked.Add((field, group.Count));
                    }
                    if (entry.Name.LocalName == "d") dateFields.Add(field);
                    cacheText += item.Text?.Length ?? 0;
                    if (cacheText > WorkbookPivots.MaximumCacheText) return null;
                    group.Add(item);
                }
            members[field] = group.ToArray();
        }

        int row = range.Top;
        var data = ImmutableArray.CreateBuilder<WorkbookPivotSourceRecord>();
        foreach (var record in Items(records, "r"))
        {
            package.CheckCancellation();
            if (++row > range.Bottom) return null;
            var values = ImmutableArray.CreateBuilder<FormulaValue>(sourceCount);
            foreach (var entry in record.Elements())
            {
                int field = values.Count;
                if (field >= sourceCount) return null;
                if (entry.Name.LocalName == "x")
                {
                    int member = Integer(Attr(entry, "v"), -1);
                    if (member < 0 || member >= members[field].Length || marked.Contains((field, member))) return null;
                    values.Add(members[field][member]);
                }
                else if (!PivotFlag(Attr(entry, "f")) && ParsePivotValue(entry, dateSystem) is { } value)
                {
                    if (entry.Name.LocalName == "d") dateFields.Add(field);
                    cacheText += value.Text?.Length ?? 0;
                    if (cacheText > WorkbookPivots.MaximumCacheText) return null;
                    values.Add(value);
                }
                else return null;
            }
            if (values.Count != sourceCount) return null;
            data.Add(new(row, values.MoveToImmutable()));
        }
        if (row != range.Bottom || ReadPivotCalculatedItems(root, members, marked) is not { } calculatedItems) return null;
        var comparer = new WorkbookPivots.MemberComparer();
        var retained = ImmutableArray.CreateBuilder<WorkbookPivotMember>();
        for (int field = 0; field < sourceCount; field++)
        {
            if (members[field].Length == 0) continue;
            var known = data.Select(record => record.Values[field]).ToHashSet(comparer);
            known.UnionWith(calculatedItems.Where(item => item.Field == field).Select(item => FormulaValue.String(item.Name)));
            foreach (var value in members[field])
                if (known.Add(value))
                {
                    if (retained.Count == WorkbookPivots.MaximumCacheCells) return null;
                    retained.Add(new(field, value));
                }
        }

        int virtualField = sourceCount;
        foreach (var group in dateGroups)
        {
            int index = group.InSourceField ? group.SourceField : virtualField++;
            var labels = group.SavedMembers!.Labels;
            cachedMembers += labels.Length;
            cacheText += labels.Sum(label => label.Length);
            if (cachedMembers > WorkbookPivots.MaximumCacheCells * 2 + WorkbookPivots.MaximumLayoutFields ||
                cacheText > WorkbookPivots.MaximumCacheText) return null;
            members[index] = [.. labels.Select(FormulaValue.String)];
        }

        for (int field = calendars.Length; field < members.Length; field++) members[field] = [];
        var snapshot = new WorkbookPivotCache([.. fields.Take(sourceCount).Select(field => Attr(field, "name") ?? "")], data.ToImmutable())
        {
            DateSystem = dateSystem, DateFields = [.. dateFields.Order()], RetainedMembers = retained.ToImmutable()
        };
        return new(new(source.Id, range), snapshot, members, dateGroups, calculations.ToImmutable(), calculatedItems, mapping, missingItemsLimit,
            NativeSlicerCacheId(root));
    }

    private static XElement? NormalizePivotFields(XElement table, int[] mapping)
    {
        if (mapping.Select((target, original) => target == original).All(same => same)) return table;
        var copy = new XElement(table);
        if (Child(copy, "pivotFields") is not { } fields) return null;
        var metadata = Items(fields, "pivotField").ToArray();
        if (metadata.Length != mapping.Length) return null;
        fields.ReplaceNodes(metadata.Select((field, index) => (Field: field, Index: mapping[index]))
            .OrderBy(item => item.Index).Select(item => item.Field));
        foreach (var element in copy.Descendants())
        {
            string? attribute = (element.Parent?.Name.LocalName, element.Name.LocalName) switch
            {
                ("rowFields" or "colFields", "field") => "x",
                ("pageFields", "pageField") or ("dataFields", "dataField") or ("filters", "filter") => "fld",
                ("references", "reference") when element.Ancestors().Any(ancestor => ancestor.Name.LocalName == "autoSortScope") => "field",
                _ => null
            };
            if (attribute is not null) Map(element, attribute);
            if (element.Name.LocalName == "dataField" && element.Parent?.Name.LocalName == "dataFields") Map(element, "baseField");
        }
        return copy;

        void Map(XElement element, string attribute)
        {
            if (Attr(element, attribute) is { } value && Integer(value, -1) is var field && (uint)field < (uint)mapping.Length)
                element.SetAttributeValue(attribute, mapping[field]);
        }
    }

    private static FormulaValue? ParsePivotValue(XElement entry, WorkbookDateSystem dateSystem)
    {
        var value = Attr(entry, "v");
        return entry.Name.LocalName switch
        {
            "m" => FormulaValue.Blank,
            "n" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
                => FormulaValue.Numeric(number),
            "s" when value is not null => FormulaValue.String(value),
            "d" when TryPivotDateTime(value, out var date) &&
                WorkbookCalendar.TryGetSerial(DateOnly.FromDateTime(date), TimeOnly.FromDateTime(date), dateSystem, out double serial)
                => FormulaValue.Numeric(serial),
            "b" when value is "0" or "false" => FormulaValue.Boolean(false),
            "b" when value is "1" or "true" => FormulaValue.Boolean(true),
            "e" when value is { Length: > 0 and < 32 } => FormulaValue.Error(value),
            _ => null
        };
    }

    private static bool TryPivotRange(string? text, out CellRange range)
    {
        range = default;
        if (text is null) return false;
        var terms = text.AsSpan();
        int colon = terms.IndexOf(':');
        if (!CellAddress.TryParse(colon < 0 ? terms : terms[..colon], out var first) ||
            !CellAddress.TryParse(colon < 0 ? terms : terms[(colon + 1)..], out var last) ||
            first.Row > last.Row || first.Column > last.Column) return false;
        range = new(first, last);
        return true;
    }
}
