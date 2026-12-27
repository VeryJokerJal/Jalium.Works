using System.Globalization;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private const string OpeningChinesePunctuation = EastAsianLineBreaks.Opening;
        private const string ClosingChinesePunctuation = EastAsianLineBreaks.Closing;
        private const string CompressiblePunctuation = "（〔［｛〈《「『【〖〘〚‘“、。，．：；！？）〕］｝〉》」』】〗〙〛’”";

        private IEnumerable<TextLine> WordLines(IEnumerable<TextPiece> input, float limit, float defaultPoints,
            float pictureHeight = float.PositiveInfinity, Func<float>? lineWidth = null, bool measureFloating = false,
            ParagraphAlignment alignment = ParagraphAlignment.Left, TextTypography? typography = null,
            TextPunctuationCompression? punctuationCompression = null, TextDocumentGrid? characterGrid = null,
            WordTabLayout? tabs = null, bool? rightToLeft = null)
        {
            var pieces = input as IReadOnlyList<TextPiece> ?? input.ToArray();
            bool chineseLayout = pieces.Any(piece => piece.Phonetic is not null || piece.Text.EnumerateRunes().Any(IsChineseLayoutCharacter));
            if (rightToLeft == true || rightToLeft == false && UsesComplexLayout(pieces) ||
                tabs is not null && pieces.Any(piece => piece.Text.Contains('\t')))
            {
                foreach (var line in ComplexLines(pieces, limit, defaultPoints, pictureHeight, lineWidth, measureFloating,
                    chineseLayout, typography, punctuationCompression, characterGrid, tabs, rightToLeft))
                    yield return line;
                yield break;
            }
            if (!chineseLayout)
            {
                foreach (var line in Lines(pieces, limit, defaultPoints, pictureHeight, lineWidth, measureFloating, characterGrid))
                    yield return line;
                yield break;
            }
            if (UsesComplexLayout(pieces))
            {
                foreach (var line in ComplexLines(pieces, limit, defaultPoints, pictureHeight, lineWidth, measureFloating,
                    chineseLayout, typography, punctuationCompression, characterGrid))
                    yield return line;
                yield break;
            }

            var glyphs = new List<WordGlyph>();
            float width = 0;
            if (lineWidth is not null) limit = lineWidth();
            foreach (var source in WordGlyphs(pieces, characterGrid))
            {
                if (source.Kind == WordCharacter.LineBreak)
                {
                    yield return Compose(glyphs.Count, endsParagraph: true) with { SourceEnd = source.Span.SourceEnd };
                    glyphs.Clear();
                    width = 0;
                    if (lineWidth is not null) limit = lineWidth();
                    continue;
                }

                var next = SizePicture(source);
                if (glyphs.Count != 0)
                {
                    var previous = glyphs[^1];
                    next = next with { GapBefore = WordSpacing(previous, next, typography, punctuationCompression, characterGrid) };
                    width += next.GapBefore;
                }
                glyphs.Add(next);
                width += next.Span.Advance(0);
                while (width > limit && glyphs.Count > 1)
                {
                    int cutoff = FindWordWrap(glyphs, limit, typography?.UseKinsoku != false);
                    yield return Compose(cutoff, endsParagraph: false);
                    glyphs.RemoveRange(0, cutoff);
                    if (lineWidth is not null) limit = lineWidth();
                    width = 0;
                    for (int index = 0; index < glyphs.Count; index++)
                    {
                        glyphs[index] = SizePicture(glyphs[index]);
                        width += glyphs[index].Span.Advance(0) + (index == 0 ? 0 : glyphs[index].GapBefore);
                    }
                }
            }
            yield return Compose(glyphs.Count, endsParagraph: true);

            WordGlyph SizePicture(WordGlyph glyph)
            {
                if (glyph.Span.Equation is { } equation)
                {
                    var fitted = equation.Fit(limit, pictureHeight);
                    return glyph with { Span = glyph.Span with { Width = fitted.Width, Equation = fitted } };
                }
                if (glyph.Span.Picture is not { } picture) return glyph;
                var frame = measureFloating && picture.Model.Anchor is not null ? default : picture.Model.Layout(limit, pictureHeight);
                return glyph with { Span = glyph.Span with { Width = (float)frame.Width, Picture = picture with { Frame = frame } } };
            }

            TextLine Compose(int count, bool endsParagraph)
            {
                int sourceEnd = count == 0 ? -1 : glyphs[count - 1].Span.SourceEnd;
                if (!endsParagraph)
                {
                    while (count > 1 && glyphs[count - 1].Span.Text == " ") count--;
                }
                return BuildLine(Spans(), defaultPoints, endsParagraph, wordTypography: true) with { SourceEnd = sourceEnd };

                IEnumerable<GlyphPiece> Spans()
                {
                    for (int index = 0; index < count; index++)
                    {
                        var glyph = glyphs[index];
                        if (index + 1 == count)
                        {
                            yield return glyph.Span;
                            continue;
                        }
                        var next = glyphs[index + 1];
                        bool justify = !endsParagraph && alignment == ParagraphAlignment.Justify && CanJustify(glyph, next);
                        yield return glyph.Span with { GapAfter = glyph.Span.GapAfter + next.GapBefore, JustifyAfter = justify };
                    }
                }
            }
        }

        private IEnumerable<WordGlyph> WordGlyphs(IEnumerable<TextPiece> pieces, TextDocumentGrid? characterGrid)
        {
            int count = 0, previousPair = 0;
            bool previousContinuation = false;
            foreach (var piece in pieces)
            {
                if (piece.Equation is not null || piece.ContentControl is { Picture: null })
                {
                    var equation = EquationLayout(piece);
                    previousPair = 0;
                    yield return new(new GlyphPiece("", equation.Width, null, piece.Color, false,
                        SourceEnd: piece.SourceStart < 0 ? -1 : piece.SourceStart + 1, Equation: equation,
                        SourceStart: piece.SourceStart, Link: piece.Link), WordCharacter.Picture);
                    continue;
                }
                if (piece.Picture is { } picture)
                {
                    token.ThrowIfCancellationRequested();
                    previousPair = 0;
                    yield return new(new GlyphPiece("", 0, null, FixedPageColor.Transparent, false, picture,
                        SourceEnd: piece.ContentControl is not null && piece.SourceStart >= 0 ? piece.SourceStart + 1 : piece.SourceStart,
                        SourceStart: piece.SourceStart, Link: piece.Link), WordCharacter.Picture);
                    continue;
                }

                foreach (var (value, sourceStart, sourceEnd) in SourceElements(piece))
                {
                    if ((++count & 4095) == 0) token.ThrowIfCancellationRequested();
                    string element = value;
                    if (element == "\n")
                    {
                        previousPair = 0;
                        yield return new(new GlyphPiece("", 0, null, FixedPageColor.Transparent, false, SourceEnd: sourceEnd), WordCharacter.LineBreak);
                        continue;
                    }

                    Rune rune = element.EnumerateRunes().First();
                    bool isChinese = IsChineseLayoutCharacter(rune);
                    int pair = rune.Value is 0x2014 or 0x2026 ? rune.Value : 0;
                    bool pairContinuation = pair != 0 && previousPair == pair && !previousContinuation;
                    previousPair = pair;
                    previousContinuation = pairContinuation;
                    if (element == "\t") element = "    ";
                    var font = Font(piece, element);
                    PageTextInk ink = default;
                    bool compressible = Contains(CompressiblePunctuation, rune);
                    float width = compressible ? font.MeasureText(element, out ink) : font.MeasureText(element);
                    var glyph = ApplyCharacterGrid(new GlyphPiece(element, width, font, piece.Color, piece.Underline,
                        SourceEnd: sourceEnd, NoteId: piece.NoteId, SnapToGrid: piece.SnapToGrid, SourceStart: sourceStart, Link: piece.Link,
                        RevisionMark: piece.RevisionMark, PrintAnnotation: piece.AnnotationAt >= 0,
                        Highlight: piece.Highlight, CharacterSpacing: piece.CharacterSpacing, BaselineShift: piece.BaselineShift, Emphasis: piece.Emphasis,
                        Phonetic: piece.Phonetic,
                        SourceDiscontinuity: piece.SourceDiscontinuity && sourceStart == piece.SourceStart), characterGrid);
                    yield return new(ApplyCharacterSpacing(glyph, 1),
                        ClassifyWordCharacter(rune, isChinese, pairContinuation), isChinese, compressible, ink);
                }
            }
        }

        private static int FindWordWrap(List<WordGlyph> glyphs, float limit, bool kinsoku)
        {
            int preferred = 0, emergency = 0, fitting = 0;
            float width = 0;
            for (int cutoff = 1; cutoff < glyphs.Count; cutoff++)
            {
                var left = glyphs[cutoff - 1];
                var right = glyphs[cutoff];
                width += left.Span.Advance(0) + (cutoff == 1 ? 0 : left.GapBefore);
                if (width > limit) break;
                fitting = cutoff;
                if (!CanBreakWordBoundary(left, right, kinsoku)) continue;
                emergency = cutoff;
                if (IsPreferredWordBoundary(left, right))
                    preferred = cutoff;
            }
            // Long Western words can overflow an entire measure. Keep kinsoku in the fallback whenever a fitting boundary exists.
            return preferred > 0 ? preferred : emergency > 0 ? emergency : Math.Max(1, fitting);
        }

        private static bool CanBreakWordBoundary(WordGlyph left, WordGlyph right, bool kinsoku) =>
            (left.Span.Phonetic is null || !ReferenceEquals(left.Span.Phonetic, right.Span.Phonetic)) &&
            left.Kind != WordCharacter.NoBreak && right.Kind is not (WordCharacter.PairContinuation or WordCharacter.NoBreak) &&
            !IsNumericBoundary(left, right) && (!kinsoku || !IsProhibitedBoundary(left, right));

        private static bool IsPreferredWordBoundary(WordGlyph left, WordGlyph right) =>
            left.Kind is WordCharacter.Space or WordCharacter.WrapAfter or WordCharacter.Solidus or WordCharacter.Picture ||
            right.Kind == WordCharacter.Picture || left.IsChinese || right.IsChinese;

        private static bool IsProhibitedBoundary(WordGlyph left, WordGlyph right) =>
            left.Kind is WordCharacter.Opening or WordCharacter.Solidus ||
            right.Kind is WordCharacter.Closing or WordCharacter.Solidus;

        private static bool IsNumericBoundary(WordGlyph left, WordGlyph right) =>
            left.Kind == WordCharacter.Digit && right.Kind is (WordCharacter.Currency or WordCharacter.NumericSuffix) ||
            right.Kind == WordCharacter.Digit && (left.Kind == WordCharacter.Currency || left.Span.Text is "+" or "-" or "−" or "±");

        private static bool CanJustify(WordGlyph left, WordGlyph right) =>
            (left.Span.Phonetic is null || !ReferenceEquals(left.Span.Phonetic, right.Span.Phonetic)) &&
            (left.Kind == WordCharacter.Space || IsMixedWordBoundary(left, right) ||
            (left.IsChinese || right.IsChinese) && (!left.Compressible || !right.Compressible) &&
            left.Kind is (WordCharacter.Ideograph or WordCharacter.Closing) && right.Kind is (WordCharacter.Ideograph or WordCharacter.Opening));

        private static float WordSpacing(WordGlyph left, WordGlyph right, TextTypography? typography,
            TextPunctuationCompression? compression, TextDocumentGrid? characterGrid)
        {
            if (left.Span.Phonetic is not null && ReferenceEquals(left.Span.Phonetic, right.Span.Phonetic)) return 0;
            if (characterGrid?.Mode == TextDocumentGridMode.SnapCharacters &&
                (left.IsChinese && left.Span.SnapToGrid != false || right.IsChinese && right.Span.SnapToGrid != false)) return 0;
            if (IsMixedWordBoundary(left, right))
            {
                bool enabled = left.Kind == WordCharacter.Digit || right.Kind == WordCharacter.Digit
                    ? typography?.SpaceDigits != false : typography?.SpaceLatin != false;
                return enabled ? Math.Min(left.Span.Font!.Size, right.Span.Font!.Size) * .25f : 0;
            }
            if (compression == TextPunctuationCompression.None || !left.Compressible || !right.Compressible)
                return 0;
            // The advance available for compression depends on the glyphs’ actual ink and side bearings in the chosen fonts.
            float em = Math.Min(left.Span.Font!.Size, right.Span.Font!.Size);
            float blank = left.Span.Width - left.Ink.Right + right.Ink.Left;
            return -Math.Clamp(blank - em * .06f, 0, em * .5f);
        }

        private static bool IsMixedWordBoundary(WordGlyph left, WordGlyph right) =>
            left.Kind == WordCharacter.Ideograph && right.Kind is (WordCharacter.Latin or WordCharacter.Digit) ||
            right.Kind == WordCharacter.Ideograph && left.Kind is (WordCharacter.Latin or WordCharacter.Digit);

        private static bool IsChineseLayoutCharacter(Rune rune) =>
            rune.Value is >= 0x3000 and <= 0x303F or >= 0x3100 and <= 0x312F or >= 0x31A0 and <= 0x31BF or
                >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or
                >= 0xFF01 and <= 0xFF60 or >= 0x20000 and <= 0x323AF;

        private static WordCharacter ClassifyWordCharacter(Rune rune, bool isChinese, bool pairContinuation)
        {
            if (pairContinuation) return WordCharacter.PairContinuation;
            if (rune.Value is 0xA0 or 0x200D or 0x202F or 0x2060 || Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                return WordCharacter.NoBreak;
            if (Rune.IsWhiteSpace(rune)) return WordCharacter.Space;
            if (Contains(OpeningChinesePunctuation, rune) || Contains("([{", rune)) return WordCharacter.Opening;
            if (Contains(ClosingChinesePunctuation, rune) || Contains(",.;:!?)]}…—", rune)) return WordCharacter.Closing;
            if (Contains("/／", rune)) return WordCharacter.Solidus;
            if (Contains("%％‰‱°℃℉′″", rune)) return WordCharacter.NumericSuffix;
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.CurrencySymbol) return WordCharacter.Currency;
            if (isChinese) return WordCharacter.Ideograph;
            if (rune.Value == '-') return WordCharacter.WrapAfter;
            if (Rune.IsDigit(rune)) return WordCharacter.Digit;
            if (rune.Value is <= 0x024F or >= 0x1E00 and <= 0x1EFF && Rune.IsLetter(rune)) return WordCharacter.Latin;
            return WordCharacter.Other;
        }

        private static bool Contains(string characters, Rune rune) => rune.IsBmp && characters.Contains((char)rune.Value);

        private enum WordCharacter
        {
            Other, Ideograph, Latin, Digit, Currency, NumericSuffix, Space, Opening, Closing, PairContinuation, NoBreak, WrapAfter, Solidus, Picture, LineBreak
        }

        private readonly record struct WordGlyph(GlyphPiece Span, WordCharacter Kind, bool IsChinese = false,
            bool Compressible = false, PageTextInk Ink = default, float GapBefore = 0);
    }
}
