using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static WorksheetSplitView? ReadSplitView(XElement view, XElement pane)
    {
        if (Attr(pane, "state") is not (null or "split") ||
            !ReadSplitAxis(Attr(pane, "xSplit"), out double x) || !ReadSplitAxis(Attr(pane, "ySplit"), out double y) ||
            x == 0 && y == 0 || !ReadViewOrigin(view, out var upperLeft) || !ReadViewOrigin(pane, out var lowerRight) ||
            !TryPaneName(Attr(pane, "activePane"), out var activePane))
            return null;
        if (Attr(pane, "topLeftCell") is null) lowerRight = upperLeft;

        var split = new WorksheetSplitView(x, y) { UpperLeft = upperLeft, LowerRight = lowerRight, ActivePane = activePane };
        var selections = ImmutableArray.CreateBuilder<WorksheetPaneSelection>();
        foreach (var node in Items(view, "selection"))
        {
            if (!TryPaneName(Attr(node, "pane"), out var kind) || !split.Panes.Contains(kind) || selections.Count == split.Panes.Length)
                return null;
            var ranges = ImmutableArray.CreateBuilder<CellRange>();
            var sqref = Attr(node, "sqref");
            if (!string.IsNullOrWhiteSpace(sqref))
            {
                foreach (string token in sqref.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (ranges.Count == DocumentValidation.MaximumCells || !TryTableRange(token, out var range)) return null;
                    ranges.Add(range);
                }
            }
            CellAddress activeCell = ranges.Count == 0 ? split.Origin(kind) : ranges[0].Start;
            if (Attr(node, "activeCell") is { } cell && !CellAddress.TryParse(cell, out activeCell)) return null;
            if (ranges.Count == 0) ranges.Add(new(activeCell, activeCell));
            selections.Add(new(kind, activeCell, ranges.ToImmutable()));
        }

        split = split with { Selections = selections.ToImmutable() };
        return split.IsValid ? split : null;
    }

    private static bool ReadSplitAxis(string? text, out double value)
    {
        value = 0;
        return text is null || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value) && value >= 0;
    }

    private static bool ReadViewOrigin(XElement element, out CellAddress address)
    {
        address = default;
        return Attr(element, "topLeftCell") is not { } text || CellAddress.TryParse(text, out address);
    }

    private static bool TryPaneName(string? text, out WorksheetPane pane)
    {
        pane = text switch
        {
            null or "topLeft" => WorksheetPane.TopLeft,
            "topRight" => WorksheetPane.TopRight,
            "bottomLeft" => WorksheetPane.BottomLeft,
            "bottomRight" => WorksheetPane.BottomRight,
            _ => (WorksheetPane)(-1)
        };
        return (int)pane >= 0;
    }

    private static string PaneName(WorksheetPane pane) => pane switch
    {
        WorksheetPane.TopRight => "topRight",
        WorksheetPane.BottomLeft => "bottomLeft",
        WorksheetPane.BottomRight => "bottomRight",
        _ => "topLeft"
    };

    private static void WriteWorksheetPane(XElement view, FrozenWorksheetPane frozen, WorksheetSplitView? split)
    {
        var ns = view.Name.Namespace;
        view.Elements().Where(element => element.Name == ns + "pane" || element.Name == ns + "selection").Remove();
        if (split is not null)
        {
            WriteSplitView(view, split);
            return;
        }
        if (!frozen.IsActive) return;
        view.SetAttributeValue("topLeftCell", null);
        string active = frozen.Rows == 0 ? "topRight" : frozen.Columns == 0 ? "bottomLeft" : "bottomRight";
        string origin = new CellAddress(frozen.Rows, frozen.Columns).ToString();
        view.AddFirst(
            new XElement(ns + "pane", frozen.Columns == 0 ? null : new XAttribute("xSplit", frozen.Columns),
                frozen.Rows == 0 ? null : new XAttribute("ySplit", frozen.Rows),
                new XAttribute("topLeftCell", origin), new XAttribute("activePane", active), new XAttribute("state", "frozen")),
            new XElement(ns + "selection", new XAttribute("pane", active), new XAttribute("activeCell", origin), new XAttribute("sqref", origin)));
    }

    private static void WriteSplitView(XElement view, WorksheetSplitView split)
    {
        var ns = view.Name.Namespace;
        view.SetAttributeValue("topLeftCell", split.UpperLeft == default ? null : split.UpperLeft.ToString());
        view.AddFirst(new XElement(ns + "pane",
            split.ColumnSplitTwips == 0 ? null : new XAttribute("xSplit", split.ColumnSplitTwips),
            split.RowSplitTwips == 0 ? null : new XAttribute("ySplit", split.RowSplitTwips),
            new XAttribute("topLeftCell", split.LowerRight),
            new XAttribute("activePane", PaneName(split.ActivePane)),
            new XAttribute("state", "split")),
            split.Selections.Select(selection =>
            {
                int activeArea = 0;
                while (!selection.Areas[activeArea].Contains(selection.ActiveCell)) activeArea++;
                return new XElement(ns + "selection",
                    selection.Pane == WorksheetPane.TopLeft ? null : new XAttribute("pane", PaneName(selection.Pane)),
                    new XAttribute("activeCell", selection.ActiveCell),
                    activeArea == 0 ? null : new XAttribute("activeCellId", activeArea),
                    new XAttribute("sqref", string.Join(" ", selection.Areas)));
            }));
    }
}
