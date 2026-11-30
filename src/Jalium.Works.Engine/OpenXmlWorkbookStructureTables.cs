using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void PatchStructureTables(PackageReader package, WorkbookDocument original, WorkbookDocument current,
        WorkbookPackageLayout source, Dictionary<string, XElement> parts, string identities)
    {
        if (original.Sheets.All(sheet => sheet.Tables.IsEmpty)) return;
        var previous = original.Sheets.SelectMany(sheet => sheet.Tables.Select(table =>
            (table.Id, Owner: sheet.Id, Table: table, Path: source.Worksheets[sheet.Id].Structure.Tables[table.Id])))
            .ToDictionary(item => item.Id);
        var owners = current.Sheets.SelectMany(sheet => sheet.Tables.Select(table => (table.Id, Sheet: sheet.Id)))
            .ToDictionary(item => item.Id, item => item.Sheet);
        var transferred = new Dictionary<Guid, (XElement Entry, XElement Relationship, string Part)>();
        foreach (var table in previous.Values.Where(item => owners[item.Id] != item.Owner))
        {
            package.CheckCancellation();
            var part = source.Worksheets[table.Owner].Part;
            var worksheet = PackageXml(package, parts, part);
            var group = Child(worksheet, "tableParts")!;
            var entry = Items(group, "tablePart").Single(node =>
                package.Related(part, "table", RelationshipId(node)) == table.Path);
            var relationships = PackageXml(package, parts, WorksheetRelationshipPart(part));
            var relationship = relationships.Elements(Relations + "Relationship").Single(edge => Attr(edge, "Id") == RelationshipId(entry));
            transferred.Add(table.Id, (entry, relationship, table.Path));
            entry.Remove();
            relationship.Remove();
        }

        for (int index = 0; index < current.Sheets.Length; index++)
        {
            package.CheckCancellation();
            var sheet = current.Sheets[index];
            var before = original.Sheets[index];
            var native = source.Worksheets[sheet.Id];
            if (!before.Tables.Select(table => table.Id).SequenceEqual(sheet.Tables.Select(table => table.Id)))
                PatchTableMembership(package, parts, identities, native.Part, index, sheet, transferred);
            foreach (var table in sheet.Tables)
            {
                var old = previous[table.Id];
                if (old.Table == table) continue;
                var node = parts.GetValueOrDefault(old.Path) ?? package.Xml(old.Path);
                if (PatchTableCoordinates(node, old.Table, table)) parts[old.Path] = node;
            }
        }
    }

    private static void PatchTableMembership(PackageReader package, Dictionary<string, XElement> parts, string identities,
        string path, int index, Worksheet after, IReadOnlyDictionary<Guid, (XElement Entry, XElement Relationship, string Part)> transferred)
    {
        var worksheet = PackageXml(package, parts, path);
        var group = Child(worksheet, "tableParts");
        if (after.Tables.IsEmpty) group?.Remove();
        else
        {
            if (group is null)
            {
                group = new XElement(worksheet.Name.Namespace + "tableParts");
                InsertWorksheetStructureElement(worksheet, group);
            }
            string relationshipPart = WorksheetRelationshipPart(path);
            var relationships = parts.GetValueOrDefault(relationshipPart) ?? package.TryXml(relationshipPart) ?? new XElement(Relations + "Relationships");
            var ids = relationships.Elements().Select(edge => Attr(edge, "Id")).ToHashSet(StringComparer.Ordinal);
            foreach (var table in after.Tables)
            {
                if (!transferred.TryGetValue(table.Id, out var moved)) continue;
                var entry = moved.Entry;
                var relation = moved.Relationship;
                string relationshipId = Attr(relation, "Id")!;
                if (!ids.Add(relationshipId))
                {
                    int id = 0;
                    do { relationshipId = $"rIdWorksTable{++id}"; } while (!ids.Add(relationshipId));
                }
                relation.SetAttributeValue("Id", relationshipId);
                relation.SetAttributeValue("Target", RelativeTableRelationship(path, moved.Part));
                entry.Attributes().Single(attribute => attribute.Name.LocalName == "id").Value = relationshipId;
                group.Add(entry);
                relationships.Add(relation);
                parts[relationshipPart] = relationships;
            }
            if (group.Attribute("count") is not null) group.SetAttributeValue("count", after.Tables.Length);
        }

        var map = PackageXml(package, parts, identities);
        string prefix = $"sheet:{index}:table:";
        map.Elements(Id + "object").Where(entry => Attr(entry, "key")?.StartsWith(prefix, StringComparison.Ordinal) == true).Remove();
        for (int order = 0; order < after.Tables.Length; order++)
            map.Add(new XElement(Id + "object", new XAttribute("key", TableIdentity(index, order)), new XAttribute("id", after.Tables[order].Id)));
    }

    private static string WorksheetRelationshipPart(string part)
    {
        int slash = part.LastIndexOf('/') + 1;
        return part[..slash] + "_rels/" + part[slash..] + ".rels";
    }

    private static string RelativeTableRelationship(string from, string to)
    {
        static string UrlPath(string part) => string.Join('/', part.Split('/').Select(Uri.EscapeDataString));
        var root = new Uri("https://package.invalid/");
        return new Uri(root, UrlPath(from)).MakeRelativeUri(new Uri(root, UrlPath(to))).ToString();
    }

    private static bool PatchTableCoordinates(XElement node, WorkbookTable before, WorkbookTable after, bool sameColumnPositions = false)
    {
        bool edited = UpdateTableReference(node, after.Range);
        var columns = Child(node, "tableColumns")!;
        var raw = Items(columns, "tableColumn").ToArray();
        var positions = after.Columns.Select((column, index) => (column.Title, index))
            .ToDictionary(item => item.Title, item => item.index, StringComparer.Ordinal);
        var indices = before.Columns.Select((column, index) => (column.Title, Index: sameColumnPositions ? index : positions[column.Title]))
            .ToDictionary(item => item.Title, item => item.Index, StringComparer.Ordinal);
        var order = raw.OrderBy(column => indices[Attr(column, "name")!]).ToArray();
        if (!raw.SequenceEqual(order))
        {
            columns.ReplaceNodes(order);
            edited = true;
        }
        for (int index = 0; index < raw.Length; index++)
        {
            var old = before.Columns[index];
            var current = after.Columns[indices[old.Title]];
            edited |= PatchFormula(raw[index], "calculatedColumnFormula", old.CalculatedFormula, current.CalculatedFormula);
            edited |= PatchFormula(raw[index], "totalsRowFormula", old.TotalsFormula, current.TotalsFormula);
        }

        var filter = Child(node, "autoFilter");
        if (filter is not null)
        {
            edited |= UpdateTableReference(filter, after.FilterRange);
            foreach (var criterion in Items(filter, "filterColumn"))
            {
                int old = Integer(Attr(criterion, "colId"));
                int next = indices[before.Columns[old].Title];
                if (next == old) continue;
                criterion.SetAttributeValue("colId", next);
                edited = true;
            }
        }
        if ((Child(node, "sortState") ?? Child(filter, "sortState")) is { } sort && before.SortState != after.SortState)
        {
            if (after.SortState is not { } state)
            {
                sort.Remove();
                return true;
            }
            edited |= UpdateTableReference(sort, state.Range);
            foreach (var field in Items(sort, "sortCondition"))
            {
                TryTableRange(Attr(field, "ref"), out var old);
                int column = after.Range.Left + indices[before.Columns[old.Left - before.Range.Left].Title];
                edited |= UpdateTableReference(field, new CellRange(new(state.Range.Top, column), new(state.Range.Bottom, column)));
            }
        }
        return edited;

        static bool PatchFormula(XElement column, string tag, string? previous, string? current)
        {
            if (previous == current) return false;
            var formula = Child(column, tag);
            if (current is null) formula?.Remove();
            else
            {
                var text = WorkbookReferences.FutureFunctions(current[1..], toOpenXml: true);
                if (formula is not null) formula.Value = text;
                else if (tag == "calculatedColumnFormula") column.AddFirst(new XElement(column.Name.Namespace + tag, text));
                else column.Add(new XElement(column.Name.Namespace + tag, text));
            }
            return true;
        }
    }

    private static bool UpdateTableReference(XElement item, CellRange range)
    {
        if (TryTableRange(Attr(item, "ref"), out var previous) && previous == range) return false;
        item.SetAttributeValue("ref", range.ToString());
        return true;
    }

    private static void PatchStructureTableVisibility(PackageReader package, WorkbookDocument original, WorkbookDocument current,
        WorkbookStructureSave edit, WorkbookPackageLayout source, Dictionary<string, XElement> parts)
    {
        WorkbookCalculation? calculation = null;
        foreach (var sheet in current.Sheets)
        {
            if (!edit.Operations.Any(operation => operation switch
            {
                WorkbookAxisEdit axis => axis.Sheet == sheet.Id,
                WorkbookRegionEdit region => region.Map.SourceId == sheet.Id || region.Map.DestinationId == sheet.Id,
                _ => false
            })) continue;
            var before = original.Sheets.First(item => item.Id == sheet.Id);
            var oldTableBands = before.Tables.Where(table => !table.FilterColumns.IsEmpty).Select(table => table.FilterRange)
                .ToArray();
            var visibleTableBands = sheet.Tables.Where(table => !table.FilterColumns.IsEmpty).Select(table => table.FilterRange)
                .ToArray();
            if (oldTableBands.Length == 0 && visibleTableBands.Length == 0) continue;
            var axes = edit.Operations.OfType<WorkbookAxisEdit>().Where(axis => axis.Sheet == sheet.Id && axis.Change.Axis == WorksheetAxis.Row);
            IEnumerable<CellRange> movedBands = oldTableBands;
            foreach (var axis in axes) movedBands = movedBands.SelectMany(axis.Change.MoveAreas).ToArray();
            PatchTableRowVisibility(package, source.Worksheets[sheet.Id].Part, parts, movedBands.Concat(visibleTableBands),
                (calculation ??= new WorkbookCalculation(current)).GetRowVisibility(sheet.Id));
        }
    }

    private static void PatchTableRowVisibility(PackageReader package, string path, Dictionary<string, XElement> parts,
        IEnumerable<CellRange> bands, WorksheetRowVisibility visible)
    {
        if (!visible.IsComplete) throw new InvalidDataException("无法取得完整的表格筛选结果。");
        var touchedRows = bands.SelectMany(band => Enumerable.Range(band.Top, band.Bottom - band.Top + 1)).ToHashSet();
        if (touchedRows.Count == 0) return;
        var element = parts.GetValueOrDefault(path) ?? package.Xml(path);
        var data = Child(element, "sheetData")!;
        var ns = data.Name.Namespace;
        var rows = data.Elements(ns + "row").ToDictionary(row => Integer(Attr(row, "r")) - 1);
        bool changed = false, inserted = false;
        foreach (int index in touchedRows)
        {
            package.CheckCancellation();
            bool hidden = !visible.IsVisible(index);
            if (!rows.TryGetValue(index, out var row))
            {
                if (!hidden) continue;
                rows.Add(index, row = new XElement(ns + "row", new XAttribute("r", index + 1)));
                inserted = true;
            }
            if (Flag(row, "hidden") == hidden) continue;
            row.SetAttributeValue("hidden", hidden ? 1 : null);
            changed = true;
        }
        if (inserted) data.ReplaceNodes(rows.OrderBy(item => item.Key).Select(item => item.Value).ToArray());
        if (changed) parts[path] = element;
    }
}
