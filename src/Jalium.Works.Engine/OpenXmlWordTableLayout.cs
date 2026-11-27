using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static TextTableLayout ReadWordTableLayout(XElement? element, ref bool unsupported)
    {
        if (element is null) return TextTableLayout.AutoFit;
        string? type = Attr(element, "type");
        unsupported |= type is not ("fixed" or "autofit");
        return type == "fixed" ? TextTableLayout.Fixed : TextTableLayout.AutoFit;
    }

    private static TextTablePreferredWidth? ReadWordTableWidth(XElement? element, ref bool unsupported)
    {
        if (element is null) return null;
        string? type = Attr(element, "type");
        if (type == "auto") return null;
        if (type == "nil") return new(TextTableWidthUnit.None);
        string value = Attr(element, "w")?.Trim() ?? "";
        TextTablePreferredWidth? width = value.EndsWith('%') ? new(TextTableWidthUnit.Percent, Number(value[..^1], double.NaN)) : type switch
        {
            "pct" => new TextTablePreferredWidth(TextTableWidthUnit.Percent, Number(value, double.NaN) / 50),
            "dxa" or null => new(TextTableWidthUnit.Points, ReadWordWidthPoints(value)),
            _ => null
        };
        if (width is { IsValid: true }) return width;
        unsupported = true;
        return null;
    }

    private static double ReadWordWidthPoints(string value)
    {
        double multiplier = value.Length >= 2 ? value[^2..] switch
        {
            "pt" => 1,
            "in" => 72,
            "cm" => 72 / 2.54,
            "mm" => 72 / 25.4,
            "pc" or "pi" => 12,
            _ => 0
        } : 0;
        return multiplier > 0 ? Number(value[..^2], double.NaN) * multiplier : Number(value, double.NaN) / 20;
    }

    private static ImmutableArray<double> ReadWordTableGrid(int columnCount, XElement[] grid, ImmutableArray<TextTableRow> rows,
        TextTablePreferredWidth? preferredWidth)
    {
        var widths = new double[columnCount];
        for (int column = 0; column < grid.Length; column++)
        {
            double width = ReadWordWidthPoints(Attr(grid[column], "w") ?? "");
            if (double.IsFinite(width) && width > 0) widths[column] = Math.Clamp(width, 1, 14_400);
        }
        foreach (var row in rows)
        {
            if (Array.IndexOf(widths, 0) < 0) break;
            int column = 0;
            foreach (var cell in row.Cells)
            {
                if (cell.PreferredWidth?.InPoints(preferredWidth is { Unit: TextTableWidthUnit.Points } ? preferredWidth.Value : columnCount * 90) is > 0 and var width)
                {
                    int missing = 0;
                    double known = 0;
                    for (int index = column; index < column + cell.ColumnSpan; index++)
                    {
                        if (widths[index] == 0) missing++;
                        else known += widths[index];
                    }
                    if (missing != 0)
                    {
                        double share = Math.Clamp((width - known) / missing, 1, 14_400);
                        for (int index = column; index < column + cell.ColumnSpan; index++)
                            if (widths[index] == 0) widths[index] = share;
                    }
                }
                column += cell.ColumnSpan;
            }
        }
        return widths.Select(width => width == 0 ? 90 : width).ToImmutableArray();
    }

    private static XElement WriteWordTableWidth(string element, TextTablePreferredWidth? width, double? gridWidth)
    {
        (string type, double value) = width?.Unit switch
        {
            TextTableWidthUnit.Points => ("dxa", width.Value * 20),
            TextTableWidthUnit.Percent => ("pct", width.Value * 50),
            TextTableWidthUnit.None => ("nil", 0),
            _ => gridWidth is { } points ? ("dxa", points * 20) : ("auto", 0)
        };
        return new(W + element, new XAttribute(W + "type", type), new XAttribute(W + "w", (int)Math.Round(value)));
    }

    private static TextTableMargins? ReadWordTableMargins(XElement? element, ref bool unsupported)
    {
        if (element is null) return null;
        bool invalid = element.Elements().Any(item => item.Name.LocalName is not ("top" or "left" or "start" or "bottom" or "right" or "end"));
        var margins = new TextTableMargins(
            Read(Child(element, "start") ?? Child(element, "left")),
            Read(Child(element, "top")),
            Read(Child(element, "end") ?? Child(element, "right")),
            Read(Child(element, "bottom")));
        unsupported |= invalid;
        return margins.IsEmpty ? null : margins;

        double? Read(XElement? edge)
        {
            if (edge is null) return null;
            string? type = Attr(edge, "type");
            if (type == "nil") return 0;
            double points = Number(Attr(edge, "w"), double.NaN) / 20;
            if (type is null or "dxa" && points is >= 0 and <= 14_400) return points;
            invalid = true;
            return null;
        }
    }

    private static TextTableVerticalAlignment ReadWordCellVerticalAlignment(XElement? element, ref bool unsupported)
    {
        if (element is null) return TextTableVerticalAlignment.Top;
        string? value = Attr(element, "val");
        unsupported |= value is not ("top" or "center" or "bottom");
        return value switch
        {
            "center" => TextTableVerticalAlignment.Center,
            "bottom" => TextTableVerticalAlignment.Bottom,
            _ => TextTableVerticalAlignment.Top
        };
    }

    private static XElement? WriteWordTableMargins(string name, TextTableMargins? margins)
    {
        if (margins is null || margins.IsEmpty) return null;
        return new XElement(W + name, Edge("top", margins.Top), Edge("left", margins.Left),
            Edge("bottom", margins.Bottom), Edge("right", margins.Right));

        static XElement? Edge(string side, double? points) => points is { } width
            ? new XElement(W + side, new XAttribute(W + "w", (int)Math.Round(width * 20)), new XAttribute(W + "type", "dxa"))
            : null;
    }
}
