using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void PatchWorkbookDefinedNameRenames(PackageReader package, string workbookPart, XElement workbook,
        WorkbookDocument document, WorkbookDefinedNamePackageEdit names, WorkbookPackageLayout source, Dictionary<string, XElement> parts)
    {
        XNamespace spreadsheet = workbook.Name.Namespace;
        var sheetScopes = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in names.Baseline.Sheets)
        {
            string? path = source.Worksheets.GetValueOrDefault(sheet.Id)?.Part ?? source.CopySources.GetValueOrDefault(sheet.Id)?.Root;
            if (path is not null && !sheetScopes.TryAdd(path, sheet.Id))
                throw new InvalidDataException("源工作表作用域无法唯一匹配。");
        }

        var sheets = Items(Child(workbook, "sheets"), "sheet").ToArray();
        var scopes = new Guid?[sheets.Length];
        for (int index = 0; index < sheets.Length; index++)
        {
            if (RelationshipId(sheets[index]) is not { } id) continue;
            string? path = package.Related(workbookPart, "chartsheet", id) ?? package.Related(workbookPart, "worksheet", id);
            if (path is not null && sheetScopes.TryGetValue(path, out var scope)) scopes[index] = scope;
        }

        var native = workbook.Element(spreadsheet + "definedNames")?.Elements(spreadsheet + "definedName").ToArray() ?? [];
        var keys = new Dictionary<XElement, (Guid? Scope, string Name)>();
        foreach (var node in native)
        {
            if (node.Attribute("name")?.Value is not { } name) continue;
            Guid? scope = null;
            if (node.Attribute("localSheetId")?.Value is { } local &&
                (!int.TryParse(local, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                 index < 0 || index >= scopes.Length || (scope = scopes[index]) is null))
                continue;
            keys.Add(node, WorkbookNames.Key(scope, name));
        }

        var byName = keys.ToLookup(item => item.Value, item => item.Key);
        var revised = names.After.ToDictionary(definition => definition.Id);
        var changes = new Dictionary<XElement, (WorkbookDefinedName Before, WorkbookDefinedName After)>();
        foreach (var previous in names.Before)
        {
            var next = revised[previous.Id];
            if (next == previous) continue;
            var matches = byName[WorkbookNames.Key(previous.WorksheetId, previous.Name)].Take(2).ToArray();
            if (matches is not [var node] || node.HasElements)
                throw new InvalidDataException($"无法唯一匹配源名称「{previous.Name}」。");
            changes.Add(node, (previous, next));
        }

        foreach (var (node, change) in changes)
        {
            var target = WorkbookNames.Key(change.After.WorksheetId, change.After.Name);
            if (byName[target].Any(other => other != node &&
                (!changes.TryGetValue(other, out var otherChange) ||
                 WorkbookNames.Key(otherChange.After.WorksheetId, otherChange.After.Name) == target)))
                throw new InvalidDataException($"源工作簿已存在同一作用域的名称「{change.After.Name}」。");
        }

        foreach (var (node, key) in keys)
        {
            package.CheckCancellation();
            if (node.HasElements) continue;
            string formula = names.Rewrite(node.Value, key.Scope, workbookNamesOnly: key.Scope is null);
            if (changes.TryGetValue(node, out var change))
            {
                var (previous, next) = change;
                if (previous.Name != next.Name) node.SetAttributeValue("name", next.Name);
                if (previous.Hidden != next.Hidden) node.SetAttributeValue("hidden", next.Hidden ? "1" : null);
                if (previous.Comment != next.Comment) node.SetAttributeValue("comment", next.Comment);
                if (next.Formula != names.Rewrite(previous.Formula, key.Scope, workbookNamesOnly: key.Scope is null))
                    formula = WorkbookReferences.FutureFunctions(
                        WorkbookCalculation.CanonicalExternalSlots(document, next.Formula)[1..], toOpenXml: true);
            }
            if (formula != node.Value) node.Value = formula;
        }
        parts[workbookPart] = workbook;

        var owners = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, scope) in sheetScopes)
        {
            package.CheckCancellation();
            if (!package.ContainsPart(path)) continue;
            AddPart(path, scope);
            foreach (var table in package.RelatedParts(path, "table")) AddPart(table, scope);
            AddCharts(path, scope);
            foreach (var drawing in package.RelatedParts(path, "drawing")) AddCharts(drawing, scope);
        }

        foreach (var (path, partScopes) in owners)
        {
            var part = parts.GetValueOrDefault(path) ?? package.Xml(path);
            Guid scope = partScopes.First();
            bool changed = false;
            int inspected = 0;
            foreach (var node in part.Descendants())
            {
                if ((inspected++ & 2047) == 0) package.CheckCancellation();
                string local = node.Name.LocalName;
                if (node.Name.Namespace == spreadsheet && local == "hyperlink" && RelationshipId(node) is null)
                    changed |= RewriteAttribute(node.Attribute("location"), Rewrite);
                if (node.Name.Namespace == spreadsheet && local == "cfvo" && Attr(node, "type") == "formula")
                    changed |= RewriteAttribute(node.Attribute("val"), Rewrite);
                if (node.HasElements || !IsWorksheetRenameFormula(node.Name, spreadsheet)) continue;
                string original = node.Value;
                string next = Rewrite(original);
                if (next == original) continue;
                node.Value = next;
                changed = true;
            }
            if (changed) parts[path] = part;

            string Rewrite(string formula)
            {
                if (formula.Length == 0) return formula;
                string rewritten = names.Rewrite(formula, scope);
                foreach (var alternate in partScopes)
                    if (alternate != scope && names.Rewrite(formula, alternate) != rewritten)
                        throw new InvalidDataException("多个工作表共用的部件无法确定名称引用的作用域。");
                return rewritten;
            }
        }

        void AddPart(string path, Guid scope)
        {
            if (!owners.TryGetValue(path, out var knownScopes)) owners.Add(path, knownScopes = []);
            knownScopes.Add(scope);
        }

        void AddCharts(string owner, Guid scope)
        {
            foreach (var type in new[] { "chart", "chartEx", "http://schemas.microsoft.com/office/2014/relationships/chartEx" })
                foreach (var chart in package.RelatedParts(owner, type)) AddPart(chart, scope);
        }
    }
}
