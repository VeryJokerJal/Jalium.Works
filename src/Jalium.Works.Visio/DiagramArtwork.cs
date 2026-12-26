using System.Globalization;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Visio;

internal sealed record DiagramCaption(string Text, DiagramBounds Box, string Ink, double Size, bool Bold, bool Truncated)
{
    internal static DiagramCaption Fit(string value, DiagramBounds box, string ink, double size, bool bold = false)
    {
        var paragraphs = value.ReplaceLineEndings("\n").Replace("\t", "    ", StringComparison.Ordinal).Split('\n');
        double minimum = Math.Min(8, size);
        for (double font = size; ; font = Math.Max(minimum, font - 1))
        {
            var lines = new List<string>();
            int limit = Math.Max(1, (int)(box.Height / (font * 1.35)));
            double columns = box.Width / font;
            bool truncated = false;
            foreach (var paragraph in paragraphs)
            {
                var buffer = new StringBuilder();
                double width = 0;
                var cursor = StringInfo.GetTextElementEnumerator(paragraph);
                while (cursor.MoveNext())
                {
                    var grapheme = cursor.GetTextElement();
                    double advance = DiagramDrawing.Measure(grapheme);
                    if (width > 0 && width + advance > columns)
                    {
                        lines.Add(buffer.ToString());
                        buffer.Clear();
                        width = 0;
                        if (lines.Count == limit) { truncated = true; break; }
                    }
                    buffer.Append(grapheme);
                    width += advance;
                }
                if (lines.Count == limit) { truncated = true; break; }
                lines.Add(buffer.ToString());
            }
            if (truncated && font > minimum) continue;
            if (truncated)
            {
                var last = lines[^1];
                var starts = StringInfo.ParseCombiningCharacters(last);
                int end = starts.Length;
                double remaining = DiagramDrawing.Measure(last);
                while (end > 0 && remaining + 1 > columns)
                {
                    var start = starts[--end];
                    remaining -= DiagramDrawing.Measure(last[start..]);
                    last = last[..start];
                }
                lines[^1] = last + "…";
            }
            return new(string.Join('\n', lines), box, ink, font, bold, truncated);
        }
    }
}

internal sealed record DiagramArtwork(Guid Id, string Title, DiagramPoint Offset, FixedPathSegment[] Outline, string? Fill,
    string Stroke, FixedPathSegment[] Detail, bool IsLine, DiagramCaption[] Labels)
{
    internal static IEnumerable<DiagramArtwork> Build(DiagramScene scene, CancellationToken token = default)
    {
        foreach (var figure in scene.Figures.Where(f => f.Shape.IsContainer))
            yield return Shape(figure);
        foreach (var route in scene.Routes)
        {
            token.ThrowIfCancellationRequested();
            yield return Edge(route, scene.Page);
        }
        foreach (var figure in scene.Figures.Where(f => !f.Shape.IsContainer))
        {
            token.ThrowIfCancellationRequested();
            yield return Shape(figure);
        }
    }

    internal static DiagramArtwork Shape(DiagramFigure figure)
    {
        var glyph = DiagramDrawing.Shape(figure);
        var label = figure.Shape.Label;
        DiagramCaption[] captions = [];
        if (label.Length > 0)
        {
            if (figure.Master.Symbol == DiagramSymbol.Package)
            {
                var parts = label.ReplaceLineEndings("\n").Split('\n', 2);
                var b = figure.Bounds;
                var name = DiagramCaption.Fit(parts[0], new(b.Width * .05, 0, b.Width * .9, b.Height * .36), figure.Ink, 14, true);
                captions = parts.Length == 1 ? [name] : [name, DiagramCaption.Fit(parts[1],
                    new(b.Width * .05, b.Height * .36, b.Width * .9, b.Height * .64), figure.Ink, 12)];
            }
            else captions = [DiagramCaption.Fit(label, glyph.LabelBox, figure.Ink, 14)];
        }
        return new(figure.Shape.Id, label, new(figure.Bounds.X, figure.Bounds.Y), glyph.Outline, figure.Fill,
            figure.Stroke, glyph.Detail, false, captions);
    }

    internal static DiagramArtwork Edge(DiagramRoute route, DiagramPage page)
    {
        var edge = route.Connector;
        var path = DiagramDrawing.Connection(route);
        var box = path.LabelBox;
        double width = Math.Min(box.Width, page.Width);
        box = box with
        {
            X = Math.Clamp(box.X, 0, page.Width - width),
            Y = Math.Clamp(box.Y, 0, page.Height - box.Height),
            Width = width
        };
        DiagramCaption[] captions = string.IsNullOrEmpty(edge.Label) ? [] :
            [DiagramCaption.Fit(edge.Label, box, "#425568", 12)];
        return new(edge.Id, edge.Label, default, path.Line, null, edge.Stroke, path.Arrow, true, captions);
    }
}
