namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        internal bool ShowHiddenWordText { get; init; }

        private static GlyphPiece ApplyCharacterSpacing(GlyphPiece span, int count)
        {
            if (span.CharacterSpacing != 0 && span.Width > 0)
            {
                float gap = Math.Max(-span.Advance(0), span.CharacterSpacing * count);
                span = span with { GapAfter = span.GapAfter + gap };
            }
            return span.Phonetic is not null ? ReserveReading(span, count) : span;
        }

        private static IEnumerable<(FixedPageRect Bounds, uint Color)> WordHighlights(TextLine line, float left, float baseline, float expansion)
        {
            if (!line.Spans.Any(span => span.Highlight != 0)) yield break;
            var offsets = line.Complex?.Offsets(expansion);
            for (int i = 0; i < line.Spans.Count; i++)
            {
                var span = line.Spans[i];
                float advance = span.Advance(expansion);
                if (span.Highlight != 0 && span.Font is { } font && span.Width > 0)
                {
                    float x = offsets is null ? left : left + offsets[i];
                    var metrics = font.Metrics;
                    float top = baseline + span.BaselineShift + metrics.Ascent;
                    yield return (FixedPageRect.Create(x, top, Math.Max(span.Width, advance), metrics.Descent - metrics.Ascent), span.Highlight);
                }
                if (offsets is null) left += advance;
            }
        }
    }
}
