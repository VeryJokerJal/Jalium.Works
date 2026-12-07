using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void WritePivotParts(PackageWriter package, WorkbookDocument workbook, Worksheet sheet, int sheetIndex,
        List<(string Id, string Type, string Target)> worksheet, List<(string Id, string Type, string Target)> main,
        List<XElement> cacheLinks, Dictionary<string, int> numberFormats, SlicerExport slicers, PivotChartExport pivotCharts)
    {
        int slot = 0;
        foreach (var pivot in sheet.PivotTables)
        {
            var definition = pivot.Definition;
            if (HasGroupedCalculatedItems(definition)) continue;
            var cache = pivot.Cache;
            var dates = WorkbookPivots.PrepareDates(definition.DateGroups, cache);
            var state = WorkbookPivots.Project(definition, cache, pivot.NativeView, dates: dates, slicerCriteria: pivot.SlicerCriteria);
            var group = slicers.Group(pivot);
            var linkedCharts = pivotCharts.Report(definition.Id);
            bool writeCache = group is null || group.CacheId == 0;
            int cacheId = writeCache ? cacheLinks.Count + 1 : group!.CacheId;
            int pivotNumber = ++slicers.NextPivotNumber;
            string pivotName = $"pivotTable{pivotNumber}.xml";
            string cacheName = $"pivotCacheDefinition{cacheId}.xml";
            string dataName = $"pivotCacheRecords{cacheId}.xml";
            string pivotPart = "xl/pivotTables/" + pivotName, cachePart = "xl/pivotCache/" + cacheName;
            string workbookEdge = $"rIdPivotCache{cacheId}";
            package.Identity($"pivot:{sheetIndex}:{slot++}", definition.Id);
            worksheet.Add(($"rIdPivot{pivotNumber}", "pivotTable", "../pivotTables/" + pivotName));

            var calculations = state.LayoutCache.CalculatedItems.GroupBy(item => item.Field)
                .ToDictionary(group => group.Key, group => group.Select(item => FormulaValue.String(item.Name)).ToHashSet());
            var retained = WorkbookPivots.CollapsedByField(cache.RetainedMembers);
            var indexedFields = definition.RowFields.Concat(definition.ColumnFields)
                .Concat(definition.Filters.Select(filter => filter.Field)).Concat(calculations.Keys).Concat(retained.Keys).ToHashSet();
            if (group is not null) indexedFields.UnionWith(Enumerable.Range(0, cache.Fields.Length));
            foreach (var criterion in pivot.SlicerCriteria)
            {
                int field = WorkbookSlicers.FieldIndex(state.LayoutCache.Fields, criterion.Field);
                if (field >= 0) indexedFields.Add(field);
            }
            var dateSources = cache.DateFields.Concat(dates.Fields.Select(field => field.Group.SourceField)).ToHashSet();
            var dateGroups = dates.Fields.ToDictionary(field => field.Index);
            var parents = dates.Fields.GroupBy(field => field.Group.SourceField)
                .ToDictionary(field => field.Key, field => field.OrderBy(member => member.Group.Unit).Last().Index);
            var rawMembers = cache.Fields.Select(_ => new Dictionary<FormulaValue, int>()).ToArray();
            foreach (var record in cache.Records)
                for (int field = 0; field < rawMembers.Length; field++)
                    rawMembers[field].TryAdd(record.Values[field], rawMembers[field].Count);
            foreach (var item in cache.RetainedMembers) rawMembers[item.Field].TryAdd(item.Value, rawMembers[item.Field].Count);
            foreach (var (field, items) in calculations)
                foreach (var item in items) rawMembers[field].TryAdd(item, rawMembers[field].Count);
            var fields = state.LayoutCache.Fields.Select((_, index) => dateGroups.TryGetValue(index, out var grouped)
                ? grouped.Members.Labels.Select((label, item) => (Key: FormulaValue.String(label), Index: item))
                    .ToDictionary(item => item.Key, item => item.Index)
                : index < rawMembers.Length ? rawMembers[index] : []).ToArray();
            foreach (var report in group?.Reports ?? [pivot])
            {
                var layout = report.Definition;
                foreach (var filter in layout.Filters)
                    if (!filter.AllMembers && !dateGroups.ContainsKey(filter.Field))
                        fields[filter.Field].TryAdd(filter.Member, fields[filter.Field].Count);
                if (layout.AxisOptions is not { } options) continue;
                foreach (var item in options.HiddenMembers)
                    if (!dateGroups.ContainsKey(item.Field))
                        fields[item.Field].TryAdd(item.Value, fields[item.Field].Count);
                foreach (var sort in options.Sorts)
                {
                    var opposite = layout.RowFields.Contains(sort.Field) ? layout.ColumnFields : layout.RowFields;
                    for (int index = 0; index < sort.OppositeAxisPath.Length; index++)
                    {
                        int field = opposite[index];
                        if (!dateGroups.ContainsKey(field)) fields[field].TryAdd(sort.OppositeAxisPath[index], fields[field].Count);
                    }
                }
            }

            var origin = workbook.Sheets.First(item => item.Id == definition.Source.SheetId);
            int cacheVersion = group is null && linkedCharts.Count == 0 && pivot.SlicerCriteria.IsEmpty && dates.Fields.IsEmpty && definition.CalculatedFields.IsEmpty && definition.CalculatedItems.IsEmpty &&
                !definition.Measures.Any(UsesPivotValueExtension) ? 3 : 6;
            if (writeCache)
            {
                if (group is not null)
                {
                    group.CacheId = cacheId;
                    group.Members = fields;
                }
                main.Add((workbookEdge, "pivotCacheDefinition", "pivotCache/" + cacheName));
                cacheLinks.Add(new XElement(S + "pivotCache", new XAttribute("cacheId", cacheId), new XAttribute(R + "id", workbookEdge)));
                package.Add(cachePart, new XElement(S + "pivotCacheDefinition", new XAttribute(XNamespace.Xmlns + "r", R),
                    new XAttribute(R + "id", "rId1"), new XAttribute("recordCount", cache.Records.Length), new XAttribute("saveData", 1),
                    new XAttribute("refreshOnLoad", 0), new XAttribute("createdVersion", cacheVersion), new XAttribute("refreshedVersion", cacheVersion),
                    new XAttribute("minRefreshableVersion", 3),
                    definition.MissingItemsLimit is { } limit ? new XAttribute("missingItemsLimit", limit) : null,
                    new XElement(S + "cacheSource", new XAttribute("type", "worksheet"),
                        new XElement(S + "worksheetSource", new XAttribute("ref", definition.Source.Range.ToString()),
                            new XAttribute("sheet", origin.Name))),
                    CountedPivotElement("cacheFields", state.LayoutCache.Fields.Select((field, index) =>
                    {
                        bool sourceField = index < rawMembers.Length;
                        bool isDate = dateSources.Contains(index);
                        int? parent = parents.TryGetValue(index, out int parentIndex) && parentIndex != index ? parentIndex : null;
                        int calculated = index - dates.Values.Fields.Length;
                        XElement? shared = !sourceField ? null : isDate ? WritePivotDateItems(rawMembers[index].Keys, cache.DateSystem) :
                            WriteSharedItems(rawMembers[index].Keys, indexedFields.Contains(index));
                        if (shared is not null)
                        {
                            if (retained.TryGetValue(index, out var history))
                            {
                                var entries = shared.Elements().ToArray();
                                foreach (var value in history) entries[rawMembers[index][value]].SetAttributeValue("u", 1);
                            }
                            MarkCalculatedCacheItems(shared, calculations.GetValueOrDefault(index));
                        }
                        return new XElement(S + "cacheField", new XAttribute("name", field),
                            sourceField ? null : new XAttribute("databaseField", 0),
                            calculated >= 0 ? new XAttribute("formula", definition.CalculatedFields[calculated].Formula[1..]) : null,
                            isDate ? new XAttribute("numFmtId", StyleNumberFormatId(new(NumberFormat: CellNumberFormat.DateTime), numberFormats)) : null,
                            shared,
                            dateGroups.TryGetValue(index, out var group) ? WritePivotDateRange(group, parent) :
                                parent is { } id ? new XElement(S + "fieldGroup", new XAttribute("par", id)) : null);
                    })), WritePivotCalculatedItems(state.LayoutCache.CalculatedItems, rawMembers),
                    group is null ? null : NativeSlicerCacheExtension(group.SlicerId)),
                    SheetMime + "pivotCacheDefinition+xml");
                package.Add("xl/pivotCache/" + dataName,
                    CountedPivotElement("pivotCacheRecords", cache.Records.Select(record =>
                        new XElement(S + "r", record.Values.Select((value, column) =>
                            indexedFields.Contains(column) || dateSources.Contains(column)
                                ? new XElement(S + "x", new XAttribute("v", rawMembers[column][value]))
                                : WriteCacheValue(value))))),
                    SheetMime + "pivotCacheRecords+xml");
                package.Relationships(cachePart, ("rId1", "pivotCacheRecords", dataName));
            }
            package.Add(pivotPart, WritePivotDefinition(pivot, state, cacheId, fields, calculations, retained, cacheVersion, numberFormats, linkedCharts), SheetMime + "pivotTable+xml");
            package.Relationships(pivotPart, ("rId1", "pivotCacheDefinition", "../pivotCache/" + cacheName));
        }
    }

    private static XElement WritePivotDefinition(WorkbookPivotTable table, WorkbookPivots.ProjectionState state, int cacheId,
        Dictionary<FormulaValue, int>[] memberIndices, Dictionary<int, HashSet<FormulaValue>> calculated,
        Dictionary<int, HashSet<FormulaValue>> retained, int cacheVersion, Dictionary<string, int> numberFormats,
        IReadOnlyList<PivotChartOutput> linkedCharts)
    {
        var definition = table.Definition;
        bool multiMeasure = definition.Measures.Length > 1;
        var report = definition.ReportLayout;
        var reportRows = report?.RowFields.ToDictionary(field => field.Field);
        bool compact = report?.Form == WorkbookPivotReportForm.Compact;
        bool outline = report?.Form is WorkbookPivotReportForm.Compact or WorkbookPivotReportForm.Outline;
        bool repeatDefault = reportRows is not null && !definition.RowFields.IsEmpty &&
            definition.RowFields.All(field => reportRows.GetValueOrDefault(field)?.RepeatLabel == true);
        var collapsed = WorkbookPivots.CollapsedByField(definition.CollapsedMembers);
        var sortFields = definition.AxisOptions?.Sorts.ToDictionary(item => item.Field);
        var hidden = WorkbookPivots.CollapsedByField(definition.AxisOptions?.HiddenMembers ?? []);
        var sliceFields = table.SlicerCriteria.GroupBy(item => WorkbookSlicers.FieldIndex(state.LayoutCache.Fields, item.Field))
            .Where(group => group.Key >= 0).ToDictionary(group => group.Key,
                group => group.Where(item => item.Dates is null).Select(item => WorkbookSlicers.Compile(item, table.Cache.DateSystem)).ToArray());
        var itemPositions = memberIndices.Select((cacheMembers, field) =>
        {
            if (table.NativeView is not { FieldMembers.IsDefault: false } native || native.FieldMembers[field].IsEmpty) return cacheMembers;
            var positions = new Dictionary<FormulaValue, int>();
            foreach (var value in native.FieldMembers[field])
                if (cacheMembers.ContainsKey(value)) positions.TryAdd(value, positions.Count);
            foreach (var value in cacheMembers.Keys) positions.TryAdd(value, positions.Count);
            return positions;
        }).ToArray();
        var location = new CellRange(new(table.Output.Top + state.FilterRows, table.Output.Left), table.Output.End);
        return new XElement(S + "pivotTableDefinition",
            new XAttribute("name", definition.Name), new XAttribute("cacheId", cacheId), new XAttribute("dataCaption", "Values"),
            new XAttribute("createdVersion", report is null ? 3 : cacheVersion), new XAttribute("updatedVersion", report is null ? 3 : 8),
            new XAttribute("minRefreshableVersion", 3),
            new XAttribute("compact", compact ? 1 : 0), new XAttribute("compactData", compact ? 1 : 0),
            new XAttribute("outline", outline ? 1 : 0), new XAttribute("outlineData", outline ? 1 : 0),
            compact ? new XAttribute("indent", 0) : null,
            new XAttribute("rowGrandTotals", definition.ColumnTotals ? 1 : 0), new XAttribute("colGrandTotals", definition.RowTotals ? 1 : 0),
            new XAttribute("useAutoFormatting", 1), new XAttribute("showDrill", 1),
            definition.AxisOptions is { } filterSettings &&
                filterSettings.LabelFilters.Select(filter => filter.Field).Concat(filterSettings.DateFilters.Select(filter => filter.Field))
                    .Concat(filterSettings.ValueFilters.Select(filter => filter.Field)).Concat(hidden.Keys)
                    .GroupBy(field => field).Any(group => group.Skip(1).Any()) ? new XAttribute("multipleFieldFilters", 1) : null,
            new XElement(S + "location", new XAttribute("ref", location.ToString()),
                new XAttribute("firstHeaderRow", state.FirstHeaderRow),
                new XAttribute("firstDataRow", state.HeaderRows), new XAttribute("firstDataCol", state.LabelColumns),
                state.FilterRows == 0 ? null : new object[] { new XAttribute("rowPageCount", definition.Filters.Length), new XAttribute("colPageCount", 1) }),
            CountedPivotElement("pivotFields", memberIndices.Select((members, field) =>
            {
                string? axis = definition.RowFields.Contains(field) ? "axisRow" : definition.ColumnFields.Contains(field) ? "axisCol"
                    : definition.Filters.Any(filter => filter.Field == field) ? "axisPage" : null;
                bool row = axis == "axisRow";
                var selections = sliceFields.GetValueOrDefault(field);
                bool pageSelection = axis == "axisPage" && selections is { Length: > 0 } &&
                    definition.Filters.Any(filter => filter.Field == field && filter.AllMembers);
                var sort = sortFields?.GetValueOrDefault(field);
                var display = reportRows?.GetValueOrDefault(field);
                bool subtotal = display is not null && display.Subtotal != WorkbookPivotSubtotalPosition.None;
                return new XElement(S + "pivotField", axis is null ? null : new XAttribute("axis", axis),
                    definition.Measures.Any(measure => measure.Field == field) ? new XAttribute("dataField", 1) : null,
                    field >= state.LayoutCache.FirstCalculatedField
                        ? new object[] { new XAttribute("dragToRow", 0), new XAttribute("dragToCol", 0), new XAttribute("dragToPage", 0) } : null,
                    new XAttribute("compact", row && compact ? 1 : 0), report is null ? null : new XAttribute("outline", row && outline ? 1 : 0),
                    new XAttribute("showAll", definition.AxisOptions?.ShowItemsWithoutData.Contains(field) == true ? 1 : 0),
                    new XAttribute("defaultSubtotal", subtotal ? 1 : 0),
                    sort is null ? null : new XAttribute("sortType", sort.Direction == WorkbookPivotSortDirection.Ascending ? "ascending" : "descending"),
                    display?.Subtotal == WorkbookPivotSubtotalPosition.Bottom ? new XAttribute("subtotalTop", 0) : null,
                    pageSelection ? new XAttribute("multipleItemSelectionAllowed", 1) : null,
                    (axis is null && selections is null) || members.Count == 0 ? null : CountedPivotElement("items",
                        itemPositions[field].Keys.Select(value => new XElement(S + "item", new XAttribute("x", members[value]),
                            calculated.TryGetValue(field, out var formulaMembers) && formulaMembers.Contains(value) ? new XAttribute("f", 1) : null,
                            !state.LayoutCache.GroupedMembers.ContainsKey(field) &&
                                retained.TryGetValue(field, out var missing) && missing.Contains(value) ? new XAttribute("m", 1) : null,
                            collapsed.TryGetValue(field, out var closed) && closed.Contains(value) ? new XAttribute("sd", "0") : null,
                            hidden.TryGetValue(field, out var removed) && removed.Contains(value) ||
                                selections?.Any(accept => !accept(value)) == true ? new XAttribute("h", 1) : null))
                        .Concat(subtotal || axis is null && selections is not null || pageSelection
                            ? [new XElement(S + "item", new XAttribute("t", "default"))] : [])),
                    WritePivotSortScope(sort, definition, state.LayoutCache, itemPositions),
                    display?.RepeatLabel == true ? LabelsExtension(PivotLabelsFieldExtension, "pivotField", "fillDownLabels") : null);
            })),
            AxisFields("rowFields", definition.RowFields),
            definition.RowFields.IsEmpty ? null : report is not null ? ReportRowItems() :
                AxisItems("rowItems", definition.RowFields, state.RowGroups, definition.ColumnTotals, dataAxis: false),
            AxisFields("colFields", multiMeasure ? definition.ColumnFields.Add(-2) : definition.ColumnFields),
            definition.ColumnFields.IsEmpty && !multiMeasure
                ? report is null ? null : CountedPivotElement("colItems", [new XElement(S + "i")])
                : AxisItems("colItems", definition.ColumnFields, state.ColumnGroups,
                    definition.RowTotals && !definition.ColumnFields.IsEmpty, multiMeasure),
            definition.Filters.IsEmpty ? null : CountedPivotElement("pageFields", definition.Filters.Select(filter =>
                new XElement(S + "pageField", new XAttribute("fld", filter.Field),
                    filter.AllMembers ? null : new XAttribute("item", itemPositions[filter.Field][filter.Member]),
                    new XAttribute("hier", -1)))),
            CountedPivotElement("dataFields", definition.Measures.Select(measure => new XElement(S + "dataField",
                new XAttribute("name", WorkbookPivots.Caption(measure, state.LayoutCache.Fields)), new XAttribute("fld", measure.Field),
                new XAttribute("subtotal", measure.Aggregate switch
                {
                    WorkbookPivotAggregate.Count => "count", WorkbookPivotAggregate.Average => "average", _ => "sum"
                }), WritePivotValueOptions(measure, numberFormats)))),
            WritePivotChartFormats(linkedCharts, itemPositions),
            new XElement(S + "pivotTableStyleInfo", new XAttribute("name", "PivotStyleMedium9"),
                new XAttribute("showRowHeaders", 1), new XAttribute("showColHeaders", 1),
                new XAttribute("showRowStripes", 0), new XAttribute("showColStripes", 0), new XAttribute("showLastColumn", 1)),
            WritePivotAxisFilters(definition, state.LayoutCache, table.SlicerCriteria),
            repeatDefault ? LabelsExtension(PivotLabelsTableExtension, "pivotTableDefinition", "fillDownLabelsDefault") : null);

        static XElement LabelsExtension(string uri, string name, string attribute) => new(S + "extLst",
            new XElement(S + "ext", new XAttribute("uri", uri), new XAttribute(XNamespace.Xmlns + "x14", PivotLabels2010),
                new XElement(PivotLabels2010 + name, new XAttribute(attribute, 1))));

        XElement? ReportRowItems()
        {
            var rows = new List<XElement>();
            var comparer = new WorkbookPivots.MemberComparer();
            ImmutableArray<FormulaValue> previous = [];
            foreach (var line in state.RowLines)
            {
                var path = line.Key;
                int shared = 0;
                int limit = Math.Min(previous.Length, path.Length - 1);
                while (shared < limit && comparer.Equals(previous[shared], path[shared])) shared++;
                rows.Add(new XElement(S + "i",
                    line.Kind == WorkbookPivots.PivotRowKind.Subtotal ? new XAttribute("t", "default") : null,
                    shared == 0 ? null : new XAttribute("r", shared),
                    path.Skip(shared).Select((value, offset) =>
                        new XElement(S + "x", new XAttribute("v", itemPositions[definition.RowFields[shared + offset]][value])))));
                previous = path;
            }
            if (definition.ColumnTotals)
                rows.Add(new XElement(S + "i", new XAttribute("t", "grand"), new XElement(S + "x")));
            return rows.Count > 0 ? CountedPivotElement("rowItems", rows) : null;
        }

        static XElement? AxisFields(string name, ImmutableArray<int> fields) => fields.IsEmpty ? null :
            CountedPivotElement(name, fields.Select(field => new XElement(S + "field", new XAttribute("x", field))));

        XElement? AxisItems(string name, ImmutableArray<int> fields, ImmutableArray<WorkbookPivots.Group> groups, bool totals, bool dataAxis)
        {
            var items = new List<XElement>();
            foreach (var group in groups)
                for (int measure = 0; measure < (dataAxis ? definition.Measures.Length : 1); measure++)
                    items.Add(new XElement(S + "i", dataAxis && measure > 0 ? new XAttribute("i", measure) : null,
                        group.Key.Select((value, field) => new XElement(S + "x", new XAttribute("v", itemPositions[fields[field]][value]))),
                        dataAxis ? Enumerable.Range(group.Key.Length, fields.Length - group.Key.Length)
                            .Select(_ => new XElement(S + "x", new XAttribute("v", MissingPivotItemIndex))) : null,
                        dataAxis ? new XElement(S + "x", new XAttribute("v", measure)) : null));
            if (totals)
                for (int measure = 0; measure < (dataAxis ? definition.Measures.Length : 1); measure++)
                    items.Add(new XElement(S + "i", new XAttribute("t", "grand"),
                        dataAxis && measure > 0 ? new XAttribute("i", measure) : null,
                        new XElement(S + "x")));
            return items.Count == 0 ? null : CountedPivotElement(name, items);
        }
    }

    private static XElement WriteSharedItems(IEnumerable<FormulaValue> source, bool indexed)
    {
        var members = source.ToArray();
        var kinds = members.Select(value => value.Kind).ToHashSet();
        bool textual = kinds.Contains(FormulaValueKind.Text) || kinds.Contains(FormulaValueKind.Error) ||
            kinds.Contains(FormulaValueKind.Boolean);
        return new XElement(S + "sharedItems", indexed ? new XAttribute("count", members.Length) : null,
            new XAttribute("containsSemiMixedTypes", textual || kinds.Contains(FormulaValueKind.Blank) ? 1 : 0),
            new XAttribute("containsMixedTypes", kinds.Count - (kinds.Contains(FormulaValueKind.Blank) ? 1 : 0) > 1 ? 1 : 0),
            new XAttribute("containsString", textual ? 1 : 0),
            new XAttribute("containsBlank", kinds.Contains(FormulaValueKind.Blank) ? 1 : 0),
            new XAttribute("containsNumber", kinds.Contains(FormulaValueKind.Number) ? 1 : 0),
            new XAttribute("containsInteger", kinds.Contains(FormulaValueKind.Number) &&
                members.All(value => value.Kind != FormulaValueKind.Number || value.Number == Math.Truncate(value.Number)) ? 1 : 0),
            indexed ? members.Select(WriteCacheValue) : null);
    }

    private static XElement WriteCacheValue(FormulaValue value) => value.Kind == FormulaValueKind.Blank
        ? new XElement(S + "m")
        : new XElement(S + (value.Kind switch
        {
            FormulaValueKind.Number => "n", FormulaValueKind.Boolean => "b", FormulaValueKind.Error => "e", _ => "s"
        }), new XAttribute("v", SpreadsheetValue(value)));

    private static XElement CountedPivotElement(string name, IEnumerable<XElement> children)
    {
        var items = children.ToArray();
        return new XElement(S + name, new XAttribute("count", items.Length), items);
    }
}
