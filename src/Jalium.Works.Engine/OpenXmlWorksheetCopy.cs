using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed class NativeWorksheetCopyWriter(PackageReader package, string workbookPart, XElement workbook,
        WorkbookDocument document, XElement identities, Dictionary<string, XElement> parts, Dictionary<string, string> binaryCopies)
    {
        private readonly XNamespace _spreadsheet = workbook.Name.Namespace;
        private HashSet<uint>? _tableIds;
        private Dictionary<string, uint>? _cacheIds;

        internal void Write(WorkbookWorksheetCopySave copy, Worksheet model, ImmutableArray<WorkbookWindowView> windows)
        {
            var tableNames = copy.Copy.NamesOf(WorksheetCopyNameKind.Table);
            var pivotNames = copy.Copy.NamesOf(WorksheetCopyNameKind.PivotTable);
            var definitions = Child(workbook, "sheets")!.Elements(_spreadsheet + "sheet").ToArray();
            string sourceName = Attr(definitions[copy.SourceIndex], "name") ?? throw new InvalidDataException("源工作表缺少名称。");
            var contentTypes = PackageXml(package, parts, "[Content_Types].xml");
            foreach (var part in copy.Source.Parts.Where(part => part.Kind == WorksheetCopyPartKind.PivotCache))
                AttachPivotCache(copy.Parts[part.Path]);
            var guidMap = CopiedNativeGuids(copy.Copy);

            foreach (var raw in copy.Source.Parts)
            {
                package.CheckCancellation();
                string target = copy.Parts[raw.Path];
                if (package.ContainsPart(target) || parts.ContainsKey(target) || binaryCopies.ContainsKey(target))
                    throw new InvalidDataException("工作表副本的部件已存在。");
                if (raw.Path != copy.Source.Root)
                    contentTypes.Add(new XElement(Types + "Override",
                        new XAttribute("PartName", "/" + target), new XAttribute("ContentType", raw.ContentType)));

                if (raw.Kind == WorksheetCopyPartKind.Binary)
                {
                    binaryCopies.Add(target, binaryCopies.GetValueOrDefault(raw.Path, raw.Path));
                    continue;
                }
                var node = new XElement(parts.GetValueOrDefault(raw.Path) ?? package.Xml(raw.Path));
                RewriteCopiedWorksheetPart(node, copy, sourceName, tableNames, pivotNames, guidMap);
                switch (raw.Kind)
                {
                    case WorksheetCopyPartKind.Worksheet:
                    case WorksheetCopyPartKind.ChartSheet:
                        UpdateCopiedWorksheetViews(node, copy.SourceTabColor, model, windows);
                        break;
                    case WorksheetCopyPartKind.Table:
                        if (Attr(node, "displayName") is not { } oldTable || !tableNames.TryGetValue(oldTable, out var newTable))
                            throw new InvalidDataException("源表格名称无法与工作表副本对应。");
                        _tableIds ??= package.PartNames.Where(path => package.ContentTypeOf(path) == SheetMime + "table+xml")
                            .Select(path => ReadUnsignedId(package.Xml(path), "id")).ToHashSet();
                        node.SetAttributeValue("id", ReserveId(_tableIds, 1));
                        node.SetAttributeValue("name", newTable);
                        node.SetAttributeValue("displayName", newTable);
                        break;
                    case WorksheetCopyPartKind.PivotTable:
                        if (Attr(node, "name") is not { } oldPivot || !pivotNames.TryGetValue(oldPivot, out var newPivot) ||
                            raw.Relationships.FirstOrDefault(edge => WorksheetOfficeRelationshipName(edge.Type) == "pivotCacheDefinition") is not { } cache ||
                            !copy.Parts.TryGetValue(cache.Target, out var cachePart) || _cacheIds?.GetValueOrDefault(cachePart) is not { } cacheId)
                            throw new InvalidDataException("源数据透视表及其缓存无法与工作表副本对应。");
                        node.SetAttributeValue("name", newPivot);
                        node.SetAttributeValue("cacheId", cacheId);
                        break;
                }
                parts.Add(target, node);
                CopyRelationships(raw, target, copy.Parts);
            }

            foreach (var (key, id) in copy.Identities)
                identities.Add(new XElement(Id + "object", new XAttribute("key", key), new XAttribute("id", id)));
            WriteDefinedNames(copy);
        }

        private void AttachPivotCache(string part)
        {
            var list = Child(workbook, "pivotCaches");
            if (list is null)
                throw new InvalidDataException("源工作簿缺少数据透视缓存清单。");
            _cacheIds ??= new(StringComparer.OrdinalIgnoreCase);
            var ids = list.Elements(_spreadsheet + "pivotCache").Select(item => ReadUnsignedId(item, "cacheId")).ToHashSet();
            uint id = ReserveId(ids, 0);
            _cacheIds.Add(part, id);
            string office = _spreadsheet == S ? OfficeRelationship : StrictRelationship;
            string edge = AddLocalPartRelationship(package, workbookPart, AbsoluteWorksheetPartTarget(part),
                office + "pivotCacheDefinition", "rIdWorksPivotCache", parts);
            list.Add(new XElement(_spreadsheet + "pivotCache", new XAttribute("cacheId", id),
                new XAttribute(XNamespace.Get(office.TrimEnd('/')) + "id", edge)));
        }

        private void CopyRelationships(WorksheetCopyPart raw, string path, IReadOnlyDictionary<string, string> mapped)
        {
            if (raw.Relationships.IsEmpty) return;
            string sourceRelations = WorksheetRelationshipsPath(raw.Path);
            var relations = new XElement(parts.GetValueOrDefault(sourceRelations) ?? package.Xml(sourceRelations));
            var byId = raw.Relationships.ToDictionary(edge => edge.Id, StringComparer.Ordinal);
            foreach (var node in relations.Elements(Relations + "Relationship"))
                if (Attr(node, "Id") is { } id && byId.TryGetValue(id, out var edge) && !edge.External)
                    node.SetAttributeValue("Target", AbsoluteWorksheetPartTarget(mapped.GetValueOrDefault(edge.Target, edge.Target)));
            parts.Add(WorksheetRelationshipsPath(path), relations);
        }

        private void WriteDefinedNames(WorkbookWorksheetCopySave copy)
        {
            var list = Child(workbook, "definedNames");
            var local = Items(list, "definedName")
                .Where(item => Integer(Attr(item, "localSheetId"), -1) == copy.SourceIndex).ToArray();
            if (list is null && copy.Definitions.IsEmpty) return;
            if (list is null)
            {
                list = new XElement(_spreadsheet + "definedNames");
                (Child(workbook, "externalReferences") ?? Child(workbook, "sheets")!).AddAfterSelf(list);
            }
            var expected = copy.Definitions.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int index = Items(list, "definedName").Count();
            foreach (var name in local)
            {
                var clone = new XElement(name);
                clone.SetAttributeValue("localSheetId", copy.Index);
                if (Attr(clone, "name") is { } label && expected.TryGetValue(label, out var model) && written.Add(label))
                {
                    clone.Value = NativeDefinedNameFormula(model);
                    WriteNameIdentity(index, model);
                }
                else if (!clone.HasElements) clone.Value = copy.Rewrite(clone.Value);
                list.Add(clone);
                index++;
            }
            foreach (var name in copy.Definitions.Where(item => !written.Contains(item.Name)))
            {
                list.Add(new XElement(_spreadsheet + "definedName", new XAttribute("name", name.Name),
                    new XAttribute("localSheetId", copy.Index), name.Hidden ? new XAttribute("hidden", 1) : null,
                    name.Comment is { } comment ? new XAttribute("comment", comment) : null, NativeDefinedNameFormula(name)));
                WriteNameIdentity(index++, name);
            }

            void WriteNameIdentity(int ordinal, WorkbookDefinedName name) => identities.Add(new XElement(Id + "object",
                new XAttribute("key", FormattableString.Invariant($"definedName:{ordinal}")), new XAttribute("id", name.Id)));
        }

        private string NativeDefinedNameFormula(WorkbookDefinedName name) =>
            WorkbookReferences.FutureFunctions(WorkbookCalculation.CanonicalExternalSlots(document, name.Formula)[1..], toOpenXml: true);

        private void RewriteCopiedWorksheetPart(XElement xml, WorkbookWorksheetCopySave copy, string sourceName,
            IReadOnlyDictionary<string, string> tables, IReadOnlyDictionary<string, string> pivots, IReadOnlyDictionary<Guid, Guid> ids)
        {
            int visited = 0;
            foreach (var node in xml.DescendantsAndSelf())
            {
                if ((visited++ & 2047) == 0) package.CheckCancellation();
                string local = node.Name.LocalName;
                if (!node.HasElements && (IsWorksheetRenameFormula(node.Name, _spreadsheet) ||
                    local is "FmlaLink" or "FmlaRange" or "FmlaTxbx"))
                    node.Value = copy.Rewrite(node.Value);
                if (node.Name == _spreadsheet + "hyperlink" && RelationshipId(node) is null)
                    RewriteAttribute(node.Attribute("location"), copy.Rewrite);
                if (node.Name == _spreadsheet + "cfvo" && Attr(node, "type") == "formula")
                    RewriteAttribute(node.Attribute("val"), copy.Rewrite);
                if (node.Name.Namespace == _spreadsheet && local is ("worksheetSource" or "rangeSet"))
                {
                    RewriteAttribute(node.Attribute("sheet"), value => value.Equals(sourceName, StringComparison.OrdinalIgnoreCase)
                        ? copy.Baseline.Name : value);
                    RewriteAttribute(node.Attribute("name"), value => tables.GetValueOrDefault(value) ?? copy.Rewrite(value));
                }
                if (local == "name" && node.Parent?.Name.LocalName == "pivotSource")
                {
                    string reference = node.Value;
                    int separator = reference.LastIndexOf('!');
                    int start = reference.LastIndexOf(']') + 1;
                    if (separator >= start && reference[start..separator].Trim('\'').Replace("''", "'", StringComparison.Ordinal)
                        .Equals(sourceName, StringComparison.OrdinalIgnoreCase) && pivots.TryGetValue(reference[(separator + 1)..], out var name))
                        node.Value = reference[..start] + copy.Baseline.Name + "!" + name;
                }
                if (local == "author" && node.Value.StartsWith("tc=", StringComparison.Ordinal) &&
                    Guid.TryParse(node.Value.AsSpan(3), out var thread) && ids.TryGetValue(thread, out var copiedThread))
                    node.Value = "tc=" + ThreadGuid(copiedThread);
                foreach (var attr in node.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                {
                    string name = attr.Name.LocalName;
                    if (name is "textlink" or "fmla") RewriteAttribute(attr, copy.Rewrite);
                    else if ((name is "uid" or "guid" or "parentId" or "mentionId" || name == "id" && local is ("threadedComment" or "mention" or "creationId")) &&
                        Guid.TryParse(attr.Value, out var previous) && previous != Guid.Empty)
                        attr.Value = ThreadGuid(ids.GetValueOrDefault(previous, copy.Copy.CopyIdentity("native", previous)));
                }
            }
        }

        private static Dictionary<Guid, Guid> CopiedNativeGuids(WorkbookWorksheetCopy copy)
        {
            var result = new Dictionary<Guid, Guid>();
            foreach (var (address, note) in copy.Source.Notes)
                result[note.Id] = copy.Copy.Notes[address].Id;
            foreach (var thread in copy.Source.CommentThreads.Values)
                foreach (var message in thread.Replies.Prepend(thread.Root))
                {
                    result[message.Id] = copy.CopyIdentity("comment", message.Id);
                    foreach (var mention in message.Mentions)
                        result[mention.Id] = copy.CopyIdentity("mention", mention.Id);
                }
            foreach (var group in copy.Source.SparklineGroups)
                result[group.Id] = copy.CopyIdentity("sparkline", group.Id);
            return result;
        }
    }

    private static void UpdateCopiedWorksheetViews(XElement worksheet, string? sourceTabColor, Worksheet model,
        ImmutableArray<WorkbookWindowView> windows)
    {
        var ns = worksheet.Name.Namespace;
        var sheetPr = Child(worksheet, "sheetPr");
        sheetPr?.Attribute("codeName")?.Remove();
        if (sourceTabColor != model.TabColor)
        {
            if (sheetPr is null)
            {
                sheetPr = new XElement(ns + "sheetPr");
                worksheet.AddFirst(sheetPr);
            }
            sheetPr.Elements(ns + "tabColor").Remove();
            if (WriteWorksheetTabColor(ns, model.TabColor) is { } color) sheetPr.AddFirst(color);
        }

        var views = Child(worksheet, "sheetViews");
        if (views is null)
        {
            views = new XElement(ns + "sheetViews");
            if ((Child(worksheet, "dimension") ?? sheetPr) is { } after) after.AddAfterSelf(views);
            else worksheet.AddFirst(views);
        }
        var byIndex = Items(views, "sheetView").ToLookup(item => Integer(Attr(item, "workbookViewId")));
        var updated = windows.Select((window, index) =>
        {
            var existing = byIndex[index].FirstOrDefault();
            var view = existing is null ? new XElement(ns + "sheetView") : new XElement(existing);
            if (!model.IsChartSheet) view.SetAttributeValue("rightToLeft", model.RightToLeft ? "1" : null);
            WriteWindowSheetView(view, model, window, index, writeLayout: true);
            return view;
        }).ToArray();
        views.Elements(ns + "sheetView").Remove();
        views.AddFirst(updated);
    }

    private static uint ReadUnsignedId(XElement node, string name) =>
        uint.TryParse(Attr(node, name), NumberStyles.None, CultureInfo.InvariantCulture, out uint id) ? id :
            throw new InvalidDataException("源文件包含无效的对象编号。");

    private static uint ReserveId(ISet<uint> taken, uint candidate)
    {
        while (!taken.Add(candidate)) candidate++;
        return candidate;
    }

    private static string WorksheetRelationshipsPath(string owner) =>
        WorkbookWorksheetAppend.PartDirectory(owner) + "_rels/" + WorkbookWorksheetAppend.PartName(owner) + ".rels";

    private static string AbsoluteWorksheetPartTarget(string part) => "/" + string.Join('/', part.Split('/').Select(Uri.EscapeDataString));
}
