using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed class PivotCacheGroup(WorkbookPivotTable first)
    {
        internal List<WorkbookPivotTable> Reports { get; } = [first];
        internal int CacheId { get; set; }
        internal Dictionary<FormulaValue, int>[]? Members { get; set; }
        internal uint SlicerId => 1_500_000_000u + (uint)CacheId;
    }

    internal static IEnumerable<CompatibilityNotice> SlicerCompatibilityNotices(WorkbookDocument workbook)
    {
        if (workbook.Slicers.IsEmpty) yield break;
        foreach (var slicer in new SlicerExport(workbook).Supplemental)
            yield return new("XLS-SLICER-CONNECTION", slicer.Name, CompatibilityImpact.PotentialLoss,
                "Excel 可查看应用筛选后的结果。此切片器的连接与筛选状态保存在工作簿扩展中，可在 Jalium Works 继续编辑。");
    }

    private sealed class SlicerExport
    {
        private sealed record Entry(WorkbookSlicer Slicer, int Index, PivotCacheGroup? PivotCache, int TableId, int TableColumn);

        private readonly WorkbookDocument _workbook;
        private readonly Dictionary<Guid, PivotCacheGroup> _groups = [];
        private readonly List<Entry> _entries = [];
        internal ImmutableArray<WorkbookSlicer> Supplemental { get; }
        internal int NextPivotNumber;

        internal SlicerExport(WorkbookDocument workbook)
        {
            _workbook = workbook;
            var activeReports = workbook.Slicers.SelectMany(slicer => slicer.Connections)
                .Where(link => link.Kind == WorkbookSlicerTargetKind.PivotTable).Select(link => link.TableId).ToHashSet();
            var groups = new List<PivotCacheGroup>();
            foreach (var pivot in workbook.Sheets.SelectMany(sheet => sheet.PivotTables))
            {
                if (!activeReports.Contains(pivot.Definition.Id) || HasGroupedCalculatedItems(pivot.Definition)) continue;
                var group = groups.FirstOrDefault(candidate => WorkbookPivots.CanShareCache(candidate.Reports[0], pivot));
                if (group is null) groups.Add(group = new(pivot));
                else group.Reports.Add(pivot);
                _groups.Add(pivot.Definition.Id, group);
            }

            var tableNumbers = workbook.Sheets.SelectMany(sheet => sheet.Tables).Select((table, index) => (table.Id, Number: index + 1))
                .ToDictionary(item => item.Id, item => item.Number);
            var extras = ImmutableArray.CreateBuilder<WorkbookSlicer>();
            foreach (var slicer in workbook.Slicers)
            {
                var members = slicer.Connections.Select(connection => _groups.GetValueOrDefault(connection.TableId)).Distinct().ToArray();
                if (members is [var group] && group is not null && !workbook.Slicers.Any(other =>
                    other.Id != slicer.Id && other.Kind == slicer.Kind && WorkbookSlicers.SameField(other.Field, slicer.Field) &&
                    other.Connections.Any(connection => _groups.GetValueOrDefault(connection.TableId) == group)))
                    _entries.Add(new(slicer, _entries.Count + 1, group, 0, 0));
                else if (slicer.Kind == WorkbookSlicerKind.Members && slicer.Connections is [var link] &&
                    WorkbookSlicers.Resolve(workbook, link)?.Table is { } table && tableNumbers.TryGetValue(table.Id, out int number))
                {
                    int column = WorkbookSlicers.FieldIndex([.. table.Columns.Select(item => item.Title)], slicer.Field);
                    if (table.FilterColumns.Any(filter => filter.Column == column) || workbook.Slicers.Any(other =>
                        other.Id != slicer.Id && WorkbookSlicers.SameField(other.Field, slicer.Field) && other.Connections.Contains(link)))
                        extras.Add(slicer);
                    else _entries.Add(new(slicer, _entries.Count + 1, null, number, column + 1));
                }
                else extras.Add(slicer);
            }
            Supplemental = extras.ToImmutable();
        }

        internal PivotCacheGroup? Group(WorkbookPivotTable table) => _groups.GetValueOrDefault(table.Definition.Id);

        internal IEnumerable<(WorkbookSlicer Slicer, WorksheetSlicerView View)> Views(Guid sheetId) =>
            _entries.SelectMany(entry => entry.Slicer.Views.Where(view => view.SheetId == sheetId).Select(view => (entry.Slicer, view)));

        internal XElement? WriteWorkbook(PackageWriter package, XElement? extensions,
            List<(string Id, string Type, string Target)> relationships)
        {
            var pivots = new XElement(Slicer2010 + "slicerCaches");
            var tables = new XElement(Timeline2013 + "slicerCaches");
            var timelines = new XElement(Timeline2013 + "timelineCacheRefs");
            var sheetIds = _workbook.Sheets.Select((sheet, index) => (sheet.Id, Number: index + 1)).ToDictionary(item => item.Id, item => item.Number);
            foreach (var entry in _entries)
            {
                var slicer = entry.Slicer;
                package.Identity("slicer:" + slicer.Name, slicer.Id);
                string relation = $"rIdSlicerCache{entry.Index}";
                if (slicer.Kind == WorkbookSlicerKind.Timeline)
                {
                    string file = $"timelineCaches/timelineCache{entry.Index}.xml";
                    timelines.Add(new XElement(Timeline2013 + "timelineCacheRef", new XAttribute(R + "id", relation)));
                    relationships.Add((relation, NativeTimelineCacheRelationship, file));
                    var bounds = WorkbookSlicers.State(_workbook, slicer).AvailableDates ??
                        slicer.DateRange ?? new(new DateOnly(1900, 1, 1), new DateOnly(1900, 12, 31));
                    var first = new DateOnly(bounds.Start.Year, 1, 1);
                    var last = new DateOnly(Math.Min(9999, bounds.End.Year + 1), 1, 1);
                    package.Add("xl/" + file, new XElement(Timeline2013 + "timelineCacheDefinition",
                        new XAttribute("name", slicer.Name), new XAttribute("sourceName", slicer.Field),
                        Reports(Timeline2013, slicer),
                        new XElement(Timeline2013 + "state",
                            new XAttribute("minimalRefreshVersion", 6), new XAttribute("lastRefreshVersion", 6),
                            new XAttribute("pivotCacheId", entry.PivotCache!.SlicerId),
                            new XAttribute("filterType", "dateBetween"),
                            slicer.DateRange is { } chosen ? Dates(Timeline2013 + "selection", chosen) : null,
                            Dates(Timeline2013 + "bounds", new(first, last)))),
                        "application/vnd.ms-excel.timelineCache+xml");
                }
                else
                {
                    string file = $"slicerCaches/slicerCache{entry.Index}.xml";
                    (entry.PivotCache is null ? tables : pivots).Add(new XElement(Slicer2010 + "slicerCache", new XAttribute(R + "id", relation)));
                    relationships.Add((relation, NativeSlicerCacheRelationship, file));
                    var root = new XElement(Slicer2010 + "slicerCacheDefinition",
                        new XAttribute("name", slicer.Name), new XAttribute("sourceName", slicer.Field));
                    if (entry.PivotCache is { } cache)
                    {
                        int field = WorkbookSlicers.FieldIndex(WorkbookPivots.LayoutCache(cache.Reports[0].Definition, cache.Reports[0].Cache).Fields, slicer.Field);
                        var members = cache.Members![field];
                        var state = WorkbookSlicers.State(_workbook, slicer).Items.ToDictionary(item => item.Value, new WorkbookPivots.MemberComparer());
                        var chosen = slicer.SelectedItems.ToHashSet(new WorkbookPivots.MemberComparer());
                        var ordered = members.OrderBy(item => item.Key.Kind == FormulaValueKind.Blank)
                            .ThenBy(item => item.Key.Kind).ThenBy(item => item.Key.Number).ThenBy(item => item.Key.Text, StringComparer.OrdinalIgnoreCase);
                        root.Add(Reports(Slicer2010, slicer),
                            new XElement(Slicer2010 + "data", new XElement(Slicer2010 + "tabular", new XAttribute("pivotCacheId", cache.SlicerId),
                                new XElement(Slicer2010 + "items", new XAttribute("count", members.Count),
                                    ordered.Select(item => new XElement(Slicer2010 + "i", new XAttribute("x", item.Value),
                                        chosen.Count == 0 || chosen.Contains(item.Key) ? new XAttribute("s", 1) : null,
                                        state.TryGetValue(item.Key, out var member) && !member.HasData ? new XAttribute("nd", 1) : null))))));
                    }
                    else
                    {
                        root.Add(new XElement(Slicer2010 + "extLst", Extension(TableSlicerExtension,
                            new XElement(Timeline2013 + "tableSlicerCache", new XAttribute("tableId", entry.TableId),
                                new XAttribute("column", entry.TableColumn)))));
                    }
                    package.Add("xl/" + file, root, "application/vnd.ms-excel.slicerCache+xml");
                }
            }
            if (pivots.HasElements || tables.HasElements || timelines.HasElements || !Supplemental.IsEmpty)
            {
                extensions ??= new XElement(S + "extLst");
                if (pivots.HasElements) extensions.Add(Extension(SlicerWorkbookExtension, pivots));
                if (tables.HasElements) extensions.Add(Extension(TableSlicerWorkbookExtension, tables));
                if (timelines.HasElements) extensions.Add(Extension(TimelineWorkbookExtension, timelines));
                if (!Supplemental.IsEmpty) extensions.Add(WriteSupplementalSlicers(_workbook, Supplemental));
            }
            return extensions;

            XElement Reports(XNamespace ns, WorkbookSlicer filter) => new(ns + "pivotTables", filter.Connections.Select(connection =>
                new XElement(ns + "pivotTable", new XAttribute("tabId", sheetIds[connection.SheetId]),
                    new XAttribute("name", WorkbookPivots.Find(_workbook, connection.SheetId, connection.TableId).Definition.Name))));
        }

        internal XElement? WriteSheet(PackageWriter package, Worksheet sheet, int index, XElement? extensions,
            List<(string Id, string Type, string Target)> relationships)
        {
            var views = Views(sheet.Id).ToArray();
            foreach (var group in views.GroupBy(item => item.Slicer.Kind == WorkbookSlicerKind.Timeline ? 2 :
                item.Slicer.Connections[0].Kind == WorkbookSlicerTargetKind.Table ? 1 : 0))
            {
                bool timeline = group.Key == 2;
                string folder = timeline ? "timelines" : "slicers";
                string name = timeline ? "timeline" : "slicer";
                XNamespace ns = timeline ? Timeline2013 : Slicer2010;
                string file = $"{name}{index + 1}-{group.Key}.xml";
                string relationship = $"rIdSlicers{group.Key}";
                relationships.Add((relationship, timeline ? NativeTimelineRelationship : NativeSlicerRelationship, $"../{folder}/{file}"));
                package.Add($"xl/{folder}/{file}", new XElement(ns + folder, group.Select(item =>
                    new XElement(ns + name,
                        new XAttribute("name", item.View.Name), new XAttribute("cache", item.Slicer.Name),
                        new XAttribute("caption", item.View.Caption), item.View.Style is { } style ? new XAttribute("style", style) : null,
                        item.View.ShowHeader ? null : new XAttribute("showCaption", 0),
                        timeline ? new object[] { new XAttribute("level", (int)item.View.Unit),
                            new XAttribute("selectionLevel", (int)item.View.Unit),
                            new XAttribute("scrollPosition", DateText(item.Slicer.DateRange?.Start ??
                                WorkbookSlicers.State(_workbook, item.Slicer).AvailableDates?.Start ?? new DateOnly(1900, 1, 1))) } :
                            new object[] { new XAttribute("columnCount", item.View.Columns), new XAttribute("rowHeight", 209550) }))),
                    $"application/vnd.ms-excel.{name}+xml");
                foreach (var (_, view) in group) package.Identity("slicerView:" + view.Name, view.Id);
                extensions ??= new XElement(S + "extLst");
                extensions.Add(Extension(timeline ? TimelineSheetExtension : group.Key == 1 ? TableSlicerSheetExtension : SlicerSheetExtension,
                    new XElement(ns + (timeline ? "timelineRefs" : "slicerList"),
                        new XElement(ns + (timeline ? "timelineRef" : "slicer"), new XAttribute(R + "id", relationship)))));
            }
            return extensions;
        }

        private static XElement Dates(XName name, WorkbookTimelineRange dates) => new(name,
            new XAttribute("startDate", DateText(dates.Start)), new XAttribute("endDate", DateText(dates.End)));

        private static string DateText(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00";
    }

    private static XElement Extension(string uri, XElement body) =>
        new(S + "ext", new XAttribute("uri", uri), body);

    private static XElement NativeSlicerCacheExtension(uint id) => new(S + "extLst", Extension(PivotSlicerCacheExtension,
        new XElement(Slicer2010 + "pivotCacheDefinition", new XAttribute("pivotCacheId", id))));

    private static XElement WriteSlicerFrame(WorkbookSlicer slicer, WorksheetSlicerView view, uint id)
    {
        XNamespace ns = slicer.Kind == WorkbookSlicerKind.Timeline ? TimelineDrawing : SlicerDrawing;
        string tag = slicer.Kind == WorkbookSlicerKind.Timeline ? "timeslicer" : "slicer";
        string prefix = slicer.Kind == WorkbookSlicerKind.Timeline ? "tsle" : "sle";
        var frame = new XElement(WorksheetDrawing + "graphicFrame", new XAttribute("macro", ""),
            new XElement(WorksheetDrawing + "nvGraphicFramePr",
                new XElement(WorksheetDrawing + "cNvPr", new XAttribute("id", id), new XAttribute("name", view.Name)),
                new XElement(WorksheetDrawing + "cNvGraphicFramePr")),
            new XElement(WorksheetDrawing + "xfrm", new XElement(A + "off", new XAttribute("x", 0), new XAttribute("y", 0)),
                new XElement(A + "ext", new XAttribute("cx", 0), new XAttribute("cy", 0))),
            new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", ns.NamespaceName),
                new XElement(ns + tag, new XAttribute("name", view.Name)))));
        return new XElement(MarkupCompatibility + "AlternateContent",
            new XElement(MarkupCompatibility + "Choice", new XAttribute(XNamespace.Xmlns + prefix, ns), new XAttribute("Requires", prefix), frame),
            new XElement(MarkupCompatibility + "Fallback",
                new XElement(WorksheetDrawing + "sp", new XElement(WorksheetDrawing + "nvSpPr",
                    new XElement(WorksheetDrawing + "cNvPr", new XAttribute("id", 0), new XAttribute("name", "")),
                    new XElement(WorksheetDrawing + "cNvSpPr")),
                    new XElement(WorksheetDrawing + "spPr", new XElement(A + "prstGeom", new XAttribute("prst", "rect"), new XElement(A + "avLst"))),
                    new XElement(WorksheetDrawing + "txBody", new XElement(A + "bodyPr"), new XElement(A + "lstStyle"),
                        new XElement(A + "p", new XElement(A + "r", new XElement(A + "t", view.Caption)))))));
    }
}
