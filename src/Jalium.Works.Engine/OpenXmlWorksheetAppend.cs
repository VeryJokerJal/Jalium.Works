using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void AppendWorkbookWorksheets(PackageReader package, string workbookPart, XElement workbook,
        WorkbookDocument document, WorkbookWorksheetAppend append, string identityPart, Dictionary<string, XElement> parts,
        Dictionary<string, string> binaryCopies)
    {
        var ns = workbook.Name.Namespace;
        var relationshipBase = ns == S ? OfficeRelationship : StrictRelationship;
        XNamespace relationship = relationshipBase.TrimEnd('/');
        var sheetList = Child(workbook, "sheets") ?? throw new InvalidDataException("工作簿缺少工作表列表。");
        var originals = Items(sheetList, "sheet").ToArray();
        if (originals.Length != append.FirstIndex || append.Layout.WorkbookPart != workbookPart)
            throw new InvalidDataException("源工作表列表无法安全扩展。");
        var nativeIds = new HashSet<uint>();
        foreach (var definition in originals)
        {
            if (!uint.TryParse(Attr(definition, "sheetId"), NumberStyles.None, CultureInfo.InvariantCulture, out uint id) ||
                id == 0 || !nativeIds.Add(id))
                throw new InvalidDataException("源工作表标识无效或重复。");
        }
        var identities = PackageXml(package, parts, identityPart);
        var windows = WorkbookWindowsForExport(document);
        var copier = append.Copies.IsEmpty ? null : new NativeWorksheetCopyWriter(package, workbookPart, workbook,
            document, identities, parts, binaryCopies);
        uint next = 1;
        var models = document.Sheets.ToDictionary(sheet => sheet.Id);
        for (int index = append.FirstIndex; index < append.Baseline.Sheets.Length; index++)
        {
            package.CheckCancellation();
            var sheet = append.Baseline.Sheets[index];
            var model = models[sheet.Id];
            while (!nativeIds.Add(next)) next++;
            var copy = append.Copies.GetValueOrDefault(sheet.Id);
            string kind = sheet.IsChartSheet ? "chartsheet" : "worksheet";
            string planned = copy is null ? append.Layout.Worksheets[sheet.Id].Part : copy.Parts[copy.Source.Root];
            string path = AttachLocalXmlPart(package, workbookPart, Path.GetFileNameWithoutExtension(planned),
                relationshipBase + kind, SheetMime + kind + "+xml", "rIdWorksSheet", parts, out string id);
            if (!string.Equals(path, planned, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("新增工作表部件的路径已被占用。");
            sheetList.Add(new XElement(ns + "sheet", new XAttribute("name", sheet.Name), new XAttribute("sheetId", next),
                SheetVisibilityAttribute(sheet.Visibility) is { } state ? new XAttribute("state", state) : null,
                new XAttribute(relationship + "id", id)));
            if (copy is not null)
            {
                copier!.Write(copy, model, windows);
                continue;
            }

            // These elements come from the regular worksheet writer. Use the original XML dialect.
            var element = new XElement(S + "worksheet", WriteWorksheetProperties(sheet, filtered: false, codeName: null),
                WriteWindowSheetViews(model, windows),
                sheet.DefaultRowHeight is { } height ? new XElement(S + "sheetFormatPr", new XAttribute("defaultRowHeight", height)) : null,
                new XElement(S + "sheetData"), WriteWorksheetProtection(sheet.Protection), WriteEditableRanges(sheet.EditableRanges),
                WorksheetMergeElements(sheet.Merges));
            if (ns != S)
                foreach (var node in element.DescendantsAndSelf().Where(item => item.Name.Namespace == S))
                    node.Name = ns + node.Name.LocalName;
            parts.Add(path, element);
            identities.Add(new XElement(Id + "object", new XAttribute("key", $"sheet:{index}"), new XAttribute("id", sheet.Id)));
            for (int merge = 0; merge < sheet.Merges.Length; merge++)
                identities.Add(new XElement(Id + "object", new XAttribute("key", MergeKey(index, merge)),
                    new XAttribute("id", sheet.Merges[merge].Id)));
        }
        parts[workbookPart] = workbook;
    }
}
