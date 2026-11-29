using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static XElement? PrimarySheetView(XElement sheet) =>
        Items(Child(sheet, "sheetViews"), "sheetView").FirstOrDefault(view => Integer(Attr(view, "workbookViewId"), 0) == 0);

    private static WorksheetViewportState? ReadSheetViewport(XElement? view, FrozenWorksheetPane frozen, WorksheetSplitView? split, bool chart)
    {
        if (view is null) return null;
        int zoom = Integer(Attr(view, "zoomScale"), 100);
        if (zoom is < 10 or > 400) zoom = 100;
        if (chart) return Attr(view, "zoomScale") is null ? null : new(zoom, default, default, []);
        var origin = split?.UpperLeft ?? (frozen.IsActive && CellAddress.TryParse(Attr(Child(view, "pane"), "topLeftCell"), out var scrolling)
            ? scrolling : CellAddress.TryParse(Attr(view, "topLeftCell"), out var first) ? first : default);
        if (split is not null) return zoom == 100 ? null : new(zoom, origin, origin, []);
        var selections = Items(view, "selection");
        var selection = selections.FirstOrDefault(element => Attr(element, "pane") == Attr(Child(view, "pane"), "activePane")) ??
            selections.FirstOrDefault();
        var active = CellAddress.TryParse(Attr(selection, "activeCell"), out var cell) ? cell : origin;
        var areas = ImmutableArray.CreateBuilder<CellRange>();
        if (Attr(selection, "sqref") is { Length: > 0 } references)
            foreach (string token in references.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (areas.Count == DocumentValidation.MaximumCells) break;
                if (TryTableRange(token, out var area)) areas.Add(area);
            }
        if (areas.Count > 0 && !areas.Any(area => area.Contains(active)))
        {
            if (areas.Count == DocumentValidation.MaximumCells) areas.RemoveAt(areas.Count - 1);
            areas.Insert(0, new(active, active));
        }
        return zoom == 100 && origin == default && active == default &&
            (areas.Count == 0 || areas.Count == 1 && areas[0] == new CellRange(default, default))
            ? null : new(zoom, origin, active, areas.ToImmutable());
    }

    private static ImmutableArray<WorkbookWindowView> WorkbookWindowsForExport(WorkbookDocument book)
    {
        var primary = new WorkbookWindowView(book.PrimaryWindowId, WorksheetTabs.Normalize(book, book.TabSelection),
            book.Sheets.Select(sheet => (sheet.Id, State: WorksheetWindowState.FromSheet(sheet)))
                .Where(item => item.State != WorksheetWindowState.Default).ToImmutableDictionary(item => item.Id, item => item.State))
        { Bounds = book.PrimaryWindowBounds, Visibility = book.PrimaryWindowVisibility };
        return [primary, .. book.AdditionalWindows.Select(view => WorkbookWindowViews.Normalize(book, view))];
    }

    private static void WriteWorkbookWindow(XElement element, WorkbookDocument book, WorkbookWindowView window)
    {
        int active = DocumentValidation.IndexOf(book.Sheets, sheet => sheet.Id == window.Tabs.ActiveSheetId);
        element.SetAttributeValue("activeTab", active);
        element.SetAttributeValue("visibility", window.Visibility switch
        {
            WorkbookWindowVisibility.Hidden => "hidden",
            WorkbookWindowVisibility.VeryHidden => "veryHidden",
            _ => null
        });
        element.SetAttributeValue("xWindow", window.Bounds?.Left);
        element.SetAttributeValue("yWindow", window.Bounds?.Top);
        element.SetAttributeValue("windowWidth", window.Bounds?.Width);
        element.SetAttributeValue("windowHeight", window.Bounds?.Height);
        if (window.Id == Guid.Empty) return;
        element.SetAttributeValue(XNamespace.Xmlns + "xr2", SpreadsheetRevision2Xml.NamespaceName);
        element.SetAttributeValue(XNamespace.Xmlns + "mc", MarkupCompatibility.NamespaceName);
        var ignorable = (string?)element.Attribute(MarkupCompatibility + "Ignorable");
        if (ignorable?.Split(' ').Contains("xr2", StringComparer.Ordinal) != true)
            element.SetAttributeValue(MarkupCompatibility + "Ignorable", string.IsNullOrWhiteSpace(ignorable) ? "xr2" : ignorable + " xr2");
        element.SetAttributeValue(SpreadsheetRevision2Xml + "uid", window.Id.ToString("B").ToUpperInvariant());
    }

    private static XElement WriteWindowSheetViews(Worksheet sheet, ImmutableArray<WorkbookWindowView> windows)
    {
        XNamespace ns = S;
        return new XElement(ns + "sheetViews", windows.Select((window, index) =>
        {
            var element = new XElement(ns + "sheetView");
            if (!sheet.IsChartSheet && sheet.RightToLeft) element.SetAttributeValue("rightToLeft", 1);
            WriteWindowSheetView(element, sheet, window, index, writeLayout: true);
            return element;
        }));
    }

    private static void WriteWindowSheetView(XElement element, Worksheet sheet, WorkbookWindowView window, int index, bool writeLayout)
    {
        element.SetAttributeValue("workbookViewId", index);
        element.SetAttributeValue("tabSelected", window.Tabs.SelectedSheetIds.Contains(sheet.Id) ? 1 : null);
        if (!writeLayout) return;
        var state = window.Worksheets.GetValueOrDefault(sheet.Id) ?? WorksheetWindowState.Default;
        var viewport = state.Viewport;
        if (sheet.IsChartSheet)
        {
            var chart = sheet.ChartSheetView;
            element.SetAttributeValue("zoomScale", viewport?.ZoomPercent ?? chart?.ZoomPercent);
            element.SetAttributeValue("zoomToFit", chart is { FitToWindow: true } && viewport is null ? 1 : null);
            return;
        }

        var ns = element.Name.Namespace;
        element.SetAttributeValue("zoomScale", viewport is { ZoomPercent: not 100 } ? viewport.ZoomPercent : null);
        element.SetAttributeValue("topLeftCell", null);
        if (element.Attribute("zoomScaleNormal") is not null)
            element.SetAttributeValue("zoomScaleNormal", viewport?.ZoomPercent ?? 100);
        WriteWorksheetPane(element, state.FrozenPane, state.SplitView);
        if (state.SplitView is not null) return;
        if (viewport is null) return;

        string? paneName = null;
        if (state.FrozenPane is { IsActive: true } frozen && element.Element(ns + "pane") is { } pane)
        {
            var first = new CellAddress(Math.Max(viewport.Origin.Row, frozen.Rows), Math.Max(viewport.Origin.Column, frozen.Columns));
            var active = viewport.ActiveCell;
            var kind = (active.Row >= frozen.Rows && frozen.Rows != 0, active.Column >= frozen.Columns && frozen.Columns != 0) switch
            {
                (true, true) => WorksheetPane.BottomRight, (true, false) => WorksheetPane.BottomLeft,
                (false, true) => WorksheetPane.TopRight, _ => WorksheetPane.TopLeft
            };
            paneName = PaneName(kind);
            pane.SetAttributeValue("topLeftCell", first.ToString());
            pane.SetAttributeValue("activePane", paneName);
        }
        else
            element.SetAttributeValue("topLeftCell", viewport.Origin == default ? null : viewport.Origin.ToString());

        var areas = viewport.SelectedAreas.IsEmpty ? [new CellRange(viewport.ActiveCell, viewport.ActiveCell)] : viewport.SelectedAreas;
        int activeIndex = 0;
        while (!areas[activeIndex].Contains(viewport.ActiveCell)) activeIndex++;
        element.Elements(ns + "selection").Remove();
        var selection = new XElement(ns + "selection", paneName is null or "topLeft" ? null : new XAttribute("pane", paneName),
            new XAttribute("activeCell", viewport.ActiveCell), activeIndex == 0 ? null : new XAttribute("activeCellId", activeIndex),
            new XAttribute("sqref", string.Join(" ", areas)));
        if (element.Element(ns + "pane") is { } frozenElement) frozenElement.AddAfterSelf(selection);
        else element.AddFirst(selection);
    }

    private static bool SameSheetWindow(WorksheetWindowState? before, WorksheetWindowState? after)
    {
        before ??= WorksheetWindowState.Default;
        after ??= WorksheetWindowState.Default;
        return before.FrozenPane == after.FrozenPane && WorksheetSplitView.Equal(before.SplitView, after.SplitView) &&
            WorksheetViewportState.Equal(before.Viewport, after.Viewport);
    }

    private sealed class WorkbookWindowsReader
    {
        private readonly XElement[] _windows;
        private readonly WindowWorksheetStates[] _states;
        private readonly PackageReader _package;

        internal WorkbookWindowsReader(PackageReader package, XElement root, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
        {
            _package = package;
            var nodes = Items(Child(root, "bookViews"), "workbookView").Take(WorkbookWindowViews.MaximumWindows + 1).ToArray();
            if (nodes.Length > WorkbookWindowViews.MaximumWindows)
                notices.Add(Loss("XLS-VIEW-LAYOUT", part, "超出支持数量的工作簿窗口随原文件保留。"));
            _windows = nodes[..Math.Min(nodes.Length, WorkbookWindowViews.MaximumWindows)];
            _states = _windows.Select(_ => new WindowWorksheetStates()).ToArray();
        }

        internal void ReadWorksheet(XElement sheet, Worksheet model, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
        {
            bool unsupported = false;
            var indices = new HashSet<int>();
            foreach (var view in Items(Child(sheet, "sheetViews"), "sheetView"))
            {
                int index = Integer(Attr(view, "workbookViewId"), 0);
                if (index < 0 || index >= Math.Max(1, _windows.Length) || !indices.Add(index))
                {
                    unsupported = true;
                    continue;
                }
                if (index == 0) continue;
                WorksheetSplitView? split = null;
                var frozen = model.IsChartSheet ? default : ReadWorksheetPane(view, part, notices, out split);
                var viewport = ReadSheetViewport(view, frozen, split, model.IsChartSheet);
                var position = new WorksheetWindowState(frozen, split, viewport);
                if (position != WorksheetWindowState.Default) _states[index].Worksheets.Add(model.Id, position);
                if (model.IsVisible && Flag(view, "tabSelected")) _states[index].Selected.Add(model.Id);
            }
            if (unsupported) notices.Add(Loss("XLS-VIEW-LAYOUT", part, "无法匹配到工作簿窗口的工作表视图随原文件保留。"));
        }

        internal WorkbookDocument Apply(WorkbookDocument book, List<Guid?> scopes)
        {
            if (_windows.Length == 0) return book;
            Guid primaryId = WindowIdentity(0);
            var ids = new HashSet<Guid> { primaryId };
            var extra = ImmutableArray.CreateBuilder<WorkbookWindowView>();
            for (int index = 1; index < _windows.Length; index++)
            {
                var native = _windows[index];
                var state = _states[index];
                Guid id = WindowIdentity(index);
                while (!ids.Add(id)) id = Guid.NewGuid();
                int active = Integer(Attr(native, "activeTab"), 0);
                Guid activeId = active >= 0 && active < scopes.Count ? scopes[active].GetValueOrDefault() : Guid.Empty;
                extra.Add(new(id, WorksheetTabs.Normalize(book, new(activeId, state.Selected.ToImmutable()), active),
                    state.Worksheets.ToImmutable())
                {
                    Bounds = ReadWindowBounds(native),
                    Visibility = ReadWindowVisibility(native)
                });
            }
            return book with
            {
                PrimaryWindowId = primaryId, PrimaryWindowBounds = ReadWindowBounds(_windows[0]),
                PrimaryWindowVisibility = ReadWindowVisibility(_windows[0]), AdditionalWindows = extra.ToImmutable()
            };
        }

        private static WorkbookWindowVisibility ReadWindowVisibility(XElement element) => Attr(element, "visibility") switch
        {
            "hidden" => WorkbookWindowVisibility.Hidden,
            "veryHidden" => WorkbookWindowVisibility.VeryHidden,
            _ => WorkbookWindowVisibility.Visible
        };

        private Guid WindowIdentity(int index) => Guid.TryParse((string?)_windows[index].Attribute(SpreadsheetRevision2Xml + "uid"), out var id) &&
            id != Guid.Empty ? id : index == 0 ? Guid.Empty : _package.Identity($"workbook-window:{index}");

        private static WorkbookWindowBounds? ReadWindowBounds(XElement element) =>
            uint.TryParse(Attr(element, "windowWidth"), NumberStyles.None, CultureInfo.InvariantCulture, out uint width) && width != 0 &&
            uint.TryParse(Attr(element, "windowHeight"), NumberStyles.None, CultureInfo.InvariantCulture, out uint height) && height != 0
            ? new(Integer(Attr(element, "xWindow"), 0), Integer(Attr(element, "yWindow"), 0), width, height)
            : null;

        private sealed class WindowWorksheetStates
        {
            internal ImmutableArray<Guid>.Builder Selected { get; } = ImmutableArray.CreateBuilder<Guid>();
            internal ImmutableDictionary<Guid, WorksheetWindowState>.Builder Worksheets { get; } =
                ImmutableDictionary.CreateBuilder<Guid, WorksheetWindowState>();
        }
    }
}
