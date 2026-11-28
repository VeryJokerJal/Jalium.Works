using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string OutlineManualVisibilityRelationship = "https://works.jalium.app/relationships/worksheet-manual-visibility";
    private static readonly XNamespace OutlineVisibility = "https://works.jalium.app/worksheet-visibility/1";

    private sealed record OutlineReadResult(WorksheetOutline? Outline, ImmutableArray<int> ManualRows,
        ImmutableArray<int> ManualColumns, ImmutableArray<int> VerifiedManualRows, ImmutableDictionary<int, double> ColumnWidths);

    private static OutlineReadResult ReadWorksheetOutline(PackageReader package, XElement sheet, string part,
        SortedSet<int> hiddenRows, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        bool unsupported = false;
        var rowLevels = new SortedDictionary<int, int>();
        var rowMarkers = new HashSet<int>();
        int previous = 0;
        foreach (var row in Items(Child(sheet, "sheetData"), "row"))
        {
            int index = Integer(Attr(row, "r"), previous + 1) - 1;
            previous = index + 1;
            if (index is < 0 or >= CellAddress.RowCount) continue;
            if (Level(row) is > 0 and var level) rowLevels[index] = level;
            if (Attr(row, "collapsed") is "1" or "true") rowMarkers.Add(index);
        }

        var columnLevels = new SortedDictionary<int, int>();
        var columnMarkers = new HashSet<int>();
        var hiddenColumns = new SortedSet<int>();
        var widths = ImmutableDictionary.CreateBuilder<int, double>();
        foreach (var column in Items(Child(sheet, "cols"), "col"))
        {
            package.CheckCancellation();
            int first = Integer(Attr(column, "min"), 0) - 1;
            int last = Integer(Attr(column, "max"), 0) - 1;
            if (first < 0 || last < first || last >= CellAddress.ColumnCount)
            {
                unsupported = true;
                continue;
            }
            if (!HasOnlyAttributes(column, "min", "max", "hidden", "outlineLevel", "collapsed", "width", "customWidth"))
                unsupported = true;
            int level = Level(column);
            bool collapsed = Attr(column, "collapsed") is "1" or "true";
            bool hidden = Attr(column, "hidden") is "1" or "true";
            double? width = Attr(column, "width") is { } raw ? Number(raw, double.NaN) : null;
            if (!WorksheetGridLayout.ValidWidth(width))
            {
                unsupported = true;
                width = null;
            }
            hidden |= width == 0;
            if (level == 0 && !collapsed && !hidden && !width.HasValue) continue;
            for (int index = first; index <= last; index++)
            {
                if (level != 0) columnLevels[index] = level;
                if (collapsed) columnMarkers.Add(index);
                if (hidden) hiddenColumns.Add(index);
                if (width.HasValue) widths[index] = width.Value;
            }
        }
        var settings = Child(Child(sheet, "sheetPr"), "outlinePr");
        if (settings is not null && !HasOnlyAttributes(settings, "summaryBelow", "summaryRight", "showOutlineSymbols")) unsupported = true;
        var groups = ImmutableArray.CreateBuilder<WorksheetOutlineGroup>();
        bool below = Attr(settings, "summaryBelow") is not ("0" or "false");
        bool right = Attr(settings, "summaryRight") is not ("0" or "false");
        bool symbols = Attr(settings, "showOutlineSymbols") is not ("0" or "false");
        AddGroups(WorksheetAxis.Row, rowLevels, rowMarkers, below);
        AddGroups(WorksheetAxis.Column, columnLevels, columnMarkers, right);
        if (rowMarkers.Count != 0 || columnMarkers.Count != 0) unsupported = true;
        WorksheetOutline? outline = settings is not null || groups.Count > 0
            ? new WorksheetOutline(groups.ToImmutable(), below, right, symbols) : null;
        try { WorksheetOutline.Validate(outline, []); }
        catch (InvalidDataException)
        {
            outline = null;
            unsupported = true;
        }

        var manualRows = new SortedSet<int>(hiddenRows);
        var manualColumns = new SortedSet<int>(hiddenColumns);
        if (outline is { } active)
        {
            manualRows.ExceptWith(active.CollapsedPositions(WorksheetAxis.Row));
            manualColumns.ExceptWith(active.CollapsedPositions(WorksheetAxis.Column));
        }
        var verifiedRows = ImmutableArray.CreateBuilder<int>();
        if (package.Related(part, OutlineManualVisibilityRelationship) is { } statePart &&
            package.TryXml(statePart) is { } state && state.Name == OutlineVisibility + "manualVisibility")
        {
            foreach (var item in state.Elements(OutlineVisibility + "row"))
            {
                int index = Integer(Attr(item, "r"), 0) - 1;
                if (!hiddenRows.Contains(index)) continue;
                manualRows.Add(index);
                verifiedRows.Add(index);
            }
            foreach (var item in state.Elements(OutlineVisibility + "col"))
            {
                int index = Integer(Attr(item, "c"), 0) - 1;
                if (hiddenColumns.Contains(index)) manualColumns.Add(index);
            }
        }
        if (manualColumns.Count == CellAddress.ColumnCount)
        {
            manualColumns.Remove(0);
            unsupported = true;
        }
        if (unsupported)
            notices.Add(Loss("XLS-OUTLINE-DESIGN", part, "无法映射的大纲标记、列宽或列样式需要在源文件中保留。"));
        return new OutlineReadResult(outline, [.. manualRows], [.. manualColumns], [.. verifiedRows.Distinct().Order()], widths.ToImmutable());

        int Level(XElement node)
        {
            int level = Integer(Attr(node, "outlineLevel"));
            if (level is >= 0 and <= 7) return level;
            unsupported = true;
            return 0;
        }

        void AddGroups(WorksheetAxis axis, SortedDictionary<int, int> levels, HashSet<int> markers, bool summaryAfter)
        {
            if (levels.Count > WorksheetOutline.MaximumGroupPositions)
            {
                unsupported = true;
                return;
            }
            for (int level = 1; level <= 7; level++)
            {
                int first = -1, last = -1;
                foreach (var (index, itemLevel) in levels)
                {
                    if (itemLevel < level) continue;
                    if (index != last + 1) FinishSpan();
                    if (first < 0) first = index;
                    last = index;
                }
                FinishSpan();

                void FinishSpan()
                {
                    if (first < 0) return;
                    if (groups.Count >= WorksheetOutline.MaximumGroups)
                    {
                        unsupported = true;
                        first = -1;
                        return;
                    }
                    int summary = summaryAfter ? last + 1 : first - 1;
                    bool collapsed = levels.GetValueOrDefault(summary) == level - 1 && markers.Remove(summary);
                    groups.Add(new WorksheetOutlineGroup(axis, first, last, level, collapsed));
                    first = -1;
                }
            }
        }
    }

    private static void WriteWorksheetManualVisibility(PackageWriter package, Worksheet sheet,
        WorksheetRowVisibility rows, int sheetIndex, List<(string Id, string Type, string Target)> relationships)
    {
        var collapsedRows = sheet.Outline?.CollapsedPositions(WorksheetAxis.Row) ?? [];
        var collapsedColumns = sheet.Outline?.CollapsedPositions(WorksheetAxis.Column) ?? [];
        var overlap = sheet.ManuallyHiddenRows.Where(row => rows.FilteredRows.BinarySearch(row) >= 0 || collapsedRows.BinarySearch(row) >= 0).ToArray();
        var hiddenColumns = sheet.ManuallyHiddenColumns.Where(column => collapsedColumns.BinarySearch(column) >= 0).ToArray();
        if (overlap.Length == 0 && hiddenColumns.Length == 0) return;
        string file = $"worksheet-visibility{sheetIndex + 1}.xml";
        package.Add($"xl/jalium/{file}", new XElement(OutlineVisibility + "manualVisibility",
            overlap.Select(row => new XElement(OutlineVisibility + "row", new XAttribute("r", row + 1))),
            hiddenColumns.Select(column => new XElement(OutlineVisibility + "col", new XAttribute("c", column + 1)))),
            "application/vnd.jalium.works.worksheet-visibility+xml");
        relationships.Add(("rIdWorksVisibility", OutlineManualVisibilityRelationship, "../jalium/" + file));
    }

    private static XElement? WriteWorksheetOutlineProperties(WorksheetOutline? outline)
        => outline is null ? null : new(S + "outlinePr", new XAttribute("summaryBelow", outline.SummaryBelow),
            new XAttribute("summaryRight", outline.SummaryRight), new XAttribute("showOutlineSymbols", outline.ShowSymbols));

    private static XElement? WriteWorksheetColumns(WorksheetColumnVisibility visibility, OutlineAxisExport outline,
        ImmutableDictionary<int, double> widths)
    {
        if (visibility.Hidden.IsEmpty && outline.Coordinates.Count == 0 && widths.IsEmpty) return null;
        var columns = new XElement(S + "cols");
        int first = -1, last = -1;
        (int Level, bool Marker, bool Hidden, double? Width) previous = default;
        foreach (int index in visibility.Hidden.Concat(outline.Coordinates).Concat(widths.Keys).Distinct().Order())
        {
            var style = (outline.Level(index), outline.IsSummary(index), !visibility.IsVisible(index),
                widths.TryGetValue(index, out double width) ? (double?)width : null);
            if (first < 0 || index != last + 1 || previous != style)
            {
                Flush();
                first = index;
                previous = style;
            }
            last = index;
        }
        Flush();
        return columns;

        void Flush()
        {
            if (first < 0) return;
            columns.Add(new XElement(S + "col", new XAttribute("min", first + 1), new XAttribute("max", last + 1),
                previous.Level > 0 ? new XAttribute("outlineLevel", previous.Level) : null,
                previous.Hidden ? new XAttribute("hidden", 1) : null, previous.Marker ? new XAttribute("collapsed", 1) : null,
                previous.Width is { } width ? new XAttribute("width", width) : null,
                previous.Width.HasValue ? new XAttribute("customWidth", 1) : null));
        }
    }

    private sealed class OutlineAxisExport
    {
        private readonly Dictionary<int, int> _levels = [];
        private readonly HashSet<int> _markers = [];
        internal IReadOnlyCollection<int> Coordinates { get; }
        internal int MaximumLevel { get; }

        internal OutlineAxisExport(WorksheetOutline? outline, WorksheetAxis axis)
        {
            if (outline is not null)
                foreach (var group in outline.Groups.Where(group => group.Axis == axis).OrderBy(group => group.Level))
                {
                    MaximumLevel = group.Level;
                    for (int index = group.First; index <= group.Last; index++) _levels[index] = group.Level;
                    if (group.Collapsed) _markers.Add(outline.SummaryPosition(group));
                }
            Coordinates = [.. _levels.Keys.Concat(_markers).Distinct()];
        }

        internal int Level(int index) => _levels.GetValueOrDefault(index);
        internal bool IsSummary(int index) => _markers.Contains(index);
    }
}
