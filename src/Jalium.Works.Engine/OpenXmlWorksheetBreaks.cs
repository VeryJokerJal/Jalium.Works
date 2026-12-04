using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static ImmutableArray<int> ReadWorksheetBreaks(XElement sheet, bool rows, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var groups = sheet.Elements(BreakGroup(sheet, rows)).Take(2).ToArray();
        if (groups.Length == 0) return [];
        int limit = rows ? CellAddress.RowCount : CellAddress.ColumnCount;
        var breaks = groups[0].Elements(sheet.Name.Namespace + "brk")
            .Where(IsManualBreak).Select(node => Integer(Attr(node, "id"), -1))
            .Where(index => index > 0 && index < limit).Distinct()
            .Take(WorksheetPrintSettings.MaximumManualBreaks + 1).Order().ToImmutableArray();
        if (breaks.Length > WorksheetPrintSettings.MaximumManualBreaks || !CanPatchWorksheetBreaks(sheet, rows))
            notices.Add(Loss("XLS-PRINT-BREAKS", part, "部分分页符或数据透视分页设置需要随源文件保留。"));
        return breaks.Length <= WorksheetPrintSettings.MaximumManualBreaks
            ? breaks : breaks[..WorksheetPrintSettings.MaximumManualBreaks];
    }

    private static bool CanPatchWorksheetBreaks(XElement sheet, bool rows)
    {
        var groups = sheet.Elements(BreakGroup(sheet, rows)).Take(2).ToArray();
        if (groups.Length == 0) return true;
        if (groups.Length != 1 || !HasOnlyAttributes(groups[0], "count", "manualBreakCount")) return false;
        int limit = rows ? CellAddress.RowCount : CellAddress.ColumnCount;
        int crossLimit = rows ? CellAddress.ColumnCount : CellAddress.RowCount;
        var breaks = groups[0].Elements().Take(WorksheetPrintSettings.MaximumManualBreaks + 1).ToArray();
        return breaks.Length <= WorksheetPrintSettings.MaximumManualBreaks && breaks.All(node =>
            node.Name == sheet.Name.Namespace + "brk" && !node.HasElements &&
            HasOnlyAttributes(node, "id", "min", "max", "man", "pt") && Attr(node, "pt") is (null or "0" or "false") &&
            Attr(node, "man") is (null or "0" or "1" or "false" or "true") &&
            Integer(Attr(node, "id"), -1) is int index && index > 0 && index < limit &&
            Integer(Attr(node, "min"), 0) is int first && first >= 0 && first < crossLimit &&
            Integer(Attr(node, "max"), crossLimit - 1) is int last && last >= first && last < crossLimit);
    }

    private static XName BreakGroup(XElement sheet, bool rows) => sheet.Name.Namespace + (rows ? "rowBreaks" : "colBreaks");
    private static bool IsManualBreak(XElement node) => Attr(node, "man") is "1" or "true";

    private static XElement? CreateWorksheetBreakGroup(XNamespace ns, bool rows, ImmutableArray<int> indices) =>
        indices.IsEmpty ? null : new XElement(ns + (rows ? "rowBreaks" : "colBreaks"),
            new XAttribute("count", indices.Length), new XAttribute("manualBreakCount", indices.Length),
            indices.Select(index => WriteWorksheetBreak(ns, rows, index)));

    private static XElement WriteWorksheetBreak(XNamespace ns, bool rows, int index) =>
        new(ns + "brk", new XAttribute("id", index),
            new XAttribute("max", (rows ? CellAddress.ColumnCount : CellAddress.RowCount) - 1), new XAttribute("man", 1));

    private static void PatchWorkbookPageBreaks(PackageReader package, WorkbookDocument book, WorkbookDocument previous,
        ImmutableHashSet<Guid> edited, WorkbookPackageLayout layout, Dictionary<string, XElement> parts)
    {
        var original = previous.Sheets.ToDictionary(sheet => sheet.Id);
        foreach (var sheet in book.Sheets.Where(sheet => edited.Contains(sheet.Id)))
        {
            package.CheckCancellation();
            string part = layout.Worksheets[sheet.Id].Part;
            var native = PackageXml(package, parts, part);
            var before = original[sheet.Id].PrintSettings;
            var after = sheet.PrintSettings;
            PatchAxis(rows: true, before?.ManualRowBreaks ?? [], after?.ManualRowBreaks ?? []);
            PatchAxis(rows: false, before?.ManualColumnBreaks ?? [], after?.ManualColumnBreaks ?? []);

            void PatchAxis(bool rows, ImmutableArray<int> prior, ImmutableArray<int> next)
            {
                if (prior.AsSpan().SequenceEqual(next.AsSpan())) return;
                var group = native.Element(BreakGroup(native, rows));
                if (group is null)
                {
                    if (CreateWorksheetBreakGroup(native.Name.Namespace, rows, next) is { } created)
                        InsertWorksheetStructureElement(native, created);
                    return;
                }

                var originalBreaks = group.Elements().ToArray();
                var kept = next.ToHashSet();
                group.ReplaceNodes(originalBreaks.Where(node => !IsManualBreak(node) || kept.Contains(Integer(Attr(node, "id"))))
                    .Concat(next.Where(index => !prior.Contains(index)).Select(index => WriteWorksheetBreak(native.Name.Namespace, rows, index)))
                    .OrderBy(node => Integer(Attr(node, "id"))));
                SetWorksheetBreakCounts(group);
            }
            parts[part] = native;
        }
    }

    private static bool MoveNativeWorksheetBreaks(XElement sheet, WorksheetStructureChange change)
    {
        bool rows = change.Axis == WorksheetAxis.Row;
        var group = sheet.Element(BreakGroup(sheet, rows));
        if (group is null) return false;
        bool changed = false;
        foreach (var node in group.Elements().ToArray())
        {
            int index = Integer(Attr(node, "id"));
            int? moved = change.MoveCoordinate(index);
            if (moved == index) continue;
            if (moved is > 0) node.SetAttributeValue("id", moved.Value);
            else node.Remove();
            changed = true;
        }
        if (!changed) return false;
        group.ReplaceNodes(group.Elements().OrderBy(node => Integer(Attr(node, "id"))).ToArray());
        SetWorksheetBreakCounts(group);
        return true;
    }

    private static void SetWorksheetBreakCounts(XElement group)
    {
        if (!group.HasElements)
        {
            group.Remove();
            return;
        }
        group.SetAttributeValue("count", group.Elements().Count());
        group.SetAttributeValue("manualBreakCount", group.Elements().Count(IsManualBreak));
    }
}
