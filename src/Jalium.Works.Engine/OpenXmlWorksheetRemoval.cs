using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void PatchWorkbookRemovals(PackageReader package, string workbookPart, XElement workbook, WorkbookDocument original,
        WorkbookWorksheetRemoval removal, WorkbookPackageLayout layout, XElement identities,
        Dictionary<string, XElement> parts, ISet<string> deleted)
    {
        var list = Child(workbook, "sheets") ?? throw new InvalidDataException("源工作簿缺少工作表列表。");
        var definitions = Items(list, "sheet").ToArray();
        if (definitions.Length != original.Sheets.Length)
            throw new InvalidDataException("源工作表列表无法匹配删除操作。");
        var sheetParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sheetRelationships = new HashSet<string>(StringComparer.Ordinal);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { workbookPart };
        for (int index = 0; index < definitions.Length; index++)
        {
            var model = original.Sheets[index];
            var node = definitions[index];
            string kind = model.IsChartSheet ? "chartsheet" : "worksheet";
            if (Attr(node, "name") != model.Name || RelationshipId(node) is not { } relationship ||
                package.Related(workbookPart, kind, relationship) is not { } path ||
                !string.Equals(path, layout.CopySources[model.Id].Root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("源工作表部件无法匹配删除操作。");
            if (!removal.Removed.Contains(model.Id)) { roots.Add(path); continue; }
            sheetParts.Add(path);
            sheetRelationships.Add(relationship);
            node.Remove();
        }

        var removedRoots = sheetParts.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var edges = package.LocalRelationships().ToArray();
        var outgoing = edges.ToLookup(edge => edge.Owner, StringComparer.OrdinalIgnoreCase);
        var incoming = edges.ToLookup(edge => edge.Target, StringComparer.OrdinalIgnoreCase);
        var cacheList = Child(workbook, "pivotCaches");
        var cacheEntries = Items(cacheList, "pivotCache").ToArray();
        bool hasSlicerCaches = package.RelationshipTypes(workbookPart).Any(type => type is "slicerCache" or "timelineCache");
        foreach (var edge in outgoing[workbookPart].Where(edge => WorksheetOfficeRelationshipName(edge.Type) == "pivotCacheDefinition"))
        {
            if (hasSlicerCaches)
            {
                roots.Add(edge.Target);
                continue;
            }
            // A cache can be registered in the workbook after its last PivotTable has already been removed.
            if (incoming[edge.Target].Any(relation => !relation.Owner.Equals(workbookPart, StringComparison.OrdinalIgnoreCase))) continue;
            var cache = package.TryXml(edge.Target);
            if (cache?.Descendants().Any(node => node.Name.LocalName is ("worksheetSource" or "rangeSet") &&
                Attr(node, "sheet") is { } name && removal.DeletesSheet(name)) == true)
                sheetParts.Add(edge.Target);
        }
        var removedParts = ExclusiveWorksheetParts(package, workbookPart, sheetParts, sheetRelationships, outgoing, incoming, roots);
        if (!removedRoots.IsSubsetOf(removedParts))
            throw new InvalidDataException("待删除的工作表仍有保留部件依赖。");

        var relationships = PackageXml(package, parts, WorksheetRelationshipsPath(workbookPart));
        foreach (var edge in outgoing[workbookPart].Where(edge => removedParts.Contains(edge.Target)))
        {
            if (WorksheetOfficeRelationshipName(edge.Type) == "pivotCacheDefinition")
                cacheEntries.Where(cache => RelationshipId(cache) == edge.Id).Remove();
            relationships.Elements(Relations + "Relationship").Where(item => Attr(item, "Id") == edge.Id).Remove();
        }
        if (cacheList is not null && !cacheList.HasElements) cacheList.Remove();
        foreach (string path in removedParts)
        {
            deleted.Add(path);
            string relation = WorksheetRelationshipsPath(path);
            if (package.ContainsPart(relation)) deleted.Add(relation);
        }
        var types = PackageXml(package, parts, "[Content_Types].xml");
        types.Elements(Types + "Override").Where(item => Attr(item, "PartName") is { } name &&
            deleted.Contains(Uri.UnescapeDataString(name.TrimStart('/')))).Remove();

        RemapRemovedWorksheetIdentities(package, identities, layout, removal);
        PatchRemovalDefinedNames(package, workbook, identities, original, removal);
        PatchRemovalWorkbookViews(workbook, removal.DestinationIndices, removal.Baseline);
        PatchRemovalFormulas(package, workbook.Name.Namespace, removal, outgoing, parts, deleted);
        if (package.Related("", "extended-properties") is { } properties && package.TryXml(properties) is { } app &&
            PatchWorkbookPartTitles(app, (category, value) => category switch
            {
                "Worksheets" or "Charts" => removal.DeletesSheet(value) ? null : value,
                "Named Ranges" => removal.Rewrite(value) == "#REF!" ? null : value,
                _ => value
            }))
            parts[properties] = app;
        parts[workbookPart] = workbook;
        RemoveSharedStringCounts(package, workbookPart, parts);
        RemoveCalculationChain(package, workbookPart, parts, deleted);
    }

    private static void RemapRemovedWorksheetIdentities(PackageReader package, XElement map, WorkbookPackageLayout layout,
        WorkbookWorksheetRemoval removal)
    {
        var entries = map.Elements(Id + "object").ToArray();
        var present = entries.Select(entry => Attr(entry, "key")).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, id) in layout.WorksheetIdentities)
            if (present.Add(key))
                map.Add(new XElement(Id + "object", new XAttribute("key", key), new XAttribute("id", id)));
        foreach (var entry in map.Elements(Id + "object").ToArray())
        {
            package.CheckCancellation();
            if (Attr(entry, "key") is not { } key) continue;
            if (WorkbookWorksheetRemoval.RemovedIdentity(key, removal.DestinationIndices)) entry.Remove();
            else if (WorkbookWorksheetTabsEdit.ReindexKey(key, removal.DestinationIndices) is { } changed && changed != key)
                entry.SetAttributeValue("key", changed);
        }
    }

    private static void PatchRemovalDefinedNames(PackageReader package, XElement workbook, XElement identities,
        WorkbookDocument original, WorkbookWorksheetRemoval removal)
    {
        var list = Child(workbook, "definedNames");
        if (list is null) return;
        identities.Elements(Id + "object").Where(item => Attr(item, "key")?.StartsWith("definedName:", StringComparison.Ordinal) == true).Remove();
        int ordinal = 0, next = 0;
        foreach (var item in Items(list, "definedName").ToArray())
        {
            package.CheckCancellation();
            int source = ordinal++;
            Guid? scope = null;
            if (Attr(item, "localSheetId") is { } local)
            {
                int index = Integer(local, -1);
                if (index < 0 || index >= removal.DestinationIndices.Length)
                    throw new InvalidDataException("原生名称的工作表作用域超出范围。");
                int target = removal.DestinationIndices[index];
                if (target < 0)
                {
                    item.Remove();
                    continue;
                }
                scope = original.Sheets[index].Id;
                if (target != index) item.SetAttributeValue("localSheetId", target);
            }
            if (!item.HasElements)
            {
                string formula = removal.Rewrite(item.Value, scope);
                if (formula != item.Value) item.Value = formula;
            }
            // Names use ordinals that include native print names and other reserved names.
            identities.Add(new XElement(Id + "object", new XAttribute("key", $"definedName:{next++}"),
                new XAttribute("id", package.Identity($"definedName:{source}"))));
        }
        if (!list.HasElements) list.Remove();
    }

    private static void PatchRemovalWorkbookViews(XElement workbook, ImmutableArray<int> indices, WorkbookDocument remaining)
    {
        foreach (var view in Items(Child(workbook, "bookViews"), "workbookView"))
            foreach (var name in new[] { "firstSheet", "activeTab" })
            {
                if (!int.TryParse(Attr(view, name), NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index >= indices.Length)
                    continue;
                int target = indices[index];
                if (target < 0 && !remaining.Sheets.IsEmpty)
                    target = indices.Skip(index + 1).FirstOrDefault(item => item >= 0, remaining.Sheets.Length - 1);
                view.SetAttributeValue(name, Math.Max(0, target));
            }
    }

    private static void PatchRemovalFormulas(PackageReader package, XNamespace spreadsheet, WorkbookWorksheetRemoval removal,
        ILookup<string, PackageLocalRelationship> outgoing, Dictionary<string, XElement> parts, ISet<string> deleted)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in removal.Baseline.Sheets)
        {
            string root = removal.Layout.CopySources[sheet.Id].Root;
            Patch(root, sheet.Id);
            foreach (var edge in outgoing[root])
            {
                var kind = WorksheetOwnedCopyPart(edge.Type);
                if (kind is WorksheetCopyPartKind.Table or WorksheetCopyPartKind.Chart or WorksheetCopyPartKind.PivotTable)
                    Patch(edge.Target, sheet.Id);
                else if (kind == WorksheetCopyPartKind.Drawing && WorksheetOfficeRelationshipName(edge.Type) == "drawing")
                {
                    Patch(edge.Target, sheet.Id);
                    foreach (var child in outgoing[edge.Target].Where(item => WorksheetOwnedCopyPart(item.Type) == WorksheetCopyPartKind.Chart))
                        Patch(child.Target, sheet.Id);
                }
            }
        }

        void Patch(string path, Guid owner)
        {
            if (deleted.Contains(path) || !visited.Add(path)) return;
            var xml = parts.GetValueOrDefault(path) ?? package.Xml(path);
            bool changed = false;
            int count = 0;
            string Rewrite(string formula) => removal.Rewrite(formula, owner);
            foreach (var node in xml.Descendants())
            {
                if ((count++ & 2047) == 0) package.CheckCancellation();
                if (node.Name == spreadsheet + "hyperlink" && RelationshipId(node) is null)
                    changed |= RewriteAttribute(node.Attribute("location"), Rewrite);
                if (node.Name == spreadsheet + "cfvo" && Attr(node, "type") == "formula")
                    changed |= RewriteAttribute(node.Attribute("val"), Rewrite);
                if (!node.HasElements && IsWorksheetRenameFormula(node.Name, spreadsheet))
                {
                    var formula = Rewrite(node.Value);
                    if (formula == node.Value) continue;
                    node.Value = formula;
                    changed = true;
                }
                if (node.Attribute("textlink") is { } link) changed |= RewriteAttribute(link, Rewrite);
            }
            if (changed) parts[path] = xml;
        }
    }
}
