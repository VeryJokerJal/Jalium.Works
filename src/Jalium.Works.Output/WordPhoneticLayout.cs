using System.Globalization;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private sealed class PhoneticLayout(TextPhoneticGuide guide, int[] starts, GlyphPiece[] letters)
        {
            private readonly int[] _starts = starts;
            internal TextPhoneticGuide Guide { get; } = guide;
            internal GlyphPiece[] Letters { get; } = letters;
            internal float Ascent { get; } = letters.Max(item => -item.Font!.Metrics.Ascent);
            internal float Descent { get; } = letters.Max(item => item.Font!.Metrics.Descent);
            internal float CellWidth { get; } = letters.Sum(item => item.Width) / starts.Length;

            internal int LetterAt(int sourceOffset)
            {
                var offset = sourceOffset - Guide.Start;
                if (offset <= 0) return 0;
                if (offset >= Guide.Length) return Letters.Length;
                int index = Array.BinarySearch(_starts, offset);
                if (index < 0) index = ~index;
                return (index * Letters.Length + _starts.Length / 2) / _starts.Length;
            }
        }

        // Wait until hidden runs have been filtered. A partially hidden base must never expose its reading.
        private IEnumerable<TextPiece> AttachReadings(TextParagraph paragraph, IEnumerable<TextPiece> source)
        {
            var pieces = source.ToArray();
            string fullText = paragraph.Text;
            int cursor = 0;
            foreach (var guide in paragraph.PhoneticGuides)
            {
                token.ThrowIfCancellationRequested();
                while (cursor < pieces.Length && (pieces[cursor].SourceStart < guide.Start || !Body(pieces[cursor]))) cursor++;
                int first = cursor, end = guide.Start + guide.Length, next = guide.Start;
                while (cursor < pieces.Length && pieces[cursor].SourceStart == next && next < end && Body(pieces[cursor]))
                {
                    next += pieces[cursor].Text.Length;
                    cursor++;
                }
                if (next != end) continue;
                string basis = fullText.Substring(guide.Start, guide.Length);
                var starts = StringInfo.ParseCombiningCharacters(basis);
                string reading = guide.Reading.Normalize(NormalizationForm.FormC);
                var style = new TextPiece(reading, pieces[first].Family, (float)guide.PointSize, pieces[first].Color);
                var letters = Measure(style);
                // A long reading on a single narrow character should not consume a whole line.
                float available = Math.Max(1, pieces[first].Points) * starts.Length * 2;
                float width = letters.Sum(item => item.Width);
                if (width > available)
                    letters = Measure(style with { Points = Math.Max(1, style.Points * available / width) });
                var layout = new PhoneticLayout(guide, starts, letters);
                for (int index = first; index < cursor; index++)
                    pieces[index] = pieces[index] with { Phonetic = layout };
            }
            return pieces;

            static bool Body(TextPiece piece) => piece.Text.Length != 0 && piece.NoteId is null &&
                piece.AnnotationAt < 0 && piece.Picture is null && piece.Equation is null && piece.ContentControl is null;

            GlyphPiece[] Measure(TextPiece style)
            {
                var glyphs = new List<GlyphPiece>();
                foreach (var (element, _, _) in SourceElements(style))
                {
                    var font = Font(style, element);
                    glyphs.Add(new(element, font.MeasureText(element), font, style.Color, false));
                }
                return [.. glyphs];
            }
        }

        private static GlyphPiece ReserveReading(GlyphPiece span, int count)
        {
            if (span.Phonetic is not { } layout) return span;
            float width = Math.Max(span.Width, layout.CellWidth * count);
            return span with { Width = width, ReadingInset = (width - span.Width) / 2, GapAfter = Math.Max(0, span.GapAfter) };
        }

        private static float ReadingRise(GlyphPiece span, PhoneticLayout layout)
        {
            var font = span.Font!;
            float above = -font.Metrics.Ascent;
            if (HasEmphasis(span) && span.Emphasis != TextEmphasisMark.UnderDot) above += font.Size * .28f;
            float clear = above + font.Size * .06f + layout.Descent;
            return Math.Max(clear, (float?)layout.Guide.Raise ?? 0) - span.BaselineShift;
        }

        // A guide normally stays on one line. If it is longer than a whole measure, divide
        // its reading at grapheme boundaries instead of repeating it on each fragment.
        private static IEnumerable<(GlyphPiece Glyph, float Left, float Baseline)> WordReadings(
            TextLine line, float left, float baseline, float expansion)
        {
            if (!line.Spans.Any(span => span.Phonetic is not null)) yield break;
            var offsets = line.Complex?.Offsets(expansion);
            float cursor = left;
            for (int index = 0; index < line.Spans.Count;)
            {
                var first = line.Spans[index];
                if (first.Phonetic is not { } layout)
                {
                    cursor += first.Advance(expansion);
                    index++;
                    continue;
                }
                float x = float.PositiveInfinity, right = float.NegativeInfinity, rise = 0;
                while (index < line.Spans.Count && ReferenceEquals(line.Spans[index].Phonetic, layout))
                {
                    var span = line.Spans[index];
                    float start = offsets is null ? cursor : left + offsets[index];
                    x = Math.Min(x, start);
                    right = Math.Max(right, start + span.Width);
                    rise = Math.Max(rise, ReadingRise(span, layout));
                    cursor += span.Advance(expansion);
                    index++;
                }
                int from = layout.LetterAt(first.SourceStart), to = layout.LetterAt(line.Spans[index - 1].SourceEnd);
                if (to <= from) continue;
                float width = 0;
                for (int i = from; i < to; i++) width += layout.Letters[i].Width;
                float extra = Math.Max(0, right - x - width);
                float gap = 0;
                switch (layout.Guide.Alignment)
                {
                    case TextPhoneticAlignment.Left: break;
                    case TextPhoneticAlignment.Right: x += extra; break;
                    case TextPhoneticAlignment.DistributeLetter when to - from > 1:
                        gap = extra / (to - from - 1);
                        break;
                    case TextPhoneticAlignment.DistributeSpace:
                        gap = extra / (to - from);
                        x += gap / 2;
                        break;
                    default: x += extra / 2; break;
                }
                for (int i = from; i < to; i++)
                {
                    var glyph = layout.Letters[i];
                    yield return (glyph, x, baseline - rise);
                    x += glyph.Width + gap;
                }
            }
        }
    }
}
