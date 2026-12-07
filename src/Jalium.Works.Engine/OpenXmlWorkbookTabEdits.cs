using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void PatchWorkbookTabEdits(PackageReader package, string workbookPart, XElement workbook,
        WorkbookDocument document, WorkbookWorksheetTabsEdit edit, XElement identities, Dictionary<string, XElement> parts)
    {
        var list = Child(workbook, "sheets") ?? throw new InvalidDataException("工作簿缺少工作表列表。");
        var native = Items(list, "sheet").ToArray();
        if (native.Length != edit.DestinationIndices.Length)
            throw new InvalidDataException("源工作表列表无法匹配标签编辑。");
        var ordered = new XElement[native.Length];
        bool updateBook = edit.OrderChanged || !edit.VisibilityChanges.IsEmpty;
        for (int previous = 0; previous < native.Length; previous++)
        {
            package.CheckCancellation();
            int index = edit.DestinationIndices[previous];
            var model = document.Sheets[index];
            var definition = native[previous];
            if (model.Name != Attr(definition, "name")) throw new InvalidDataException("源工作表名称与标签编辑无法匹配。");
            ordered[index] = definition;
            if (edit.VisibilityChanges.Contains(model.Id))
                definition.SetAttributeValue("state", SheetVisibilityAttribute(model.Visibility));
            if (!edit.ColorChanges.Contains(model.Id)) continue;
            string kind = model.IsChartSheet ? "chartsheet" : "worksheet";
            if (RelationshipId(definition) is not { } relationship || package.Related(workbookPart, kind, relationship) is not { } path)
                throw new InvalidDataException("源工作表缺少标签颜色所属的部件。");
            var sheet = PackageXml(package, parts, path);
            var ns = sheet.Name.Namespace;
            var properties = Child(sheet, "sheetPr");
            if (properties is null)
            {
                if (model.TabColor is null) continue;
                properties = new XElement(ns + "sheetPr");
                sheet.AddFirst(properties);
            }
            properties.Elements(ns + "tabColor").Remove();
            if (WriteWorksheetTabColor(ns, model.TabColor) is { } color) properties.AddFirst(color);
        }

        if (edit.OrderChanged)
        {
            native.Remove();
            list.AddFirst(ordered);
            foreach (var name in Items(Child(workbook, "definedNames"), "definedName"))
            {
                if (Attr(name, "localSheetId") is not { } scope) continue;
                if (!int.TryParse(scope, NumberStyles.None, CultureInfo.InvariantCulture, out int before) ||
                    before < 0 || before >= edit.DestinationIndices.Length)
                    throw new InvalidDataException("原生名称的工作表作用域超出范围。");
                name.SetAttributeValue("localSheetId", edit.DestinationIndices[before]);
            }
            RemapWorkbookTabIdentities(identities, edit);
        }
        if (updateBook) parts[workbookPart] = workbook;
    }

    private static void RemapWorkbookTabIdentities(XElement map, WorkbookWorksheetTabsEdit edit)
    {
        var present = map.Elements(Id + "object").Select(item => Attr(item, "key")).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, id) in edit.SourceIdentities)
            if (present.Add(key))
                map.Add(new XElement(Id + "object", new XAttribute("key", key), new XAttribute("id", id)));
        foreach (var entry in map.Elements(Id + "object"))
        {
            if (Attr(entry, "key") is not { } key) continue;
            var updated = WorkbookWorksheetTabsEdit.ReindexKey(key, edit.DestinationIndices);
            if (updated != key) entry.SetAttributeValue("key", updated);
        }
    }

    private static void RemapWorkbookViewTab(XElement view, string name, WorkbookDocument document, WorkbookWorksheetTabsEdit? edit)
    {
        if (edit?.UpdatesViews != true || !int.TryParse(Attr(view, name), NumberStyles.None, CultureInfo.InvariantCulture, out int before) ||
            before < 0 || before >= edit.DestinationIndices.Length)
            return;
        int index = edit.DestinationIndices[before];
        if (!document.Sheets[index].IsVisible)
        {
            var nearest = document.Sheets.Skip(index).FirstOrDefault(sheet => sheet.IsVisible) ?? document.Sheets.Last(sheet => sheet.IsVisible);
            index = document.Sheets.IndexOf(nearest);
        }
        if (index != before) view.SetAttributeValue(name, index);
    }

    private static string? SheetVisibilityAttribute(WorksheetVisibility visibility) => visibility switch
    {
        WorksheetVisibility.Hidden => "hidden",
        WorksheetVisibility.VeryHidden => "veryHidden",
        _ => null
    };
}
