using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly string[] WorksheetStructureOrder =
    [
        "sheetPr", "dimension", "sheetViews", "sheetFormatPr", "cols", "sheetData", "sheetCalcPr",
        "sheetProtection", "protectedRanges", "scenarios", "autoFilter", "sortState", "dataConsolidate", "customSheetViews",
        "mergeCells", "phoneticPr", "conditionalFormatting", "dataValidations", "hyperlinks", "printOptions", "pageMargins",
        "pageSetup", "headerFooter", "rowBreaks", "colBreaks", "customProperties", "cellWatches", "ignoredErrors",
        "drawing", "legacyDrawing", "legacyDrawingHF", "drawingHF", "picture", "oleObjects", "controls", "tableParts", "extLst"
    ];

    private static void PatchStructureRegion(PackageReader package, IReadOnlyDictionary<Guid, StructureWorksheet> sheets,
        WorkbookDocument original, WorksheetRangeTranslation move, Dictionary<string, XElement> parts, ref bool stringsDeleted)
    {
        var origin = sheets[move.SourceId];
        var destination = sheets[move.DestinationId];
        var localNames = move.SameSheet ? null : original.DefinedNames.Where(name => name.WorksheetId == move.SourceId)
            .Select(name => name.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, sheet) in sheets)
        {
            package.CheckCancellation();
            bool changed = false;
            foreach (var formula in StructureCellFormulas(sheet.Data))
            {
                package.CheckCancellation();
                if (Attr(formula, "t") == "shared") continue;
                bool moving = id == move.SourceId && move.Source.Contains(NativeAddress(formula.Parent!));
                string text = RewriteNativeRegionFormula(formula.Value, move, sheet.Model.Name,
                    moving ? move.DestinationName : sheet.Model.Name, moving ? localNames : null);
                if (text == formula.Value) continue;
                formula.Value = text;
                changed = true;
            }
            if (Child(sheet.Element, "dataValidations") is { } rules)
                changed |= RewriteRegionRuleFormulas(rules, move, sheet.Model.Name, sheet.Model.Name);
            if (changed) parts[sheet.Native.Part] = sheet.Element;
        }
        MoveStructureCells(origin, destination, move, package.Cancellation, ref stringsDeleted);
        MoveStructureMerges(origin.Element, destination.Element, move);
        MoveStructureFormatting(sheets, origin, destination, move, parts);
        parts[origin.Native.Part] = origin.Element;
        parts[destination.Native.Part] = destination.Element;
    }

    private static void MoveStructureCells(StructureWorksheet origin, StructureWorksheet destination,
        WorksheetRangeTranslation move, CancellationToken token, ref bool stringsDeleted)
    {
        var ns = origin.Data.Name.Namespace;
        var cells = new List<(CellAddress Address, XElement Cell, int Style)>();
        var columnStyles = ReadColumnStyleIndices(origin.Element);
        foreach (var row in origin.Data.Elements(ns + "row").Where(row => InRows(row, move.Source)))
        {
            token.ThrowIfCancellationRequested();
            int? rowStyle = NativeRowStyle(row);
            foreach (var cell in row.Elements(ns + "c").Where(cell => move.Source.Contains(NativeAddress(cell))).ToArray())
            {
                var address = NativeAddress(cell);
                cells.Add((move.AtDestination(address), cell, Integer(Attr(cell, "s"), rowStyle ?? columnStyles?[address.Column] ?? 0)));
                cell.Remove();
            }
            row.SetAttributeValue("spans", null);
        }

        foreach (var row in destination.Data.Elements(ns + "row").Where(row => InRows(row, move.Destination)))
        {
            token.ThrowIfCancellationRequested();
            foreach (var cell in row.Elements(ns + "c").Where(cell => move.Destination.Contains(NativeAddress(cell))).ToArray())
            {
                stringsDeleted |= Attr(cell, "t") == "s";
                cell.Remove();
            }
            row.SetAttributeValue("spans", null);
        }

        var rows = destination.Data.Elements(ns + "row").ToDictionary(row => Integer(Attr(row, "r")) - 1);
        var targetStyles = move.SameSheet ? columnStyles : ReadColumnStyleIndices(destination.Element);
        bool newRow = false;
        foreach (var (address, cell, style) in cells)
        {
            token.ThrowIfCancellationRequested();
            if (!rows.TryGetValue(address.Row, out var row))
            {
                rows.Add(address.Row, row = new XElement(ns + "row", new XAttribute("r", address.Row + 1)));
                newRow = true;
            }
            int targetStyle = NativeRowStyle(row) ?? targetStyles?[address.Column] ?? 0;
            if (cell.Attribute("s") is null && style != targetStyle) cell.SetAttributeValue("s", style);
            cell.SetAttributeValue("r", address.ToString());
            row.Add(cell);
        }
        foreach (int index in cells.Select(cell => cell.Address.Row).Distinct())
        {
            var row = rows[index];
            var records = row.Elements(ns + "c").OrderBy(cell => NativeAddress(cell).Column).ToArray();
            foreach (var cell in records) cell.Remove();
            row.AddFirst(records);
        }
        if (newRow) destination.Data.ReplaceNodes(rows.OrderBy(item => item.Key).Select(item => item.Value).ToArray());
        ExpandWorksheetDimension(destination.Element, cells.Select(cell => cell.Address));

        static bool InRows(XElement row, CellRange area) => Integer(Attr(row, "r")) - 1 >= area.Top &&
            Integer(Attr(row, "r")) - 1 <= area.Bottom;
        static int? NativeRowStyle(XElement row) => Flag(row, "customFormat") ? Integer(Attr(row, "s")) : null;
    }

    private static void MoveStructureMerges(XElement source, XElement target, WorksheetRangeTranslation move)
    {
        var origin = Child(source, "mergeCells");
        var destination = Child(target, "mergeCells");
        var retained = Items(origin, "mergeCell").Where(entry => WorksheetRangeTranslation.Contains(move.Source, ReadRange(entry))).ToArray();
        foreach (var entry in retained) entry.Remove();
        foreach (var entry in Items(destination, "mergeCell").Where(entry => move.Destination.Intersects(ReadRange(entry))).ToArray())
            entry.Remove();
        if (retained.Length > 0)
        {
            if (destination is null)
            {
                destination = new XElement(target.Name.Namespace + "mergeCells");
                InsertWorksheetStructureElement(target, destination);
            }
            foreach (var entry in retained)
            {
                entry.SetAttributeValue("ref", move.AtDestination(ReadRange(entry)).ToString());
                destination.Add(entry);
            }
        }
        UpdateCount(origin);
        if (!ReferenceEquals(origin, destination)) UpdateCount(destination);

        static CellRange ReadRange(XElement item) => TryTableRange(Attr(item, "ref"), out var range) ? range :
            throw new InvalidDataException("源合并区域无效。");
        static void UpdateCount(XElement? group)
        {
            if (group is null) return;
            if (!group.HasElements) group.Remove();
            else if (group.Attribute("count") is not null) group.SetAttributeValue("count", group.Elements().Count());
        }
    }

    private static void MoveStructureFormatting(IReadOnlyDictionary<Guid, StructureWorksheet> sheets,
        StructureWorksheet origin, StructureWorksheet destination, WorksheetRangeTranslation move, Dictionary<string, XElement> parts)
    {
        var tag = origin.Element.Name.Namespace + "conditionalFormatting";
        var incoming = new List<XElement>();
        foreach (var group in origin.Element.Elements(tag))
        {
            var areas = Areas(group);
            var hits = areas.Select(area => CopyWorksheetConditionalFormats.Intersection(area, move.Source)).OfType<CellRange>().ToArray();
            if (hits.Length == 0) continue;
            var copy = new XElement(group);
            copy.SetAttributeValue("sqref", AreaText(hits.Select(move.AtDestination)));
            RewriteRegionRuleFormulas(copy, move, move.SourceName, move.DestinationName,
                hits[0].Top - areas[0].Top, hits[0].Left - areas[0].Left);
            incoming.Add(copy);
        }
        foreach (var (id, sheet) in sheets)
        {
            bool changed = false;
            foreach (var group in sheet.Element.Elements(tag).ToArray())
            {
                var old = Areas(group);
                IEnumerable<CellRange> clips = old;
                if (id == move.SourceId) clips = clips.SelectMany(area => CopyWorksheetConditionalFormats.Except(area, move.Source));
                if (id == move.DestinationId) clips = clips.SelectMany(area => CopyWorksheetConditionalFormats.Except(area, move.Destination));
                var revised = clips.ToArray();
                if (revised.Length == 0)
                {
                    group.Remove();
                    changed = true;
                    continue;
                }
                if (!revised.SequenceEqual(old))
                {
                    group.SetAttributeValue("sqref", AreaText(revised));
                    changed = true;
                }
                changed |= RewriteRegionRuleFormulas(group, move, sheet.Model.Name, sheet.Model.Name,
                    revised[0].Top - old[0].Top, revised[0].Left - old[0].Left);
            }
            if (changed) parts[sheet.Native.Part] = sheet.Element;
        }
        if (incoming.Count == 0) return;
        var rules = incoming.SelectMany(group => group.Elements(tag.Namespace + "cfRule"))
            .OrderBy(rule => Integer(Attr(rule, "priority")))
            .Concat(destination.Element.Elements(tag).Elements(tag.Namespace + "cfRule").OrderBy(rule => Integer(Attr(rule, "priority"))));
        int priority = 0;
        foreach (var rule in rules) rule.SetAttributeValue("priority", ++priority);
        foreach (var group in incoming) InsertWorksheetStructureElement(destination.Element, group);

        static IReadOnlyList<CellRange> Areas(XElement group) => TryReadStructureAreas(Attr(group, "sqref"), out var ranges) ? ranges :
            throw new InvalidDataException("源条件格式区域无效。");
        static string AreaText(IEnumerable<CellRange> areas) => string.Join(' ', areas.Select(area => area.ToString()));
    }

    private static bool RewriteRegionRuleFormulas(XElement group, WorksheetRangeTranslation move, string before, string after,
        int rows = 0, int columns = 0)
    {
        bool changed = false;
        foreach (var formula in CoordinateRuleFormulas(group))
        {
            var attribute = formula.Name.LocalName == "cfvo" ? formula.Attribute("val") : null;
            string old = attribute?.Value ?? formula.Value;
            bool relativeAnchor = Attr(formula.Parent, "type") == "expression";
            string text = RewriteNativeRegionFormula(old, move, before, after,
                rows: relativeAnchor ? rows : 0, columns: relativeAnchor ? columns : 0);
            if (text == old) continue;
            if (attribute is null) formula.Value = text;
            else attribute.Value = text;
            changed = true;
        }
        return changed;
    }

    private static string RewriteNativeRegionFormula(string text, WorksheetRangeTranslation move, string? before, string? after,
        IReadOnlySet<string>? localNames = null, int rows = 0, int columns = 0)
    {
        bool hasEquals = text.StartsWith('=');
        string formula = hasEquals ? text : "=" + text;
        if (rows != 0 || columns != 0) formula = WorkbookReferences.Relocate(formula, rows, columns);
        string revised = WorkbookReferences.RewriteMove(formula, move, before, after, localNames);
        return hasEquals ? revised : revised[1..];
    }

    private static void InsertWorksheetStructureElement(XElement sheet, XElement child)
    {
        int ordinal = Array.IndexOf(WorksheetStructureOrder, child.Name.LocalName);
        var next = sheet.Elements().FirstOrDefault(element => Array.IndexOf(WorksheetStructureOrder, element.Name.LocalName) >= ordinal);
        if (next is null) sheet.Add(child);
        else next.AddBeforeSelf(child);
    }
}
