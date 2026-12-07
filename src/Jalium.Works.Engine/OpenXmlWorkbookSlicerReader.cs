using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace Slicer2010 = "http://schemas.microsoft.com/office/spreadsheetml/2009/9/main";
    private static readonly XNamespace Timeline2013 = "http://schemas.microsoft.com/office/spreadsheetml/2010/11/main";
    private static readonly XNamespace SlicerDrawing = "http://schemas.microsoft.com/office/drawing/2010/slicer";
    private static readonly XNamespace TimelineDrawing = "http://schemas.microsoft.com/office/drawing/2012/timeslicer";
    private const string SlicerWorkbookExtension = "{BBE1A952-AA13-448e-AADC-164F8A28A991}";
    private const string SlicerSheetExtension = "{A8765BA9-456A-4dab-B4F3-ACF838C121DE}";
    private const string TableSlicerWorkbookExtension = "{46BE6895-7355-4a93-B00E-2C351335B9C9}";
    private const string TableSlicerSheetExtension = "{3A4CF648-6AED-40f4-86FF-DC5316D8AED3}";
    private const string TimelineWorkbookExtension = "{D0CA8CA8-9F24-4464-BF8E-62219DCF47F9}";
    private const string TimelineSheetExtension = "{7E03D99C-DC04-49d9-9315-930204A7B6E9}";
    private const string TableSlicerExtension = "{2F2917AC-EB37-4324-AD4E-5DD8C200BD13}";
    private const string PivotSlicerCacheExtension = "{725AE2AE-9491-48be-B2B4-4EB974FC3084}";
    private const string NativeSlicerCacheRelationship = "http://schemas.microsoft.com/office/2007/relationships/slicerCache";
    private const string NativeSlicerRelationship = "http://schemas.microsoft.com/office/2007/relationships/slicer";
    private const string NativeTimelineCacheRelationship = "http://schemas.microsoft.com/office/2011/relationships/timelineCache";
    private const string NativeTimelineRelationship = "http://schemas.microsoft.com/office/2011/relationships/timeline";

    private static bool IsWorkbookSlicerExtension(XElement extension) =>
        IsNativeExtension(extension, SlicerWorkbookExtension, Slicer2010 + "slicerCaches") ||
        IsNativeExtension(extension, TableSlicerWorkbookExtension, Timeline2013 + "slicerCaches") ||
        IsNativeExtension(extension, TimelineWorkbookExtension, Timeline2013 + "timelineCacheRefs");

    private static bool IsSheetSlicerExtension(XElement extension) =>
        IsNativeExtension(extension, SlicerSheetExtension, Slicer2010 + "slicerList") ||
        IsNativeExtension(extension, TableSlicerSheetExtension, Slicer2010 + "slicerList") ||
        IsNativeExtension(extension, TimelineSheetExtension, Timeline2013 + "timelineRefs");

    private static bool IsNativeExtension(XElement extension, string uri, XName body) =>
        Attr(extension, "uri") == uri && extension.Elements().Take(2).ToArray() is [var element] && element.Name == body;

    private sealed record SlicerSheet(Worksheet Sheet, string Part);
    private sealed record SlicerReport(Guid SheetId, string Name);
    private sealed record SlicerTableLink(Guid SheetId, Guid TableId, int Column);

    private sealed class NativeSlicer(Guid id, string name, string field, WorkbookSlicerKind kind, uint cacheId,
        ImmutableArray<SlicerReport> reports, SlicerTableLink? table, ImmutableArray<int> selected, WorkbookTimelineRange? dates)
    {
        internal Guid Id { get; } = id;
        internal string Name { get; } = name;
        internal string Field { get; } = field;
        internal WorkbookSlicerKind Kind { get; } = kind;
        internal uint CacheId { get; } = cacheId;
        internal ImmutableArray<SlicerReport> Reports { get; } = reports;
        internal SlicerTableLink? Table { get; } = table;
        internal ImmutableArray<int> SelectedIndices { get; } = selected;
        internal ImmutableArray<FormulaValue> Items { get; set; } = [];
        internal WorkbookTimelineRange? Dates { get; set; } = dates;
        internal List<WorksheetSlicerView> Views { get; } = [];
    }

    private sealed class NativeSlicers(List<NativeSlicer> entries, SupplementalSlicers supplemental)
    {
        internal ImmutableArray<WorkbookSlicerCriterion> PivotFilters(Guid sheetId, Guid pivotId, string name, uint? cacheId,
            XElement definition, ImmutableArray<string> fields, XElement[] metadata, FormulaValue[][] members, WorkbookDateSystem system)
        {
            var active = entries.Where(item => item.CacheId == cacheId &&
                item.Reports.Any(report => report.SheetId == sheetId && WorkbookSlicers.SameField(report.Name, name))).ToArray();
            var result = ImmutableArray.CreateBuilder<WorkbookSlicerCriterion>();
            foreach (var item in active)
            {
                int field = WorkbookSlicers.FieldIndex(fields, item.Field);
                if (field < 0) continue;
                if (item.Kind == WorkbookSlicerKind.Members)
                {
                    if (item.SelectedIndices.Any(index => (uint)index >= (uint)members[field].Length)) continue;
                    item.Items = [.. item.SelectedIndices.Select(index => members[field][index]).Distinct(new WorkbookPivots.MemberComparer())];
                    if (item.Items.IsEmpty) continue;
                    ReadMemberFilter(field, item.Items);
                    result.Add(new(item.Field, item.Items, null));
                }
                else if (item.Dates is not null)
                {
                    var native = TimelineRule(field, item.Field);
                    // On 1904 sheets the numeric rule is authoritative for the cached pivot values.
                    if (native is not null)
                    {
                        var operands = native.Descendants(S + "customFilter").ToArray();
                        if (operands.Length == 2 && PivotFinite(Attr(operands[0], "val"), out double lo) &&
                            PivotFinite(Attr(operands[1], "val"), out double hi) &&
                            WorkbookPivots.TryPivotDate(lo, system, out var first) && WorkbookPivots.TryPivotDate(hi, system, out var last) && first <= last)
                            item.Dates = new(DateOnly.FromDateTime(first), DateOnly.FromDateTime(last));
                        native.Remove();
                    }
                    result.Add(new(item.Field, [], item.Dates));
                }
            }
            var connection = new WorkbookSlicerConnection(sheetId, pivotId, WorkbookSlicerTargetKind.PivotTable);
            foreach (var slicer in supplemental.Slicers.Where(item => item.IsFiltered && item.Connections.Contains(connection)))
            {
                int field = WorkbookSlicers.FieldIndex(fields, slicer.Field);
                if (field < 0) continue;
                if (slicer.DateRange is not null) TimelineRule(field, slicer.Field)?.Remove();
                else ReadMemberFilter(field, slicer.SelectedItems);
                result.Add(new(slicer.Field, slicer.SelectedItems, slicer.DateRange));
            }
            return result.ToImmutable();

            XElement? TimelineRule(int field, string source) => Items(Child(definition, "filters"), "filter").FirstOrDefault(filter =>
                Integer(Attr(filter, "fld"), -1) == field && Attr(filter, "type") == "dateBetween" &&
                (Attr(filter, "name") is null || WorkbookSlicers.SameField(Attr(filter, "name")!, source)));

            void ReadMemberFilter(int field, ImmutableArray<FormulaValue> accepted)
            {
                var set = accepted.ToHashSet(new WorkbookPivots.MemberComparer());
                foreach (var member in Items(Child(metadata[field], "items"), "item"))
                {
                    int index = Integer(Attr(member, "x"), -1);
                    if ((uint)index < (uint)members[field].Length && !set.Contains(members[field][index]))
                        member.Attribute("h")?.Remove();
                }
                if (!PivotFlag(Attr(metadata[field], "multipleItemSelectionAllowed"))) return;
                metadata[field].Attribute("multipleItemSelectionAllowed")?.Remove();
                foreach (var page in Items(Child(definition, "pageFields"), "pageField").Where(page => Integer(Attr(page, "fld"), -1) == field))
                    page.Attribute("item")?.Remove();
            }
        }

        internal WorkbookDocument Finish(WorkbookDocument workbook, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
        {
            var selectors = ImmutableArray.CreateBuilder<WorkbookSlicer>();
            var sheets = workbook.Sheets;
            var calculation = new WorkbookCalculation(workbook);
            foreach (var entry in entries)
            {
                var links = ImmutableArray.CreateBuilder<WorkbookSlicerConnection>();
                foreach (var report in entry.Reports)
                    if (sheets.FirstOrDefault(sheet => sheet.Id == report.SheetId)?.PivotTables.FirstOrDefault(
                        pivot => WorkbookSlicers.SameField(pivot.Definition.Name, report.Name)) is { } pivot)
                        links.Add(new(report.SheetId, pivot.Definition.Id, WorkbookSlicerTargetKind.PivotTable));
                var values = entry.Items;
                if (entry.Table is { } target)
                {
                    int index = DocumentValidation.IndexOf(sheets, sheet => sheet.Id == target.SheetId);
                    var sheet = sheets[index];
                    var table = sheet.Tables.First(item => item.Id == target.TableId);
                    if (table.FilterColumns.FirstOrDefault(column => column.Column == target.Column)?.Criteria is WorksheetValueFilter filter)
                    {
                        var accepted = filter.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var selected = new HashSet<FormulaValue>(new WorkbookPivots.MemberComparer());
                        for (int row = table.FirstDataRow; row <= table.LastDataRow; row++)
                        {
                            var address = new CellAddress(row, table.Range.Left + target.Column);
                            var value = calculation.Value(sheet.Id, address);
                            var style = sheet.Cells.GetValueOrDefault(address)?.Style;
                            bool included = value.Kind == FormulaValueKind.Blank ? filter.IncludeBlank :
                                accepted.Contains(value.Display(culture: CultureInfo.InvariantCulture)) ||
                                accepted.Contains(value.Display(style, CultureInfo.InvariantCulture, workbook.DateSystem)) ||
                                MatchesSlicerDateFilter(filter, value, style, workbook.DateSystem);
                            if (included) selected.Add(value);
                        }
                        values = [.. selected];
                        if (!values.IsEmpty)
                        {
                            var revised = table with { FilterColumns = [.. table.FilterColumns.Where(column => column.Column != target.Column)] };
                            sheets = sheets.SetItem(index, sheet with { Tables = sheet.Tables.Replace(table, revised) });
                        }
                    }
                    links.Add(new(target.SheetId, target.TableId, WorkbookSlicerTargetKind.Table));
                }
                if (links.Count == 0)
                {
                    notices.Add(Loss("XLS-SLICER-LINK", part, $"切片器“{entry.Name}”没有可编辑的报表连接。"));
                    continue;
                }
                selectors.Add(new(entry.Id, entry.Name, entry.Field, entry.Kind, links.ToImmutable())
                {
                    SelectedItems = values, DateRange = entry.Dates, Views = [.. entry.Views]
                });
            }
            foreach (var slicer in supplemental.Slicers)
            {
                var links = slicer.Connections.Where(link => WorkbookSlicers.Resolve(workbook, link) is { } target &&
                    WorkbookSlicers.FieldIndex(WorkbookSlicers.SourceFields(target, slicer.Kind), slicer.Field) >= 0).ToImmutableArray();
                var views = slicer.Views.Where(view => view is not null && workbook.Sheets.Any(sheet => sheet.Id == view.SheetId)).ToImmutableArray();
                if (!links.IsEmpty) selectors.Add(slicer with { Connections = links, Views = views });
            }
            foreach (var state in supplemental.Tables)
            {
                int sheetIndex = Array.FindIndex(sheets.ToArray(), sheet => sheet.Id == state.SheetId);
                if (sheetIndex < 0) continue;
                var sheet = sheets[sheetIndex];
                if (sheet.Tables.FirstOrDefault(item => item.Id == state.TableId) is not { } table) continue;
                var restored = table with { FilterColumns = state.OriginalColumns };
                if (WorkbookTables.Valid(restored))
                    sheets = sheets.SetItem(sheetIndex, sheet with { Tables = sheet.Tables.Replace(table, restored) });
            }
            if (selectors.Count == 0) return workbook;
            var activeViews = selectors.SelectMany(slicer => slicer.Views).GroupBy(view => view.SheetId)
                .ToDictionary(group => group.Key, group => group.Select(view => view.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));
            sheets = [.. sheets.Select(sheet => activeViews.TryGetValue(sheet.Id, out var names)
                ? sheet with { DrawingPassthrough = [.. sheet.DrawingPassthrough.Where(item => !names.Contains(SlicerDrawingName(XElement.Parse(item.Xml)) ?? ""))] }
                : sheet)];
            return workbook with { Sheets = sheets, Slicers = selectors.ToImmutable() };
        }
    }

    private static NativeSlicers ReadNativeSlicers(PackageReader package, string part, XElement main,
        ImmutableArray<Worksheet> sheets, IReadOnlyList<string> sheetParts, IReadOnlyList<Guid?> scopes,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var byTab = Items(Child(main, "sheets"), "sheet").Zip(scopes)
            .Where(pair => pair.Second.HasValue && int.TryParse(Attr(pair.First, "sheetId"), out _))
            .GroupBy(pair => Integer(Attr(pair.First, "sheetId"))).ToDictionary(group => group.Key, group => group.First().Second!.Value);
        var sheetLinks = sheets.Zip(sheetParts).Select(pair => new SlicerSheet(pair.First, pair.Second)).ToArray();
        var caches = new List<NativeSlicer>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tableIds = new Dictionary<int, (SlicerSheet Owner, WorkbookTable Table, int[] Columns)>();
        foreach (var owner in sheetLinks.Where(link => !link.Sheet.Tables.IsEmpty))
            foreach (var tablePart in package.RelatedParts(owner.Part, "table"))
                if (package.TryXml(tablePart) is { } table && Integer(Attr(table, "id"), -1) is >= 0 and var id &&
                    owner.Sheet.Tables.FirstOrDefault(item => WorkbookSlicers.SameField(item.Name,
                        Attr(table, "displayName") ?? Attr(table, "name") ?? "")) is { } current)
                    tableIds.TryAdd(id, (owner, current, Items(Child(table, "tableColumns"), "tableColumn").Select(column => Integer(Attr(column, "id"), -1)).ToArray()));

        foreach (var extension in Items(Child(main, "extLst"), "ext").Where(IsWorkbookSlicerExtension))
            foreach (var reference in extension.Elements().Single().Elements())
            {
                package.CheckCancellation();
                bool timeline = reference.Name == Timeline2013 + "timelineCacheRef";
                if (caches.Count >= WorkbookSlicers.MaximumSlicers ||
                    RelationshipId(reference) is not { } relation ||
                    package.Related(part, timeline ? NativeTimelineCacheRelationship : NativeSlicerCacheRelationship, relation) is not { } target ||
                    package.TryXml(target) is not { } root ||
                    root.Name != (timeline ? Timeline2013 + "timelineCacheDefinition" : Slicer2010 + "slicerCacheDefinition") ||
                    Parse(root, timeline) is not { } cache || !names.Add(cache.Name))
                {
                    notices.Add(Loss("XLS-SLICER", part, "部分切片器或时间线的缓存类型需要原件保留。"));
                    continue;
                }
                caches.Add(cache);
            }

        int viewCount = 0;
        var byName = caches.ToDictionary(cache => cache.Name, StringComparer.OrdinalIgnoreCase);
        var viewNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var owner in sheetLinks)
        {
            if (caches.Count == 0) break;
            if (package.TryXml(owner.Part) is not { } sheet) continue;
            var position = new Dictionary<string, WorksheetChartAnchor>(StringComparer.OrdinalIgnoreCase);
            if (RelationshipId(Child(sheet, "drawing")) is { } link && package.Related(owner.Part, "drawing", link) is { } drawingPath &&
                package.TryXml(drawingPath) is { } drawing)
                foreach (var anchor in drawing.Elements())
                    if (SlicerDrawingName(anchor) is { } name && TryReadChartAnchor(anchor, out var bounds) && WorkbookCharts.ValidAnchor(bounds))
                        position.TryAdd(name, bounds);
            foreach (var extension in Items(Child(sheet, "extLst"), "ext").Where(IsSheetSlicerExtension))
                foreach (var reference in extension.Elements().Single().Elements())
                {
                    bool timeline = reference.Name == Timeline2013 + "timelineRef";
                    if (RelationshipId(reference) is not { } relation ||
                        package.Related(owner.Part, timeline ? NativeTimelineRelationship : NativeSlicerRelationship, relation) is not { } target ||
                        package.TryXml(target) is not { } widgets) continue;
                    foreach (var widget in widgets.Elements(timeline ? Timeline2013 + "timeline" : Slicer2010 + "slicer"))
                    {
                        if (viewCount >= WorkbookSlicers.MaximumViews || Attr(widget, "name") is not { } name || !WorkbookSlicers.ValidLabel(name) ||
                            Attr(widget, "cache") is not { } cacheName || !byName.TryGetValue(cacheName, out var cache) ||
                            !position.TryGetValue(name, out var anchor) || !viewNames.Add(name)) continue;
                        string caption = Attr(widget, "caption") is { } text && WorkbookSlicers.ValidLabel(text) ? text : cache.Field;
                        cache.Views.Add(new(package.Identity("slicerView:" + name), owner.Sheet.Id, name, caption, anchor)
                        {
                            Columns = Math.Clamp(Integer(Attr(widget, "columnCount"), 1), 1, 12),
                            Style = WorkbookSlicers.ValidLabel(Attr(widget, "style")) ? Attr(widget, "style") : null,
                            ShowHeader = PivotDefaultOn(Attr(widget, "showCaption")),
                            Unit = (WorkbookTimelineUnit)Math.Clamp(Integer(Attr(widget, "level"), 2), 0, 3)
                        });
                        viewCount++;
                    }
                }
        }
        return new(caches, ReadSupplementalSlicers(main, part, notices));

        NativeSlicer? Parse(XElement root, bool timeline)
        {
            if (Attr(root, "name") is not { } name || !WorkbookSlicers.ValidLabel(name) ||
                Attr(root, "sourceName") is not { } field || !WorkbookSlicers.ValidLabel(field)) return null;
            var kind = timeline ? WorkbookSlicerKind.Timeline : WorkbookSlicerKind.Members;
            var id = package.Identity("slicer:" + name);
            if (!timeline && root.Descendants(Timeline2013 + "tableSlicerCache").FirstOrDefault() is { } table &&
                tableIds.TryGetValue(Integer(Attr(table, "tableId"), -1), out var owner))
            {
                int column = Array.IndexOf(owner.Columns, Integer(Attr(table, "column"), -1));
                if ((uint)column >= (uint)owner.Table.Columns.Length) return null;
                return new(id, name, owner.Table.Columns[column].Title, kind, 0, [], new(owner.Owner.Sheet.Id, owner.Table.Id, column), [], null);
            }
            var refs = Items(Child(root, "pivotTables"), "pivotTable").Take(WorkbookPivots.MaximumTables + 1).ToArray();
            var reports = refs.Where(item => byTab.ContainsKey(Integer(Attr(item, "tabId"), -1)) &&
                WorkbookNames.ValidName(Attr(item, "name"))).Select(item => new SlicerReport(byTab[Integer(Attr(item, "tabId"))], Attr(item, "name")!)).Distinct().ToImmutableArray();
            if (reports.IsEmpty || refs.Length > WorkbookPivots.MaximumTables) return null;
            if (timeline)
            {
                var state = root.Element(Timeline2013 + "state");
                if (!uint.TryParse(Attr(state, "pivotCacheId"), NumberStyles.None, CultureInfo.InvariantCulture, out uint cache)) return null;
                WorkbookTimelineRange? dates = null;
                if (state?.Element(Timeline2013 + "selection") is { } selection)
                {
                    if (!SlicerDate(Attr(selection, "startDate"), out var start) || !SlicerDate(Attr(selection, "endDate"), out var end) || start > end)
                        return null;
                    dates = new(start, end);
                }
                return new(id, name, field, kind, cache, reports, null, [], dates);
            }
            if (root.Element(Slicer2010 + "data")?.Element(Slicer2010 + "tabular") is not { } data ||
                !uint.TryParse(Attr(data, "pivotCacheId"), NumberStyles.None, CultureInfo.InvariantCulture, out uint cacheId)) return null;
            var items = Items(Child(data, "items"), "i").Take(WorkbookSlicers.MaximumMembers + 1).ToArray();
            if (items.Length > WorkbookSlicers.MaximumMembers) return null;
            var selected = items.Where(item => PivotFlag(Attr(item, "s"))).Select(item => Integer(Attr(item, "x"), -1)).ToImmutableArray();
            if (selected.Any(index => index < 0)) return null;
            return new(id, name, field, kind, cacheId, reports, null, selected.Length == items.Length ? [] : selected, null);
        }
    }

    private static bool MatchesSlicerDateFilter(WorksheetValueFilter filter, FormulaValue value, CellStyle? style, WorkbookDateSystem system) =>
        !filter.DateGroups.IsEmpty && WorksheetNumberFormatting.UsesCalendarDate(value, style) &&
        WorkbookPivots.TryPivotDate(value.Number, system, out var date) && filter.DateGroups.Any(group =>
            group.Year == date.Year && (group.Month is null || group.Month == date.Month) &&
            (group.Day is null || group.Day == date.Day) && (group.Hour is null || group.Hour == date.Hour) &&
            (group.Minute is null || group.Minute == date.Minute) && (group.Second is null || group.Second == date.Second));

    private static string? SlicerDrawingName(XElement anchor) =>
        Attr(anchor.Descendants(SlicerDrawing + "slicer").FirstOrDefault() ??
             anchor.Descendants(TimelineDrawing + "timeslicer").FirstOrDefault(), "name");

    private static bool SlicerDate(string? text, out DateOnly date)
    {
        date = default;
        return text is { Length: >= 10 } && DateOnly.TryParseExact(text.AsSpan(0, 10), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static uint? NativeSlicerCacheId(XElement root)
    {
        var extension = Items(Child(root, "extLst"), "ext").FirstOrDefault(item =>
            IsNativeExtension(item, PivotSlicerCacheExtension, Slicer2010 + "pivotCacheDefinition"));
        return uint.TryParse(Attr(extension?.Element(Slicer2010 + "pivotCacheDefinition"), "pivotCacheId"),
            NumberStyles.None, CultureInfo.InvariantCulture, out uint id) ? id : null;
    }
}
