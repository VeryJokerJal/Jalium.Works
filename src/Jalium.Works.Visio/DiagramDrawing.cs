using System.Globalization;
using System.Numerics;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Visio;

/// <summary>Local geometry shared by the Jalium template, SVG and fixed-page renderer.</summary>
internal sealed record DiagramGlyph(FixedPathSegment[] Outline, FixedPathSegment[] Detail, DiagramBounds LabelBox);
internal sealed record DiagramLine(FixedPathSegment[] Line, FixedPathSegment[] Arrow, DiagramBounds LabelBox);

internal static class DiagramDrawing
{
    internal static DiagramGlyph Shape(DiagramFigure figure)
    {
        float w = (float)figure.Bounds.Width, h = (float)figure.Bounds.Height;
        var rect = FixedPageRect.Create(w, h);
        float x = w / 2, y = h / 2;
        float pad = Math.Min(9, Math.Min(w, h) / 6);
        float slant = Math.Min(12, w / 6), curl = Math.Min(5, h / 8);
        float cap = Math.Min(10, h / 5);
        var label = new DiagramBounds(pad, pad / 2, w - 2 * pad, h - pad);
        FixedPathSegment[] body, detail = [];
        switch (figure.Master.Symbol)
        {
            case DiagramSymbol.Terminator:
                body = FixedPageShapes.RoundedRectangle(rect, y, y);
                label = new(w * .12, h * .11, w * .76, h * .78);
                break;
            case DiagramSymbol.Ellipse:
                body = GraphicsSlideReader.Ellipse(0, 0, w, h);
                label = new(w * .14, h * .17, w * .72, h * .66);
                break;
            case DiagramSymbol.Decision:
                body = [Move(x, 0), Line(w, y), Line(x, h), Line(0, y), Close(x, 0)];
                label = new(.19 * w, .33 * h, .62 * w, .34 * h);
                break;
            case DiagramSymbol.Data:
                body = [Move(slant, 0), Line(w, 0), Line(w - slant, h), Line(0, h), Close(slant, 0)];
                label = new(slant + pad / 2, pad / 2, w - 2 * slant - pad, h - pad);
                break;
            case DiagramSymbol.Document:
                body = [Move(0, 0), Line(w, 0), Line(w, h - curl),
                    Curve(.61f * w, h - 4 * curl, .39f * w, h + 2 * curl, 0, h - curl), Close(0, 0)];
                label = label with { Height = label.Height - 2 * curl };
                break;
            case DiagramSymbol.Database:
                body = [Move(0, cap), Curve(0, -cap / 3, w, -cap / 3, w, cap),
                    Line(w, h - cap), Curve(w, h + cap / 3, 0, h + cap / 3, 0, h - cap), Close(0, cap)];
                detail = [Move(0, cap), Curve(0, cap * 2.333333f, w, cap * 2.333333f, w, cap)];
                label = label with { Y = 2 * cap, Height = h - 3 * cap };
                break;
            case DiagramSymbol.Note:
                float fold = Math.Min(18, Math.Min(w, h) / 4);
                body = [Move(0, 0), Line(w - fold, 0), Line(w, fold), Line(w, h), Line(0, h), Close(0, 0)];
                detail = [Move(w - fold, 0), Line(w - fold, fold), Line(w, fold)];
                label = label with { Y = fold, Height = h - fold - pad / 2 };
                break;
            case DiagramSymbol.Person:
                float unit = Math.Min(1, Math.Min(w / 110, h / 40));
                body = FixedPageShapes.RoundedRectangle(rect, 9, 9);
                detail = [.. GraphicsSlideReader.Ellipse(16 * unit, y - 10 * unit, 24 * unit, y - 2 * unit),
                    Move(12 * unit, y + 9 * unit), Curve(12 * unit, y - 1 * unit, 28 * unit, y - 1 * unit, 28 * unit, y + 9 * unit)];
                label = label with { X = 33 * unit, Width = w - 36 * unit - pad / 2 };
                break;
            case DiagramSymbol.Server:
                float gap = Math.Min(9, Math.Min(w, h) / 5);
                body = FixedPageShapes.RoundedRectangle(rect, 6, 6);
                detail = [Move(0, 2 * gap), Line(w, 2 * gap), Move(gap, gap), Line(1.4f * gap, gap),
                    Move(2 * gap, gap), Line(2.4f * gap, gap), Move(w - 3.5f * gap, gap), Line(w - gap, gap)];
                label = label with { Y = 2 * gap, Height = h - 2 * gap };
                break;
            case DiagramSymbol.Package:
                body = FixedPageShapes.Rectangle(rect);
                detail = [Move(0, h * .36f), Line(w, h * .36f)];
                break;
            case DiagramSymbol.Rectangle:
                body = FixedPageShapes.Rectangle(rect);
                break;
            default:
                body = FixedPageShapes.RoundedRectangle(rect, 8, 8);
                break;
        }
        return new(body, detail, label);
    }

