using System.Globalization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private readonly record struct WordLinePlacement(float Top, float Advance);

        private static WordLinePlacement GetWordLinePlacement(TextDocumentGrid? grid, TextTypography? typography,
            float origin, float y, float height, float ascent)
        {
            if (typography?.SnapToGrid == false || grid is not { LinePitch: { } points, Mode: not TextDocumentGridMode.SnapCharacters })
                return new(y, height);

            float pitch = (float)points;
            float firstBaseline = origin + pitch * .78f;
            float baseline = firstBaseline + Math.Max(0, MathF.Ceiling((y + ascent - firstBaseline) / pitch - .0001f)) * pitch;
            float bottom = origin + MathF.Ceiling((baseline + height - ascent - origin) / pitch - .0001f) * pitch;
            return new(baseline - ascent, Math.Max(height, bottom - y));
        }

        private static GlyphPiece ApplyCharacterGrid(GlyphPiece glyph, TextDocumentGrid? grid)
        {
            if (grid is null or { Mode: TextDocumentGridMode.Lines } || glyph.SnapToGrid == false || glyph.Picture is not null ||
                glyph.NoteId.HasValue || glyph.Text.Length == 0 || glyph.Text == "\t")
                return glyph;
            float advance = glyph.Width;
            if (grid.Mode == TextDocumentGridMode.LinesAndCharacters)
            {
                int graphemes = glyph.Text.Length == 1 ? 1 : new StringInfo(glyph.Text).LengthInTextElements;
                advance = Math.Max(.05f, glyph.Width + (float)grid.CharacterPitchDelta * graphemes);
            }
            else if (grid.Mode == TextDocumentGridMode.SnapCharacters && glyph.Text.EnumerateRunes().Any(rune =>
                IsEastAsian(rune.Value) || IsChineseLayoutCharacter(rune)))
            {
                const float normalCharacterPitch = 11.5f;
                float cell = normalCharacterPitch + (float)grid.CharacterPitchDelta;
                advance = Math.Max(cell, MathF.Ceiling(glyph.Width / cell - .0001f) * cell);
            }
            return glyph with { GapAfter = advance - glyph.Width };
        }
    }
}
