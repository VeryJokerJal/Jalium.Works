using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static void PatchWorkbookViews(PackageReader package, string workbookPath, XElement workbook,
        WorkbookDocument document, WorkbookDocument original, WorkbookWorksheetTabsEdit? tabs, Dictionary<string, XElement> parts)
    {
        var windows = WorkbookWindowsForExport(document);
        var oldWindows = WorkbookWindowsForExport(original);
        var oldIndices = oldWindows.Select((window, index) => (window.Id, index)).ToDictionary(item => item.Id, item => item.index);
        bool reordered = !oldWindows.Select(window => window.Id).SequenceEqual(windows.Select(window => window.Id));
        var sheets = Child(workbook, "sheets") ?? throw new InvalidDataException("工作簿缺少工作表列表。");
        var sourceSheets = Items(sheets, "sheet").ToArray();
        if (sourceSheets.Length != document.Sheets.Length)
            throw new InvalidDataException("源工作表列表已改变。");

        XNamespace ns = workbook.Name.Namespace;
        var bookViews = Child(workbook, "bookViews");
        if (bookViews is null)
        {
            bookViews = new XElement(ns + "bookViews");
            sheets.AddBeforeSelf(bookViews);
        }
        var nativeWindows = Items(bookViews, "workbookView").ToArray();
        var mappedWindows = windows.Select(window =>
        {
            var view = oldIndices.TryGetValue(window.Id, out int oldIndex) && oldIndex < nativeWindows.Length
                ? new XElement(nativeWindows[oldIndex]) : new XElement(ns + "workbookView");
            RemapWorkbookViewTab(view, "firstSheet", document, tabs);
            WriteWorkbookWindow(view, document, window);
            return view;
        }).ToArray();
        nativeWindows.Take(oldWindows.Length).Remove();
        foreach (var view in nativeWindows.Skip(oldWindows.Length))
        {
            RemapWorkbookViewTab(view, "firstSheet", document, tabs);
            RemapWorkbookViewTab(view, "activeTab", document, tabs);
        }
        bookViews.AddFirst(mappedWindows);
        parts[workbookPath] = workbook;

        var usedParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var models = document.Sheets.ToDictionary(sheet => sheet.Id);
        // Appended worksheets already have their views written from the export state.
        for (int index = 0; index < original.Sheets.Length; index++)
        {
            package.CheckCancellation();
            var previous = original.Sheets[index];
            var model = models[previous.Id];
            if (Attr(sourceSheets[index], "name") != previous.Name || RelationshipId(sourceSheets[index]) is not { } id ||
                package.Related(workbookPath, model.IsChartSheet ? "chartsheet" : "worksheet", id) is not { } path || !usedParts.Add(path))
                throw new InvalidDataException("无法匹配源工作表视图。");

            var sheet = parts.GetValueOrDefault(path) ?? package.Xml(path);
            var views = Child(sheet, "sheetViews");
            var native = Items(views, "sheetView").ToArray();
            var byIndex = native.ToLookup(element => Integer(Attr(element, "workbookViewId"), 0));
            bool unselectHidden = !model.IsVisible && tabs?.VisibilityChanges.Contains(model.Id) == true &&
                native.Any(view => Flag(view, "tabSelected"));
            if (!reordered && !unselectHidden && windows.Select((window, position) =>
                (byIndex[position].FirstOrDefault() is { } existing && Flag(existing, "tabSelected")) == window.Tabs.SelectedSheetIds.Contains(model.Id) &&
                SameSheetWindow(oldWindows[position].Worksheets.GetValueOrDefault(model.Id), window.Worksheets.GetValueOrDefault(model.Id))).All(same => same))
                continue;
            if (views is null)
            {
                views = new XElement(sheet.Name.Namespace + "sheetViews");
                if ((Child(sheet, "dimension") ?? Child(sheet, "sheetPr")) is { } preceding) preceding.AddAfterSelf(views);
                else sheet.AddFirst(views);
            }
            var updated = windows.Select((window, position) =>
            {
                var known = oldIndices.TryGetValue(window.Id, out int oldIndex);
                var existing = known ? byIndex[oldIndex].FirstOrDefault() : null;
                var view = existing is null ? new XElement(views.Name.Namespace + "sheetView") : new XElement(existing);
                if (existing is null && !model.IsChartSheet && model.RightToLeft) view.SetAttributeValue("rightToLeft", 1);
                WriteWindowSheetView(view, model, window, position, existing is null ||
                    !SameSheetWindow(oldWindows[oldIndex].Worksheets.GetValueOrDefault(model.Id), window.Worksheets.GetValueOrDefault(model.Id)));
                return view;
            }).ToArray();
            for (int position = 0; position < oldWindows.Length; position++)
                byIndex[position].FirstOrDefault()?.Remove();
            views.AddFirst(updated);
            if (unselectHidden)
                foreach (var view in views.Elements(views.Name.Namespace + "sheetView")) view.SetAttributeValue("tabSelected", null);
            parts[path] = sheet;
        }

    }
}
