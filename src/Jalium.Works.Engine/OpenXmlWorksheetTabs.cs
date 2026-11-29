using System.IO.Compression;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    internal static byte[] PatchWorkbookView(byte[] bytes, WorkbookDocument document, WorkbookDocument original, CancellationToken token)
    {
        var windows = WorkbookWindowsForExport(document);
        var oldWindows = WorkbookWindowsForExport(original);
        var oldIndices = oldWindows.Select((window, index) => (window.Id, index)).ToDictionary(item => item.Id, item => item.index);
        bool reordered = !oldWindows.Select(window => window.Id).SequenceEqual(windows.Select(window => window.Id));
        using var package = new PackageReader(bytes, token);
        if (package.Parts.Any(part => part.StartsWith("_xmlsignatures/", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("带数字签名的工作簿需要另存兼容副本。");
        string workbookPath = package.Related("", "officeDocument") ?? throw new InvalidDataException("工作簿缺少关系部件。");
        var workbook = package.Xml(workbookPath, mainDocument: true);
        var sheets = Child(workbook, "sheets") ?? throw new InvalidDataException("工作簿缺少工作表列表。");
        var sourceSheets = Items(sheets, "sheet").ToArray();
        if (sourceSheets.Length != document.Sheets.Length)
            throw new InvalidDataException("源工作表列表已改变。");

        XNamespace ns = workbook.Name.Namespace;
        var parts = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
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
            WriteWorkbookWindow(view, document, window);
            return view;
        }).ToArray();
        nativeWindows.Take(oldWindows.Length).Remove();
        bookViews.AddFirst(mappedWindows);
        parts.Add(workbookPath, workbook);

        var usedParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < sourceSheets.Length; index++)
        {
            package.CheckCancellation();
            var model = document.Sheets[index];
            if (Attr(sourceSheets[index], "name") != model.Name || RelationshipId(sourceSheets[index]) is not { } id ||
                package.Related(workbookPath, model.IsChartSheet ? "chartsheet" : "worksheet", id) is not { } path || !usedParts.Add(path))
                throw new InvalidDataException("无法匹配源工作表视图。");

            var sheet = package.Xml(path);
            var views = Child(sheet, "sheetViews");
            var native = Items(views, "sheetView").ToArray();
            var byIndex = native.ToLookup(element => Integer(Attr(element, "workbookViewId"), 0));
            if (!reordered && windows.Select((window, position) =>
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
            parts.Add(path, sheet);
        }

        using var stream = new MemoryStream(bytes.Length);
        stream.Write(bytes);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (!parts.TryGetValue(entry.FullName, out var viewPart)) continue;
                using var output = entry.Open();
                output.SetLength(0);
                viewPart.Save(output, System.Xml.Linq.SaveOptions.DisableFormatting);
            }
        }
        if (stream.Length > DocumentStore.MaximumFileBytes) throw new InvalidDataException("输出超过文档文件容量。");
        return stream.ToArray();

    }
}
