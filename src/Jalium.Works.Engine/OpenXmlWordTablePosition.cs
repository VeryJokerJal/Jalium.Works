using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static TextTableFloatingPosition? ReadWordTablePosition(XElement? properties, ref bool unsupported)
    {
        if (Child(properties, "tblpPr") is not { HasAttributes: true } element) return null;
        string? horizontal = Attr(element, "horzAnchor"), vertical = Attr(element, "vertAnchor");
        string? xSpec = Attr(element, "tblpXSpec"), ySpec = Attr(element, "tblpYSpec");
        string? overlap = Attr(Child(properties, "tblOverlap"), "val");
        var horizontalReference = Reference(horizontal, TextTablePositionReference.Text);
        var verticalReference = Reference(vertical, TextTablePositionReference.Margin);
        var xAlignment = Alignment(xSpec, true);
        var yAlignment = Alignment(ySpec, false);
        double x = xSpec is null ? Distance("tblpX") : 0;
        double y = ySpec is null ? Distance("tblpY") : 0;
        // Word uses one twip as a zero offset for this anchor combination.
        if (horizontalReference == TextTablePositionReference.Text && verticalReference != TextTablePositionReference.Text &&
            xAlignment == TextTablePositionAlignment.Offset && yAlignment == TextTablePositionAlignment.Offset)
        {
            if (x == .05 && y == 0) x = 0;
            else if (x == 0 && y == .05) y = 0;
        }
        var position = new TextTableFloatingPosition(Horizontal: horizontalReference, Vertical: verticalReference,
            X: x, Y: y, HorizontalAlignment: xAlignment, VerticalAlignment: yAlignment, DistanceLeft: Distance("leftFromText"),
            DistanceTop: Distance("topFromText"), DistanceRight: Distance("rightFromText"), DistanceBottom: Distance("bottomFromText"),
            AllowOverlap: overlap != "never");
        unsupported |= overlap is not (null or "overlap" or "never") || !position.IsValid;
        return position.IsValid ? position : null;

        double Distance(string name) => Attr(element, name) is { } value ? ReadWordWidthPoints(value) : 0;

        static TextTablePositionReference Reference(string? value, TextTablePositionReference fallback) => value switch
        {
            null => fallback,
            "text" => TextTablePositionReference.Text,
            "margin" => TextTablePositionReference.Margin,
            "page" => TextTablePositionReference.Page,
            _ => (TextTablePositionReference)(-1)
        };

        static TextTablePositionAlignment Alignment(string? value, bool horizontal) => value switch
        {
            null => TextTablePositionAlignment.Offset,
            "left" when horizontal => TextTablePositionAlignment.Start,
            "right" when horizontal => TextTablePositionAlignment.End,
            "top" when !horizontal => TextTablePositionAlignment.Start,
            "bottom" when !horizontal => TextTablePositionAlignment.End,
            "inline" when !horizontal => TextTablePositionAlignment.Inline,
            "center" => TextTablePositionAlignment.Center,
            "inside" => TextTablePositionAlignment.Inside,
            "outside" => TextTablePositionAlignment.Outside,
            _ => (TextTablePositionAlignment)(-1)
        };
    }

    private static IEnumerable<XElement> WriteWordTablePosition(TextTableFloatingPosition? position)
    {
        if (position is null) yield break;
        var x = position.X;
        if (position is { Horizontal: TextTablePositionReference.Text, Vertical: not TextTablePositionReference.Text,
                HorizontalAlignment: TextTablePositionAlignment.Offset, VerticalAlignment: TextTablePositionAlignment.Offset,
                X: 0, Y: 0 })
            x = .05;
        yield return new(W + "tblpPr", new XAttribute(W + "horzAnchor", Reference(position.Horizontal)),
            new XAttribute(W + "vertAnchor", Reference(position.Vertical)),
            Axis("tblpX", x, position.HorizontalAlignment, "left", "right"),
            Axis("tblpY", position.Y, position.VerticalAlignment, "top", "bottom"),
            TwipAttribute("leftFromText", position.DistanceLeft), TwipAttribute("topFromText", position.DistanceTop),
            TwipAttribute("rightFromText", position.DistanceRight), TwipAttribute("bottomFromText", position.DistanceBottom));
        if (!position.AllowOverlap) yield return new(W + "tblOverlap", new XAttribute(W + "val", "never"));

        static string Reference(TextTablePositionReference reference) => reference switch
        {
            TextTablePositionReference.Page => "page",
            TextTablePositionReference.Margin => "margin",
            _ => "text"
        };

        static XAttribute Axis(string name, double offset, TextTablePositionAlignment alignment, string start, string end) =>
            alignment == TextTablePositionAlignment.Offset ? TwipAttribute(name, offset)! :
                new XAttribute(W + (name + "Spec"), alignment switch
                {
                    TextTablePositionAlignment.Start => start,
                    TextTablePositionAlignment.End => end,
                    TextTablePositionAlignment.Inside => "inside",
                    TextTablePositionAlignment.Outside => "outside",
                    TextTablePositionAlignment.Inline => "inline",
                    _ => "center"
                });
    }
}
