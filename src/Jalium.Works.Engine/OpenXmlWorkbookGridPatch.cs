using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static IEnumerable<XElement> NativeWorksheetColumns(XElement sheet)
        => sheet.Elements(sheet.Name.Namespace + "cols").SelectMany(group => group.Elements(sheet.Name.Namespace + "col"));

    private static bool OrderedNativeColumnRanges(XElement sheet)
    {
        var ns = sheet.Name.Namespace;
        int previous = 0;
        foreach (var group in sheet.Elements(ns + "cols"))
        foreach (var column in group.Elements())
        {
            int first = Integer(Attr(column, "min")), last = Integer(Attr(column, "max"));
            if (column.Name != ns + "col" || first <= previous || last < first || last > CellAddress.ColumnCount) return false;
            previous = last;
        }
        return true;
    }

    private static void PatchWorksheetGrid(PackageReader package, XElement sheetXml, XElement data, string sheetPart,
        Worksheet previous, Worksheet sheet, WorkbookGridPatch patch, WorkbookCalculation? calculation, Dictionary<string, XElement> parts)
    {
        var nativeVisibility = Child(sheetXml, "drawing") is null ? null : ReadNativeGridVisibility(sheetXml, data, previous);
        if (!patch.Rows.IsEmpty)
        {
            var visibility = patch.ChangesRowVisibility ? calculation!.GetRowVisibility(sheet.Id, package.Cancellation) : null;
            PatchNativeRows(data, sheet, patch.Rows, visibility, package.Cancellation);
        }
        if (!patch.Columns.IsEmpty) PatchNativeColumns(sheetXml, data, sheet, patch.Columns, package.Cancellation);
        if (patch.ChangesVisibility) PatchManualVisibility(package, sheetPart, sheet, patch, parts);
        if (nativeVisibility is not null)
            PatchNativeDrawingAnchors(package, sheetPart, sheetXml, previous, sheet, nativeVisibility,
                ReadNativeGridVisibility(sheetXml, data, sheet), patch, parts);
    }

    private static void PatchNativeRows(XElement data, Worksheet sheet, ImmutableArray<WorkbookAxisPatch> patches,
        WorksheetRowVisibility? visibility, CancellationToken token)
    {
        var ns = data.Name.Namespace;
        var rows = data.Elements(ns + "row").ToArray();
        int cursor = 0;
        foreach (var change in patches)
        {
            token.ThrowIfCancellationRequested();
            int number = change.Index + 1;
            while (cursor < rows.Length && Integer(Attr(rows[cursor], "r")) < number) cursor++;
            bool existed = cursor < rows.Length && Integer(Attr(rows[cursor], "r")) == number;
            var row = existed ? rows[cursor] : new XElement(ns + "row", new XAttribute("r", number));
            if (change.Size)
            {
                bool manual = sheet.RowHeights.TryGetValue(change.Index, out double height);
                double? automatic = sheet.AutomaticRowHeights?.TryGetValue(change.Index, out double measured) == true ? measured : null;
                row.SetAttributeValue("ht", manual ? height : automatic);
                row.SetAttributeValue("customHeight", manual ? 1 : null);
            }
            if (change.Visibility)
            {
                bool hidden = !visibility!.IsVisible(change.Index);
                if (!visibility.IsComplete && !hidden && Flag(row, "hidden"))
                    throw new InvalidDataException("无法确定当前筛选下的行可见性。");
                row.SetAttributeValue("hidden", hidden ? 1 : null);
                if (!hidden && Number(Attr(row, "ht"), -1) == 0)
                {
                    row.SetAttributeValue("ht", null);
                    row.SetAttributeValue("customHeight", null);
                }
            }
            if (!row.HasElements && row.Attributes().All(attribute => attribute.Name == "r"))
            {
                if (existed) row.Remove();
                continue;
            }
            if (existed) continue;
            if (cursor < rows.Length) rows[cursor].AddBeforeSelf(row); else data.Add(row);
        }
    }

    private static void PatchNativeColumns(XElement sheetXml, XElement data, Worksheet sheet,
        ImmutableArray<WorkbookAxisPatch> patches, CancellationToken token)
    {
        if (!OrderedNativeColumnRanges(sheetXml))
            throw new InvalidDataException("源工作表的列范围重叠或坐标无效。");
        var ns = sheetXml.Name.Namespace;
        var ranges = NativeWorksheetColumns(sheetXml).ToArray();
        var visibility = WorksheetColumnVisibility.For(sheet);
        int index = 0;
        foreach (var range in ranges)
        {
            token.ThrowIfCancellationRequested();
            int first = Integer(Attr(range, "min")) - 1, last = Integer(Attr(range, "max")) - 1;
            var gap = ReadGap(first);
            if (gap.Count != 0) range.AddBeforeSelf(gap);
            if (index == patches.Length || patches[index].Index > last) continue;
            var replacements = new List<XElement>();
            int next = first;
            while (index < patches.Length && patches[index].Index <= last)
            {
                token.ThrowIfCancellationRequested();
                var change = patches[index++];
                if (next < change.Index) AddRange(replacements, new XElement(range), next, change.Index - 1);
                AddRange(replacements, Apply(new XElement(range), change), change.Index, change.Index);
                next = change.Index + 1;
            }
            if (next <= last) AddRange(replacements, new XElement(range), next, last);
            range.ReplaceWith(replacements);
        }
        if (index == patches.Length) return;
        var tail = ReadGap(CellAddress.ColumnCount);
        var columns = sheetXml.Elements(ns + "cols").LastOrDefault();
        if (columns is null) data.AddBeforeSelf(new XElement(ns + "cols", tail));
        else columns.Add(tail);

        List<XElement> ReadGap(int limit)
        {
            var extra = new List<XElement>();
            while (index < patches.Length && patches[index].Index < limit)
            {
                token.ThrowIfCancellationRequested();
                var change = patches[index++];
                AddRange(extra, Apply(new XElement(ns + "col"), change), change.Index, change.Index);
            }
            return extra;
        }

        XElement Apply(XElement column, WorkbookAxisPatch change)
        {
            bool wasZero = Number(Attr(column, "width"), -1) == 0;
            if (change.Size)
            {
                bool custom = sheet.ColumnWidths.TryGetValue(change.Index, out double width);
                column.SetAttributeValue("width", custom ? width : null);
                column.SetAttributeValue("customWidth", custom ? 1 : null);
                column.SetAttributeValue("bestFit", null);
            }
            if (change.Visibility || change.Size && wasZero)
                column.SetAttributeValue("hidden", visibility.IsVisible(change.Index) ? null : 1);
            return column;
        }

        static void AddRange(List<XElement> result, XElement item, int first, int last)
        {
            if (result.Count > 0 && result[^1] is var previous && Integer(Attr(previous, "max")) == first &&
                Properties(item).SequenceEqual(Properties(previous)) && item.Nodes().SequenceEqual(previous.Nodes(), XNode.EqualityComparer))
            {
                previous.SetAttributeValue("max", last + 1);
                return;
            }
            item.SetAttributeValue("min", first + 1);
            item.SetAttributeValue("max", last + 1);
            result.Add(item);

            static IEnumerable<(XName, string)> Properties(XElement element) => element.Attributes()
                .Where(attribute => attribute.Name != "min" && attribute.Name != "max").Select(attribute => (attribute.Name, attribute.Value));
        }
    }

    private static void PatchManualVisibility(PackageReader package, string sheetPart, Worksheet sheet, WorkbookGridPatch patch,
        Dictionary<string, XElement> parts)
    {
        string? path = package.Related(sheetPart, OutlineManualVisibilityRelationship);
        var state = path is null ? new XElement(OutlineVisibility + "manualVisibility") : package.Xml(path);
        if (state.Name != OutlineVisibility + "manualVisibility")
            throw new InvalidDataException("无法安全更新源工作表的手动隐藏状态。");

        bool changed = Update("row", "r", sheet.ManuallyHiddenRows, patch.Rows);
        changed |= Update("col", "c", sheet.ManuallyHiddenColumns, patch.Columns);
        if (!changed) return;
        path ??= AttachLocalWorkbookPart(package, sheetPart, "works-visibility", OutlineManualVisibilityRelationship,
            "application/vnd.jalium.works.worksheet-visibility+xml", "rIdWorksVisibility", parts);
        parts[path] = state;

        bool Update(string tag, string position, ImmutableArray<int> manual, ImmutableArray<WorkbookAxisPatch> changes)
        {
            var touched = changes.Where(change => change.Visibility).Select(change => change.Index + 1).ToHashSet();
            if (touched.Count == 0) return false;
            var name = OutlineVisibility + tag;
            var prior = state.Elements(name).Where(element => touched.Contains(Integer(Attr(element, position)))).ToArray();
            var records = new HashSet<int>();
            bool edited = false;
            foreach (var element in prior)
            {
                int number = Integer(Attr(element, position));
                if (manual.BinarySearch(number - 1) >= 0) records.Add(number);
                else { element.Remove(); edited = true; }
            }
            foreach (int number in touched.Order())
                if (!records.Contains(number) && manual.BinarySearch(number - 1) >= 0)
                {
                    state.Add(new XElement(name, new XAttribute(position, number)));
                    edited = true;
                }
            return edited;
        }
    }

    private static void PatchNativeDrawingAnchors(PackageReader package, string sheetPart, XElement sheet,
        Worksheet before, Worksheet after, NativeGridVisibility priorVisibility, NativeGridVisibility updatedVisibility,
        WorkbookGridPatch patch, Dictionary<string, XElement> parts)
    {
        string? relation = RelationshipId(Child(sheet, "drawing"));
        string? path = relation is null ? null : package.Related(sheetPart, "drawing", relation);
        if (path is null || package.TryXml(path) is not { } drawing)
        {
            if (!patch.RebasedAnchors.IsEmpty) throw new InvalidDataException("找不到需要更新的原生绘图部件。");
            return;
        }
        var anchors = drawing.Elements().ToArray();
        var modeled = patch.RebasedAnchors.ToHashSet();
        if (modeled.Any(order => order >= anchors.Length)) throw new InvalidDataException("原生绘图锚点位置无效。");
        var (digit, defaultWidth) = NativeDrawingColumnMetrics(sheet, anchors.SelectMany(NativeAnchors).ToArray(), before, priorVisibility.Columns);
        var previousGrid = new WorksheetGridLayout(before, priorVisibility.Rows, priorVisibility.Columns, null, digit, defaultWidth);
        var currentGrid = new WorksheetGridLayout(after, updatedVisibility.Rows, updatedVisibility.Columns, null, digit, defaultWidth);
        bool changed = false;
        for (int index = 0; index < anchors.Length; index++)
        {
            package.CheckCancellation();
            var branches = NativeAnchors(anchors[index]).ToArray();
            if (branches.Length == 0 && modeled.Contains(index)) throw new InvalidDataException("找不到需要更新的原生绘图锚点。");
            foreach (var target in branches)
            {
                bool readable = TryReadChartAnchor(target, out var original) && WorkbookCharts.ValidAnchor(original);
                if (modeled.Contains(index) && !readable)
                    throw new InvalidDataException("找不到需要更新的原生绘图锚点。");
                if (!readable) continue;
                var revised = WorkbookCharts.ResizeAnchor(original, original, previousGrid, currentGrid);
                if (revised == original) continue;
                if (!WorkbookCharts.ValidAnchor(revised)) throw new InvalidDataException("更改后原生绘图超出锚点坐标范围。");
                var ns = target.Name.Namespace;
                if (original.From != revised.From) SetNativeDrawingMarker(target.Element(ns + "from")!, revised.From);
                if (original.To != revised.To && revised.To is { } to) SetNativeDrawingMarker(target.Element(ns + "to")!, to);
                changed = true;
            }
        }
        if (changed) parts[path] = drawing;
    }

    private static void SetNativeDrawingMarker(XElement target, WorksheetChartMarker marker)
    {
        var ns = target.Name.Namespace;
        target.Element(ns + "col")!.Value = marker.Cell.Column.ToString(CultureInfo.InvariantCulture);
        target.Element(ns + "row")!.Value = marker.Cell.Row.ToString(CultureInfo.InvariantCulture);
        target.Element(ns + "colOff")!.Value = marker.ColumnOffset.ToString(CultureInfo.InvariantCulture);
        target.Element(ns + "rowOff")!.Value = marker.RowOffset.ToString(CultureInfo.InvariantCulture);
    }
}