    internal static DiagramLine Connection(DiagramRoute route)
    {
        var points = route.Points;
        var line = new List<FixedPathSegment> { new(FixedPathVerb.Move, Point(points[0])) };
        int jump = 0;
        for (int i = 1; i < points.Length; i++)
        {
            var a = points[i - 1];
            var b = points[i];
            var direction = Direction(a, b);
            var normal = a.Y == b.Y ? new Vector2(0, -6) : new Vector2(6, 0);
            while (jump < route.Crossings.Length)
            {
                var cross = route.Crossings[jump];
                if (!(a.X == b.X && cross.X == a.X && (a.Y - cross.Y) * (b.Y - cross.Y) < 0 ||
                    a.Y == b.Y && cross.Y == a.Y && (a.X - cross.X) * (b.X - cross.X) < 0)) break;
                var center = Point(cross);
                var start = center - 4 * direction;
                var end = center + 4 * direction;
                line.Add(new(FixedPathVerb.Line, start));
                line.Add(new(FixedPathVerb.Cubic, end, start + normal, end + normal));
                jump++;
            }
            line.Add(new(FixedPathVerb.Line, Point(b)));
        }

        FixedPathSegment[] arrow = [];
        if (route.Connector.Arrow && points.Length >= 2)
        {
            var head = Point(points[^1]);
            var direction = Direction(points[^2], points[^1]);
            float size = (float)Math.Min(8, points[^2].Distance(points[^1]) * .85);
            var tip = head - direction * size;
            var side = new Vector2(-direction.Y, direction.X) * (.46f * size);
            arrow = [new(FixedPathVerb.Move, head), new(FixedPathVerb.Line, tip + side),
                new(FixedPathVerb.Line, tip - side), new(FixedPathVerb.Close, head)];
        }
        double width = Math.Clamp(Measure(route.Connector.Label) * 12 + 14, 23, 168);
        return new([.. line], arrow, new(route.LabelPoint.X - width / 2, route.LabelPoint.Y - 10, width, 20));

        static Vector2 Point(DiagramPoint p) => new((float)p.X, (float)p.Y);
        static Vector2 Direction(DiagramPoint a, DiagramPoint b) => new(Math.Sign(b.X - a.X), Math.Sign(b.Y - a.Y));
    }

    internal static string Data(FixedPathSegment[] path, double zoom = 1, double left = 0, double top = 0)
    {
        var data = new StringBuilder();
        foreach (var item in path)
        {
            data.Append(item.Verb switch { FixedPathVerb.Move => 'M', FixedPathVerb.Line => 'L', FixedPathVerb.Close => 'Z', _ => 'C' });
            if (item.Verb == FixedPathVerb.Close) continue;
            if (item.Verb == FixedPathVerb.Cubic)
            {
                Write(item.Control1);
                Write(item.Control2);
            }
            Write(item.End);
        }
        return data.ToString();

        void Write(Vector2 point) => data.Append(CultureInfo.InvariantCulture, $" {(point.X - left) * zoom:0.###},{(point.Y - top) * zoom:0.###} ");
    }

    internal static double Measure(string value)
    {
        double width = 0;
        foreach (var rune in value.EnumerateRunes())
            width += rune.IsAscii ? char.IsWhiteSpace((char)rune.Value) ? .33 : .6 : 1;
        return width;
    }

    private static FixedPathSegment Move(float x, float y) => new(FixedPathVerb.Move, new(x, y));
    private static FixedPathSegment Line(float x, float y) => new(FixedPathVerb.Line, new(x, y));
    private static FixedPathSegment Close(float x, float y) => new(FixedPathVerb.Close, new(x, y));
    private static FixedPathSegment Curve(float ax, float ay, float bx, float by, float x, float y) =>
        new(FixedPathVerb.Cubic, new(x, y), new(ax, ay), new(bx, by));
}
