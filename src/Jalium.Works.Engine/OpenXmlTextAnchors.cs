using System.Globalization;
using System.Numerics;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static TextPictureAnchor? ReadWordPictureAnchor(XElement element, out bool approximate)
    {
        approximate = true;
        var wrap = element.Elements().FirstOrDefault(child => child.Name.LocalName is
            "wrapSquare" or "wrapTopAndBottom" or "wrapNone" or "wrapTight" or "wrapThrough");
        if (wrap is null) return null;

        var horizontal = Child(element, "positionH");
        var vertical = Child(element, "positionV");
        bool simple = Enabled(element, "simplePos");
        var horizontalBase = simple ? TextPictureHorizontalReference.Page : Attr(horizontal, "relativeFrom") switch
        {
            "page" => TextPictureHorizontalReference.Page,
            "margin" => TextPictureHorizontalReference.Margin,
            "column" => TextPictureHorizontalReference.Column,
            "character" => TextPictureHorizontalReference.Character,
            _ => (TextPictureHorizontalReference)(-1)
        };
        var verticalBase = simple ? TextPictureVerticalReference.Page : Attr(vertical, "relativeFrom") switch
        {
            "page" => TextPictureVerticalReference.Page,
            "margin" => TextPictureVerticalReference.Margin,
            "paragraph" => TextPictureVerticalReference.Paragraph,
            "line" => TextPictureVerticalReference.Line,
            _ => (TextPictureVerticalReference)(-1)
        };
        var x = ReadPosition(horizontal, horizontalAxis: true);
        var y = ReadPosition(vertical, horizontalAxis: false);
        if (simple)
        {
            var point = Child(element, "simplePos");
            x = (TextPictureAlignment.Offset, Number(Attr(point, "x"), double.NaN) / EmuPerPoint);
            y = (TextPictureAlignment.Offset, Number(Attr(point, "y"), double.NaN) / EmuPerPoint);
        }

        var side = (Attr(wrap, "wrapText")) switch
        {
            "left" => TextPictureWrapSide.Left,
            "right" => TextPictureWrapSide.Right,
            "largest" => TextPictureWrapSide.Largest,
            _ => TextPictureWrapSide.Both
        };
        var contour = ReadWordWrapContour(Child(wrap, "wrapPolygon"));
        var mode = wrap.Name.LocalName switch
        {
            "wrapTight" when contour is not null => TextPictureWrap.Tight,
            "wrapThrough" when contour is not null => TextPictureWrap.Through,
            "wrapTopAndBottom" => TextPictureWrap.TopAndBottom,
            "wrapNone" => Enabled(element, "behindDoc") ? TextPictureWrap.BehindText : TextPictureWrap.InFrontOfText,
            _ => TextPictureWrap.Square
        };
        uint.TryParse(Attr(element, "relativeHeight"), NumberStyles.None, CultureInfo.InvariantCulture, out uint layer);
        var anchor = new TextPictureAnchor(horizontalBase, verticalBase, x.Offset, y.Offset, x.Alignment, y.Alignment, mode, side,
            Distance("distL"), Distance("distT"), Distance("distR"), Distance("distB"), Enabled(element, "locked"),
            Enabled(element, "allowOverlap"), Enabled(element, "layoutInCell"), layer) { Contour = contour };
        if (!anchor.IsValid) return null;

        approximate = ((wrap.Name.LocalName is "wrapTight" or "wrapThrough") && contour is null) ||
            Attr(wrap, "wrapText") is not (null or "bothSides" or "left" or "right" or "largest") ||
            Child(element, "effectExtent")?.Attributes().Any(attribute => attribute.Name.LocalName is "l" or "t" or "r" or "b"
                && Number(attribute.Value) != 0) == true ||
            Child(wrap, "effectExtent")?.Attributes().Any(attribute => attribute.Name.LocalName is "l" or "t" or "r" or "b"
                && Number(attribute.Value) != 0) == true ||
            element.Elements().Any(child => child.Name.LocalName is "sizeRelH" or "sizeRelV");
        return anchor;

        double Distance(string name) => Number(Attr(wrap, name) ?? Attr(element, name), 0) / EmuPerPoint;

        static bool Enabled(XElement source, string name) => Attr(source, name) is "1" or "true";

        static (TextPictureAlignment Alignment, double Offset) ReadPosition(XElement? source, bool horizontalAxis) =>
            Child(source, "align")?.Value.Trim() switch
            {
                "left" when horizontalAxis => (TextPictureAlignment.Start, 0),
                "top" when !horizontalAxis => (TextPictureAlignment.Start, 0),
                "center" => (TextPictureAlignment.Center, 0),
                "right" when horizontalAxis => (TextPictureAlignment.End, 0),
                "bottom" when !horizontalAxis => (TextPictureAlignment.End, 0),
                null => (TextPictureAlignment.Offset, Number(Child(source, "posOffset")?.Value, double.NaN) / EmuPerPoint),
                _ => (TextPictureAlignment.Offset, double.NaN)
            };
    }

    private static TextPictureContour? ReadWordWrapContour(XElement? polygon)
    {
        if (polygon is null) return null;
        var points = new List<Vector2>();
        foreach (var node in polygon.Elements())
        {
            if (node.Name.LocalName != (points.Count == 0 ? "start" : "lineTo") ||
                points.Count >= TextPictureContour.MaximumSegments ||
                !int.TryParse(Attr(node, "x"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) ||
                !int.TryParse(Attr(node, "y"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int y))
                return null;
            points.Add(new(x, y));
        }
        if (points.Count < 3) return null;
        if (points[^1] == points[0]) points.RemoveAt(points.Count - 1);
        return TextPictureContour.FromDrawingPath(TextPictureContour.Polygon(points), Matrix3x2.Identity,
            edited: Attr(polygon, "edited") is "1" or "true");
    }

    private static XElement WriteWordWrapContour(TextPictureContour contour)
    {
        // Word's 21600-unit polygon can represent multiple loops by retracing the connecting edges.
        var loops = contour.Flatten(Matrix3x2.CreateScale(288f / TextPictureContour.CoordinateSize), forWordPolygon: true);
        if (loops.Count == 0)
            loops = TextPictureContour.Rectangle.Flatten(Matrix3x2.Identity);
        var start = loops[0].Points[0];
        var polygon = new XElement(WordDrawing + "wrapPolygon", new XAttribute("edited", contour.Edited ? 1 : 0), Point("start", start));
        foreach (var loop in loops)
        {
            var points = loop.Points;
            bool disconnected = points[0] != start;
            if (disconnected) polygon.Add(Point("lineTo", points[0]));
            for (int i = 1; i < points.Count; i++) polygon.Add(Point("lineTo", points[i]));
            if (points[^1] != points[0]) polygon.Add(Point("lineTo", points[0]));
            if (disconnected) polygon.Add(Point("lineTo", start));
        }
        while (polygon.Elements().Count() < 3) polygon.Add(Point("lineTo", start));
        return polygon;

        static XElement Point(string verb, Vector2 p) => new(WordDrawing + verb,
            new XAttribute("x", (int)MathF.Round(p.X)), new XAttribute("y", (int)MathF.Round(p.Y)));
    }

    private static XElement WriteWordPictureAnchor(TextPictureAnchor anchor, XElement extent, object[] properties)
    {
        string horizontal = anchor.Horizontal switch
        {
            TextPictureHorizontalReference.Page => "page",
            TextPictureHorizontalReference.Margin => "margin",
            TextPictureHorizontalReference.Character => "character",
            _ => "column"
        };
        string vertical = anchor.Vertical switch
        {
            TextPictureVerticalReference.Page => "page",
            TextPictureVerticalReference.Margin => "margin",
            TextPictureVerticalReference.Line => "line",
            _ => "paragraph"
        };
        string side = anchor.WrapSide switch
        {
            TextPictureWrapSide.Left => "left",
            TextPictureWrapSide.Right => "right",
            TextPictureWrapSide.Largest => "largest",
            _ => "bothSides"
        };
        var wrap = anchor.Wrap switch
        {
            TextPictureWrap.Square => new XElement(WordDrawing + "wrapSquare", new XAttribute("wrapText", side)),
            TextPictureWrap.Tight or TextPictureWrap.Through => new XElement(
                WordDrawing + (anchor.Wrap == TextPictureWrap.Tight ? "wrapTight" : "wrapThrough"),
                new XAttribute("wrapText", side), WriteWordWrapContour(anchor.Contour ?? TextPictureContour.Rectangle)),
            TextPictureWrap.TopAndBottom => new XElement(WordDrawing + "wrapTopAndBottom"),
            _ => new XElement(WordDrawing + "wrapNone")
        };
        return new XElement(WordDrawing + "anchor", new XAttribute("distL", Emu(anchor.DistanceLeft)),
            new XAttribute("distT", Emu(anchor.DistanceTop)), new XAttribute("distR", Emu(anchor.DistanceRight)),
            new XAttribute("distB", Emu(anchor.DistanceBottom)), new XAttribute("simplePos", 0),
            new XAttribute("relativeHeight", anchor.ZOrder), new XAttribute("behindDoc", anchor.Wrap == TextPictureWrap.BehindText ? 1 : 0),
            new XAttribute("locked", anchor.Locked ? 1 : 0), new XAttribute("layoutInCell", anchor.LayoutInCell ? 1 : 0),
            new XAttribute("allowOverlap", anchor.AllowOverlap ? 1 : 0),
            new XElement(WordDrawing + "simplePos", new XAttribute("x", 0), new XAttribute("y", 0)),
            Position("positionH", horizontal, anchor.HorizontalAlignment, anchor.X, "left", "right"),
            Position("positionV", vertical, anchor.VerticalAlignment, anchor.Y, "top", "bottom"), extent, wrap, properties);

        static XElement Position(string name, string reference, TextPictureAlignment alignment, double offset, string start, string end)
            => new(WordDrawing + name, new XAttribute("relativeFrom", reference), alignment == TextPictureAlignment.Offset
                ? new XElement(WordDrawing + "posOffset", Emu(offset))
                : new XElement(WordDrawing + "align", alignment == TextPictureAlignment.Start ? start : alignment == TextPictureAlignment.End ? end : "center"));
    }
}
