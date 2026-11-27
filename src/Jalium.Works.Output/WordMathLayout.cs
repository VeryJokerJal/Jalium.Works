using System.Numerics;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal readonly record struct SlideEquationMetrics(double Width, double Above, double Below);

    internal static SlideEquationMetrics MeasureSlideEquation(MathExpression expression, double points, bool display)
    {
        using var renderer = EquationPreviewRenderer();
        return renderer.MeasureSlideEquation(expression, (float)points * (display ? 1.2f : 1));
    }

    internal static byte[] RenderSlideEquation(MathExpression expression, double points, bool display, uint argb)
    {
        using var renderer = EquationPreviewRenderer();
        return renderer.RenderSlideEquation(expression, (float)points * (display ? 1.2f : 1), argb);
    }

    internal static byte[] RenderEquationPreview(MathExpression expression, double points = 21, double maximumWidth = 360, double padding = 6)
    {
        using var renderer = EquationPreviewRenderer();
        return renderer.RenderMathPreview(expression, (float)points, (float)maximumWidth, (float)padding);
    }

    private static PageRenderer EquationPreviewRenderer() => new(new DocumentSnapshot(0,
        new TextDocument(Guid.NewGuid(), [TextParagraph.Create()], new PageSetup())), CancellationToken.None);

    private sealed partial class PageRenderer
    {
        private sealed record MathBox(float Width, float Above, float Below, MathToken? Token = null,
            IReadOnlyList<PlacedMath>? Children = null, IReadOnlyList<MathRule>? Rules = null);
        private sealed record MathToken(string Text, PageTextFont Font, uint? Ink = null);
        private readonly record struct MathRule(Vector2 Start, Vector2 End, float Width);
        private readonly record struct PlacedMath(MathBox Box, float X, float Baseline);
        private sealed record InlineEquation(MathBox Box, uint Ink, float Scale = 1)
        {
            internal float Width => Box.Width * Scale;
            internal float Above => Box.Above * Scale;
            internal float Below => Box.Below * Scale;
            internal InlineEquation Fit(float width, float height) => this with
            {
                Scale = Math.Min(1, Math.Min(width / Math.Max(1, Box.Width), height / Math.Max(1, Box.Above + Box.Below)))
            };
        }

        internal byte[] RenderMathPreview(MathExpression expression, float points, float maxWidth, float padding)
        {
            var equation = new InlineEquation(MathLayout(expression, points), 0xff1c3028).Fit(maxWidth, 145);
            return RenderEquationImage(equation, padding, 2);
        }

        internal SlideEquationMetrics MeasureSlideEquation(MathExpression expression, float points)
        {
            var box = MathLayout(expression, points);
            return new(box.Width, box.Above, box.Below);
        }

        internal byte[] RenderSlideEquation(MathExpression expression, float points, uint ink)
        {
            var equation = new InlineEquation(MathLayout(expression, points), ink);
            float scale = Math.Min(2, 1_800 / (Math.Max(equation.Width, equation.Above + equation.Below) + 4));
            return RenderEquationImage(equation, 2, scale);
        }

        private byte[] RenderEquationImage(InlineEquation equation, float padding, float scale)
        {
            int pixelWidth = Math.Max(1, (int)Math.Ceiling(scale * (equation.Width + padding * 2)));
            int pixelHeight = Math.Max(1, (int)Math.Ceiling(scale * (equation.Above + equation.Below + padding * 2)));
            double width = pixelWidth / (double)scale, height = pixelHeight / (double)scale;
            var receipt = new PngPageReceipt(snapshot.Revision, 1, 72 * scale, pixelWidth, pixelHeight,
                new(0, 0, width, height), PngBackground.Transparent);
            using var raster = new ManagedPageRaster(receipt, width, height, FixedPageColor.Transparent, token);
            var canvas = new RasterPageCanvas(raster);
            DrawEquation(canvas, equation, padding, padding + equation.Above);
            raster.VerifyState();
            var surface = new FixedRasterSurface(pixelWidth, pixelHeight);
            raster.DrawTile(surface, Matrix3x2.CreateScale(scale), token);
            return PngPageWriter.EncodeRgba(pixelWidth, pixelHeight, surface.Pixels);
        }

        private InlineEquation EquationLayout(TextPiece piece) => piece.Equation is { } equation
            ? new(MathLayout(equation.Expression, piece.Points * (equation.Display ? 1.2f : 1)), piece.Color)
            : ControlLayout(piece);

        private InlineEquation ControlLayout(TextPiece piece)
        {
            var control = piece.ContentControl!;
            uint ink = control.HasValue ? piece.Color : 0xff62766e;
            var lines = new List<MathBox>();
            var line = new List<MathBox>();
            var runs = control.Kind == TextControlKind.RichText && control.HasValue && !control.RichRuns.IsEmpty
                ? control.RichRuns : [new TextRun(control.DisplayText())];
            foreach (var run in runs)
            {
                bool bold = run.Format.Bold || piece.Bold, italic = run.Format.Italic || !control.HasValue;
                float points = (float?)run.Format.PointSize ?? piece.Points;
                var style = new TextPiece(run.Text, run.Format.Font ?? piece.Family, points,
                    FixedPageColor.Parse(run.Format.Color, ink), bold, italic);
                string[] segments = run.Text.ReplaceLineEndings("\n").Split('\n');
                for (int index = 0; index < segments.Length; index++)
                {
                    if (index != 0) { lines.Add(Row(line)); line.Clear(); }
                    string text = segments[index].Replace('\t', ' ');
                    if (text.Length == 0) continue;
                    var font = Font(style, text);
                    var metrics = font.Metrics;
                    line.Add(new(font.MeasureText(text), -metrics.Ascent, metrics.Descent, new MathToken(text, font, style.Color)));
                }
            }
            lines.Add(Row(line));
            var children = new List<PlacedMath>(lines.Count);
            float baseline = 0, previousBelow = 0;
            foreach (var item in lines)
            {
                if (children.Count != 0) baseline += previousBelow + item.Above + piece.Points * .12f;
                children.Add(new(item, 0, baseline));
                previousBelow = item.Below;
            }
            return new(Compose(lines.Max(item => item.Width), children), ink);
        }

        private MathBox MathLayout(MathExpression expression, float points)
        {
            float script = Math.Max(2.5f, points * .69f);
            float stroke = Math.Max(.36f, points * .055f);
            switch (expression)
            {
                case MathAtom atom:
                    return MathText(atom.Text, atom.Style, points);
                case MathPreserved:
                    return MathText("□", MathAtomStyle.Upright, points);
                case MathGroup group:
                    return Row(group.Items.Select(child => MathLayout(child, points)));
                case MathFraction fraction:
                {
                    float axis = -points * .24f, gap = points * .14f, pad = points * .19f;
                    var numerator = MathLayout(fraction.Numerator, points * .86f);
                    var denominator = MathLayout(fraction.Denominator, points * .86f);
                    float width = Math.Max(numerator.Width, denominator.Width) + 2 * pad;
                    return Compose(width,
                        [new(numerator, (width - numerator.Width) / 2, axis - gap - numerator.Below),
                         new(denominator, (width - denominator.Width) / 2, axis + gap + denominator.Above)],
                        [new(new(pad / 3, axis), new(width - pad / 3, axis), stroke)]);
                }
                case MathRadical radical:
                {
                    var body = MathLayout(radical.Radicand, points);
                    var degree = radical.Degree is { } root ? MathLayout(root, script * .84f) : null;
                    float lead = Math.Max(0, (degree?.Width ?? 0) - points * .28f);
                    float sign = points * .62f, length = lead + sign + body.Width + stroke;
                    float top = -body.Above - points * .10f;
                    var content = new List<PlacedMath> { new(body, lead + sign, 0) };
                    if (degree is not null) content.Add(new(degree, 0, Math.Min(-points * .34f, top + degree.Above)));
                    Vector2[] vertices = [new(lead, -points * .13f), new(lead + sign * .22f, -points * .22f),
                        new(lead + sign * .48f, body.Below * .54f), new(lead + sign, top), new(length, top)];
                    return Compose(length, content, vertices.Zip(vertices.Skip(1), (first, next) => new MathRule(first, next, stroke)).ToArray());
                }
                case MathScripts symbols:
                {
                    var basis = MathLayout(symbols.Base, points);
                    var content = new List<PlacedMath> { new(basis, 0, 0) };
                    var sub = symbols.Subscript is { } lower ? MathLayout(lower, script) : null;
                    var sup = symbols.Superscript is { } upper ? MathLayout(upper, script) : null;
                    float offset = basis.Width + points * .045f;
                    float lowerY = Math.Max(points * .34f, basis.Below + (sub?.Above ?? 0) * .55f);
                    if (sub is not null) content.Add(new(sub, offset, lowerY));
                    if (sup is not null)
                    {
                        float top = -Math.Max(points * .49f, basis.Above * .72f);
                        if (sub is not null) top = Math.Min(top, lowerY - sub.Above - sup.Below - points * .09f);
                        content.Add(new(sup, offset, top));
                    }
                    return Compose(offset + Math.Max(sub?.Width ?? 0, sup?.Width ?? 0), content);
                }
                case MathLimits limits:
                {
                    var basis = MathLayout(limits.Base, points);
                    var lower = limits.Lower is { } sub ? MathLayout(sub, script) : null;
                    var upper = limits.Upper is { } sup ? MathLayout(sup, script) : null;
                    float width = Math.Max(basis.Width, Math.Max(lower?.Width ?? 0, upper?.Width ?? 0));
                    var content = new List<PlacedMath> { new(basis, (width - basis.Width) / 2, 0) };
                    if (lower is not null) content.Add(new(lower, (width - lower.Width) / 2, basis.Below + lower.Above + points * .10f));
                    if (upper is not null) content.Add(new(upper, (width - upper.Width) / 2, -basis.Above - upper.Below - points * .10f));
                    return Compose(width, content);
                }
                case MathFence fence:
                {
                    var inner = MathLayout(fence.Body, points);
                    float lead = fence.Opening.Length == 0 ? 0 : points * .36f;
                    float trail = fence.Closing.Length == 0 ? 0 : points * .36f;
                    float top = -Math.Max(points * .72f, inner.Above) - stroke;
                    float bottom = Math.Max(points * .19f, inner.Below) + stroke;
                    var rules = FenceRules(fence.Opening, 0, lead, top, bottom, stroke)
                        .Concat(FenceRules(fence.Closing, lead + inner.Width, trail, top, bottom, stroke)).ToArray();
                    return Compose(lead + inner.Width + trail, [new(inner, lead, 0)], rules);
                }
                case MathMatrix matrix:
                {
                    var cells = matrix.Rows.Select(row => row.Cells.Select(cell => MathLayout(cell, points * .92f)).ToArray()).ToArray();
                    float[] widths = Enumerable.Range(0, cells[0].Length).Select(column => cells.Max(row => row[column].Width)).ToArray();
                    float gap = points * .58f, leading = points * .16f;
                    float totalHeight = cells.Sum(row => row.Max(cell => cell.Above) + row.Max(cell => cell.Below)) + leading * (cells.Length - 1);
                    float top = -totalHeight / 2 - points * .22f;
                    var content = new List<PlacedMath>(cells.Length * widths.Length);
                    foreach (var row in cells)
                    {
                        float x = 0, baseline = top + row.Max(cell => cell.Above);
                        for (int column = 0; column < widths.Length; column++)
                        {
                            var cell = row[column];
                            content.Add(new(cell, x + (widths[column] - cell.Width) / 2, baseline));
                            x += widths[column] + gap;
                        }
                        top = baseline + row.Max(cell => cell.Below) + leading;
                    }
                    return Compose(widths.Sum() + (widths.Length - 1) * gap, content);
                }
                default: throw new InvalidDataException("未知的公式节点。");
            }
        }

        private MathBox MathText(string value, MathAtomStyle style, float points)
        {
            var atoms = new List<MathBox>();
            foreach (var rune in value.EnumerateRunes())
            {
                string letter = rune.ToString();
                bool variable = Rune.IsLetter(rune) && rune.Value < 0x400;
                var font = Font(new TextPiece(letter, "Cambria Math", points, FixedPageColor.Black,
                    style is MathAtomStyle.Bold or MathAtomStyle.BoldItalic, style == MathAtomStyle.BoldItalic || style == MathAtomStyle.Mathematical && variable), letter);
                var metrics = font.Metrics;
                float margin = rune.Value is '=' or '+' or '−' or '×' or '÷' or '≤' or '≥' ? points * .10f : 0;
                float width = font.MeasureText(letter);
                var leaf = new MathBox(width, -metrics.Ascent, metrics.Descent, Token: new(letter, font));
                atoms.Add(margin == 0 ? leaf : Compose(width + 2 * margin, [new(leaf, margin, 0)]));
            }
            return Row(atoms);
        }

        private static IEnumerable<MathRule> FenceRules(string value, float x, float width, float top, float bottom, float stroke)
        {
            if (value.Length == 0) yield break;
            bool right = value is ")" or "]" or "}" or "⟩" or "⌋" or "⌉";
            Vector2 Point(float u, float v) => new(x + width * (right ? 1 - u : u), top + (bottom - top) * v);
            Vector2[] path = value switch
            {
                "[" or "]" => [Point(.8f, 0), Point(.26f, 0), Point(.26f, 1), Point(.8f, 1)],
                "⌈" or "⌉" => [Point(.8f, 0), Point(.26f, 0), Point(.26f, 1)],
                "⌊" or "⌋" => [Point(.26f, 0), Point(.26f, 1), Point(.8f, 1)],
                "⟨" or "⟩" => [Point(.76f, 0), Point(.25f, .5f), Point(.76f, 1)],
                "{" or "}" => [Point(.84f, 0), Point(.46f, .1f), Point(.44f, .39f), Point(.17f, .5f), Point(.44f, .61f),
                    Point(.46f, .9f), Point(.84f, 1)],
                "|" or "‖" => [Point(value == "|" ? .5f : .31f, 0), Point(value == "|" ? .5f : .31f, 1)],
                _ => [Point(.81f, 0), Point(.45f, .14f), Point(.26f, .32f), Point(.20f, .5f),
                    Point(.26f, .68f), Point(.45f, .86f), Point(.81f, 1)]
            };
            for (int index = 1; index < path.Length; index++) yield return new(path[index - 1], path[index], stroke);
            if (value == "‖") yield return new(Point(.67f, 0), Point(.67f, 1), stroke);
        }

        private static MathBox Row(IEnumerable<MathBox> boxes)
        {
            float width = 0;
            var content = new List<PlacedMath>();
            foreach (var box in boxes)
            {
                content.Add(new(box, width, 0));
                width += box.Width;
            }
            return Compose(width, content);
        }

        private static MathBox Compose(float width, IReadOnlyList<PlacedMath> children, IReadOnlyList<MathRule>? rules = null)
        {
            float above = 0, below = 0;
            foreach (var child in children)
            {
                above = Math.Max(above, child.Box.Above - child.Baseline);
                below = Math.Max(below, child.Box.Below + child.Baseline);
            }
            if (rules is not null)
                foreach (var rule in rules)
                {
                    above = Math.Max(above, Math.Max(-rule.Start.Y, -rule.End.Y) + rule.Width / 2);
                    below = Math.Max(below, Math.Max(rule.Start.Y, rule.End.Y) + rule.Width / 2);
                }
            return new(width, above, below, Children: children, Rules: rules);
        }

        private void DrawEquation(FixedPageCanvas canvas, InlineEquation equation, float x, float baseline)
        {
            canvas.Save();
            canvas.Translate(x, baseline);
            canvas.Scale(equation.Scale);
            Draw(equation.Box, 0, 0);
            canvas.Restore();

            void Draw(MathBox box, float left, float y)
            {
                if (box.Token is { } text)
                {
                    SetPaint(text.Ink ?? equation.Ink);
                    canvas.DrawText(text.Text, text.Font, left, y, text.Ink ?? equation.Ink);
                }
                if (box.Rules is not null)
                    foreach (var rule in box.Rules)
                    {
                        SetPaint(equation.Ink, rule.Width);
                        canvas.DrawLine(left + rule.Start.X, y + rule.Start.Y, left + rule.End.X, y + rule.End.Y, _paint);
                    }
                if (box.Children is not null)
                    foreach (var child in box.Children) Draw(child.Box, left + child.X, y + child.Baseline);
            }
        }
    }
}
