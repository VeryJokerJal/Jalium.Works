using System.Globalization;
using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private static void IncludeTextMetrics(GlyphPiece span, PageTextFont font, ref float ascent, ref float descent)
        {
            var metrics = font.Metrics;
            float above = -metrics.Ascent;
            float below = metrics.Descent;
            if (HasEmphasis(span))
            {
                if (span.Emphasis == TextEmphasisMark.UnderDot)
                    below = UnderlineEdge(span, font) + font.Size * .28f;
                else above += font.Size * .28f;
            }
            ascent = Math.Max(ascent, above - span.BaselineShift);
            if (span.Phonetic is { } reading) ascent = Math.Max(ascent, ReadingRise(span, reading) + reading.Ascent);
            descent = Math.Max(descent, below + Math.Max(0, metrics.Leading) + span.BaselineShift);
        }

        private static float UnderlineEdge(GlyphPiece span, PageTextFont font) =>
            span.Underline ? Math.Max(2f, font.Metrics.Descent) : font.Metrics.Descent;

        private static bool HasEmphasis(GlyphPiece span) => span.Emphasis != TextEmphasisMark.None &&
            span.Width > 0 && !string.IsNullOrWhiteSpace(span.Text);

        // The marks are vector decorations, never extra characters in selection, source offsets or PDF extraction.
        private static IEnumerable<(FixedPathSegment[] Path, uint Color)> WordEmphasis(
            TextLine line, float left, float baseline, float expansion)
        {
            if (!line.Spans.Any(HasEmphasis)) yield break;
            var offsets = line.Complex?.Offsets(expansion);
            for (int i = 0; i < line.Spans.Count; i++)
            {
                var span = line.Spans[i];
                if (HasEmphasis(span) && span.Font is { } font)
                {
                    float x = offsets is null ? left : left + offsets[i];
                    float y = baseline + span.BaselineShift + (span.Emphasis == TextEmphasisMark.UnderDot
                        ? UnderlineEdge(span, font) + font.Size * .14f
                        : font.Metrics.Ascent - font.Size * .14f);
                    // Normally a cluster holds one text element. Share a ligature's advance across its elements.
                    int[]? starts = StringInfo.GetNextTextElementLength(span.Text) == span.Text.Length
                        ? null : StringInfo.ParseCombiningCharacters(span.Text);
                    int count = starts?.Length ?? 1;
                    float step = span.Width / count;
                    float radius = Math.Min(step * .29f, font.Size * (span.Emphasis == TextEmphasisMark.Circle ? .105f : .085f));
                    for (int j = 0; j < count; j++)
                    {
                        if (char.IsWhiteSpace(span.Text, starts?[j] ?? 0)) continue;
                        yield return (EmphasisPath(span.Emphasis, x + step * (j + .5f), y, radius), span.Color);
                    }
                }
                if (offsets is null) left += span.Advance(expansion);
            }
        }

        private static FixedPathSegment[] EmphasisPath(TextEmphasisMark mark, float x, float y, float radius)
        {
            if (mark == TextEmphasisMark.Comma)
            {
                Vector2 Point(float dx, float dy) => new(x + dx * radius, y + dy * radius);
                return [
                    new(FixedPathVerb.Move, Point(.72f, -1.32f)),
                    new(FixedPathVerb.Cubic, Point(-.88f, .45f), Point(-.12f, -1.06f), Point(-.94f, -.28f)),
                    new(FixedPathVerb.Cubic, Point(.7f, .46f), Point(-.84f, 1.43f), Point(.67f, 1.45f)),
                    new(FixedPathVerb.Cubic, Point(.08f, -.34f), Point(.72f, .08f), Point(.48f, -.25f)),
                    new(FixedPathVerb.Cubic, Point(.72f, -1.32f), Point(.12f, -.66f), Point(.38f, -.98f)),
                    new(FixedPathVerb.Close, Point(.72f, -1.32f))
                ];
            }
            var outer = GraphicsSlideReader.Ellipse(x - radius, y - radius, x + radius, y + radius);
            if (mark != TextEmphasisMark.Circle) return outer;
            // Reverse the inner contour so all three nonzero-fill backends leave the centre open.
            float hole = radius * .58f;
            return [.. outer, .. GraphicsSlideReader.Ellipse(x + hole, y - hole, x - hole, y + hole)];
        }
    }
}
