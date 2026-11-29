using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static SlidePicturePath? ReadPictureOutline(XElement properties, XElement geometry)
    {
        var ns = geometry.Name.Namespace;
        if (geometry.Elements().Any(element => element.Name.Namespace != ns || (element.Name.LocalName switch
            {
                "avLst" or "gdLst" or "ahLst" or "cxnLst" => element.HasElements,
                "rect" or "pathLst" => false,
                _ => true
            })) || geometry.Elements(ns + "pathLst").Take(2).ToArray() is not [var paths] ||
            paths.Elements().Take(2).ToArray() is not [var path] || path.Name != ns + "path" ||
            Attr(path, "fill") is not (null or "norm")) return null;

        var extent = Child(Child(properties, "xfrm"), "ext");
        if (!Extent("w", "cx", out long width) || !Extent("h", "cy", out long height)) return null;

        var segments = ImmutableArray.CreateBuilder<SlidePicturePathSegment>();
        foreach (var element in path.Elements())
        {
            if (segments.Count >= SlidePicturePath.MaximumSegments || element.Name.Namespace != ns) return null;
            var points = element.Elements().Take(4).ToArray();
            switch (element.Name.LocalName)
            {
                case "moveTo" when points is [var move] && Point(move, out var start):
                    segments.Add(new(SlidePicturePathCommand.MoveTo, start));
                    break;
                case "lnTo" when points is [var line] && Point(line, out var end):
                    segments.Add(new(SlidePicturePathCommand.LineTo, end));
                    break;
                case "quadBezTo" when points is [var control, var quad] && Point(control, out var knot) && Point(quad, out var quadEnd):
                    segments.Add(new(SlidePicturePathCommand.QuadraticBezierTo, quadEnd, knot));
                    break;
                case "cubicBezTo" when points is [var control1, var control2, var cubic] &&
                    Point(control1, out var first) && Point(control2, out var second) && Point(cubic, out var cubicEnd):
                    segments.Add(new(SlidePicturePathCommand.CubicBezierTo, cubicEnd, first, second));
                    break;
                case "close" when points.Length == 0:
                    segments.Add(new(SlidePicturePathCommand.Close));
                    break;
                default: return null;
            }
        }
        var outline = new SlidePicturePath(width, height, segments.ToImmutable());
        return outline.IsValid() ? outline : null;

        bool Extent(string attribute, string fallback, out long value)
        {
            if (Attr(path, attribute) is { } local)
            {
                if (!Integer(local, out value) || value < 0) return false;
                if (value > 0) return true;
            }
            return Integer(Attr(extent, fallback), out value) && value > 0;
        }

        bool Point(XElement point, out SlidePicturePathPoint value)
        {
            value = default;
            if (point.Name != ns + "pt" || point.HasElements || !Integer(Attr(point, "x"), out long x) ||
                !Integer(Attr(point, "y"), out long y)) return false;
            value = new(x, y);
            return true;
        }

        static bool Integer(string? text, out long value) =>
            long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    private static XElement WritePictureOutline(SlidePicturePath outline) => new(A + "custGeom",
        new XElement(A + "avLst"), new XElement(A + "gdLst"), new XElement(A + "ahLst"), new XElement(A + "cxnLst"),
        new XElement(A + "rect", new XAttribute("l", "l"), new XAttribute("t", "t"),
            new XAttribute("r", "r"), new XAttribute("b", "b")),
        new XElement(A + "pathLst", new XElement(A + "path", new XAttribute("w", outline.Width), new XAttribute("h", outline.Height),
            outline.Segments.Select(Segment))));

    private static XElement Segment(SlidePicturePathSegment segment) => segment.Command switch
    {
        SlidePicturePathCommand.MoveTo => new(A + "moveTo", PathPoint(segment.End)),
        SlidePicturePathCommand.LineTo => new(A + "lnTo", PathPoint(segment.End)),
        SlidePicturePathCommand.QuadraticBezierTo => new(A + "quadBezTo", PathPoint(segment.Control1), PathPoint(segment.End)),
        SlidePicturePathCommand.CubicBezierTo => new(A + "cubicBezTo", PathPoint(segment.Control1), PathPoint(segment.Control2), PathPoint(segment.End)),
        SlidePicturePathCommand.Close => new(A + "close"),
        _ => throw new InvalidDataException("图片轮廓包含未知路径命令。")
    };

    private static XElement PathPoint(SlidePicturePathPoint point) => new(A + "pt", new XAttribute("x", point.X), new XAttribute("y", point.Y));
}
