using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void AppendWorkbookWorksheets(PackageReader package, string workbookPart, XElement workbook,
        WorkbookDocument document, WorkbookWorksheetAppend append, string identityPart, Dictionary<string, XElement> parts)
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
        uint next = 1;
        for (int index = append.FirstIndex; index < document.Sheets.Length; index++)
        {
            package.CheckCancellation();
            var sheet = append.Baseline.Sheets[index];
            var model = document.Sheets[index];
            while (!nativeIds.Add(next)) next++;
            string planned = append.Layout.Worksheets[sheet.Id].Part;
            string path = AttachLocalXmlPart(package, workbookPart, Path.GetFileNameWithoutExtension(planned),
                relationshipBase + "worksheet", SheetMime + "worksheet+xml", "rIdWorksSheet", parts, out string id);
            if (!string.Equals(path, planned, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("新增工作表部件的路径已被占用。");
            sheetList.Add(new XElement(ns + "sheet", new XAttribute("name", sheet.Name), new XAttribute("sheetId", next),
                sheet.Visibility == WorksheetVisibility.Visible ? null : new XAttribute("state",
                    sheet.Visibility == WorksheetVisibility.VeryHidden ? "veryHidden" : "hidden"),
                new XAttribute(relationship + "id", id)));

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
