using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly string[] WordTableBorderElements = ["top", "left", "bottom", "right", "insideH", "insideV", "tl2br", "tr2bl"];
    private static readonly Dictionary<string, TextTableBorderStyle> WordTableBorderStyles = Enum.GetValues<TextTableBorderStyle>()
        .ToDictionary(WordTableBorderName, StringComparer.Ordinal);

    private static string WordTableBorderName(TextTableBorderStyle style)
    {
        var name = style.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static TextTableBorders? ReadWordTableBorders(XElement? node, bool cell, ref bool unsupported)
    {
        if (node is null) return null;
        var borders = new TextTableBorders();
        int count = cell ? WordTableBorderElements.Length : 6;
        var seen = new HashSet<int>();
        foreach (var edge in node.Elements())
        {
            int index = edge.Name.LocalName switch
            {
                "start" => 1,
                "end" => 3,
                var name => Array.IndexOf(WordTableBorderElements, name)
            };
            if (index < 0 || index >= count || !seen.Add(index))
            {
                unsupported = true;
                continue;
            }
            if (ReadWordTableBorder(edge, ref unsupported) is { } border)
                borders = borders.With(TextTableBorders.EdgeOrder[index], border);
        }
        return borders.IsEmpty ? null : borders;
    }

    private static TextTableBorder? ReadWordTableBorder(XElement edge, ref bool unsupported)
    {
        if (Attr(edge, "val") is not { } type || !WordTableBorderStyles.TryGetValue(type, out var style))
        {
            unsupported = true;
            return null;
        }
        if (style == TextTableBorderStyle.None) return TextTableBorder.None;
        if (style == TextTableBorderStyle.Nil) return TextTableBorder.Nil;

        string? rawSize = Attr(edge, "sz"), rawColor = Attr(edge, "color");
        int size = rawSize is null ? 4 : OptionalInt(rawSize) ?? 0;
        string? color = HexColor(rawColor);
        unsupported |= size is < 2 or > 96 || rawColor is not (null or "auto") && color is null ||
            Attr(edge, "space") is not (null or "0") ||
            edge.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                attribute.Name.LocalName is not ("val" or "color" or "sz" or "space") &&
                (attribute.Name.LocalName is not ("shadow" or "frame") || attribute.Value is not ("0" or "off" or "false")));
        return new(style, Math.Clamp(size, 2, 96), color);
    }

    private static XElement? WriteWordTableBorders(string element, TextTableBorders? borders)
    {
        if (borders is null or { IsEmpty: true }) return null;
        var output = new XElement(W + element);
        for (int index = 0; index < WordTableBorderElements.Length; index++)
            if (borders[TextTableBorders.EdgeOrder[index]] is { } border)
                output.Add(new XElement(W + WordTableBorderElements[index], new XAttribute(W + "val", WordTableBorderName(border.Style)),
                    border.Visible ? new XAttribute(W + "sz", border.Size) : null,
                    border.Visible ? new XAttribute(W + "color", border.Color is { } color ? ColorValue(color) : "auto") : null));
        return output;
    }
}
