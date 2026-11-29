using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    internal static byte[] PatchWorkbookView(byte[] bytes, WorkbookDocument document, WorkbookDocument original, WorkbookSaveView savedView,
        ImmutableDictionary<Guid, WorksheetSplitView>? storedSplits, CancellationToken token)
    {
        var tabs = savedView.Tabs ?? WorksheetTabs.Normalize(document, document.TabSelection);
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
        var view = GetOrAddView(bookViews, "workbookView", static _ => true);
        int activeTab = DocumentValidation.IndexOf(document.Sheets, sheet => sheet.Id == tabs.ActiveSheetId);
        view.SetAttributeValue("activeTab", activeTab);
        parts.Add(workbookPath, workbook);

        var selected = tabs.SelectedSheetIds.ToHashSet();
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
            var primary = Items(views, "sheetView").FirstOrDefault(IsPrimaryView);
            bool desired = selected.Contains(model.Id);
            var split = savedView.Splits.GetValueOrDefault(model.Id) ?? model.SplitView;
            var previous = original.Sheets[index];
            var storedSplit = storedSplits?.GetValueOrDefault(model.Id) ?? previous.SplitView;
            bool paneChanged = !WorksheetSplitView.Equal(split, storedSplit) || model.FrozenPane != previous.FrozenPane;
            if ((primary is not null && Flag(primary, "tabSelected")) == desired && !paneChanged) continue;
            if (views is null)
            {
                views = new XElement(sheet.Name.Namespace + "sheetViews");
                if ((Child(sheet, "dimension") ?? Child(sheet, "sheetPr")) is { } preceding) preceding.AddAfterSelf(views);
                else sheet.AddFirst(views);
            }
            primary ??= GetOrAddView(views, "sheetView", IsPrimaryView);
            primary.SetAttributeValue("workbookViewId", 0);
            primary.SetAttributeValue("tabSelected", desired ? 1 : null);
            if (paneChanged) WriteWorksheetPane(primary, model.FrozenPane, split);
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

        static bool IsPrimaryView(XElement element) => Integer(Attr(element, "workbookViewId"), 0) == 0;
    }

    private static XElement GetOrAddView(XElement views, string name, Func<XElement, bool> predicate)
    {
        if (Items(views, name).FirstOrDefault(predicate) is { } view) return view;
        var created = new XElement(views.Name.Namespace + name);
        views.AddFirst(created);
        return created;
    }
}
