using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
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
