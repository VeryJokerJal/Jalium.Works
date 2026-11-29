using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly Dictionary<string, WorksheetFillPattern> WorksheetPatternNames = Enum.GetValues<WorksheetFillPattern>()
        .ToDictionary(value => CellDecorationName(value), StringComparer.Ordinal);
    private static readonly Dictionary<string, WorksheetBorderLine> WorksheetLineNames = Enum.GetValues<WorksheetBorderLine>()
        .ToDictionary(value => CellDecorationName(value), StringComparer.Ordinal);

    private static string CellDecorationName<T>(T value) where T : struct, Enum
    {
        string name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static WorksheetPatternFill? ReadWorksheetCellFill(XElement? fill, ref bool limited)
    {
        if (fill is null) return null;
        if (Child(fill, "patternFill") is not { } node)
        {
            limited |= fill.HasElements;
            return null;
        }
        if (!WorksheetPatternNames.TryGetValue(Attr(node, "patternType") ?? "none", out var pattern))
        {
            limited = true;
            return null;
        }
        if (pattern == WorksheetFillPattern.None) return null;
        var foreground = ReadWorksheetCellColor(Child(node, "fgColor"));
        var background = ReadWorksheetCellColor(Child(node, "bgColor"));
        limited |= foreground is null && Child(node, "fgColor") is not null ||
            background is null && Child(node, "bgColor") is not null;
        return new(pattern, foreground, background);
    }

    private static WorksheetCellBorders? ReadWorksheetCellBorders(XElement? node, ref bool limited)
    {
        if (node is null) return null;
        limited |= node.Elements().Any(edge => Attr(edge, "style") is not (null or "none") &&
            edge.Name.LocalName is not ("left" or "start" or "top" or "right" or "end" or "bottom" or "diagonal"));
        bool unsupported = false;
        var diagonal = ReadEdge(Child(node, "diagonal"));
        bool up = diagonal is not null && Flag(node, "diagonalUp");
        bool down = diagonal is not null && Flag(node, "diagonalDown");
        var borders = new WorksheetCellBorders(ReadEdge(Child(node, "left") ?? Child(node, "start")),
            ReadEdge(Child(node, "top")), ReadEdge(Child(node, "right") ?? Child(node, "end")), ReadEdge(Child(node, "bottom")),
            up || down ? diagonal : null, up, down);
        limited |= unsupported;
        return borders.IsEmpty ? null : borders;

        WorksheetCellBorder? ReadEdge(XElement? edge)
        {
            if (Attr(edge, "style") is not { } style || style == "none") return null;
            if (!WorksheetLineNames.TryGetValue(style, out var line))
            {
                unsupported = true;
                return null;
            }
            var source = Child(edge, "color");
            var color = ReadWorksheetCellColor(source);
            unsupported |= source is not null && color is null;
            return new(line, color);
        }
    }

    private static XElement WriteWorksheetCellFill(WorksheetPatternFill fill)
        => new(S + "fill", new XElement(S + "patternFill", new XAttribute("patternType", CellDecorationName(fill.Pattern)),
            WriteWorksheetCellColor("fgColor", fill.Foreground), WriteWorksheetCellColor("bgColor", fill.Background)));

    private static XElement WriteWorksheetCellBorders(WorksheetCellBorders borders)
    {
        return new(S + "border", borders.DiagonalUp ? new XAttribute("diagonalUp", 1) : null,
            borders.DiagonalDown ? new XAttribute("diagonalDown", 1) : null,
            Edge("left", borders.Left), Edge("right", borders.Right), Edge("top", borders.Top),
            Edge("bottom", borders.Bottom), Edge("diagonal", borders.Diagonal));

        static XElement Edge(string name, WorksheetCellBorder? border) => border is null ? new(S + name) :
            new(S + name, new XAttribute("style", CellDecorationName(border.Line)), WriteWorksheetCellColor("color", border.Color));
    }

    private static XElement? WriteWorkbookIndexedColors(WorkbookCellPalette? palette)
        => palette is not { IndexedColors.IsDefaultOrEmpty: false } ? null :
            new(S + "colors", new XElement(S + "indexedColors", palette.IndexedColors.Select(color =>
                new XElement(S + "rgbColor", new XAttribute("rgb", "FF" + ColorValue(color))))));
}
