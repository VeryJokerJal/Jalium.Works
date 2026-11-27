using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

internal readonly record struct LayoutWord(string Text, LayoutRect Bounds);
internal readonly record struct LayoutPageGeometry(double Width, double Height, IEnumerable<LayoutWord>? Words = null);

internal static class NativeWordLayoutWords
{
    internal static bool TryRead(PdfArtifact artifact, int maximumPages, out ImmutableArray<LayoutPageGeometry> pages,
        CancellationToken token)
    {
        pages = default;
        if (artifact.RendererVersion is not (DocumentOutput.NativeWordManagedPdfVersion or DocumentOutput.NativeWordPdfVersion or
                DocumentOutput.ManagedWorksheetPdfVersion or DocumentOutput.ManagedPresentationPdfVersion) ||
            !NativePdfStructure.TryReadLayoutPages(artifact.Bytes, maximumPages, out var parsed, token) ||
            parsed.Length != artifact.PageCount)
            return false;

        var result = ImmutableArray.CreateBuilder<LayoutPageGeometry>(parsed.Length);
        foreach (var page in parsed)
        {
            var media = page.Frame.MediaBox;
            if (page.Frame.Rotation != 0 || media != page.Frame.CropBox || media.Left != 0 || media.Bottom != 0 ||
                !TryReadPage(page.Glyphs, media.Top, out var words, token))
                return false;
            result.Add(new(media.Right, media.Top, words));
        }
        pages = result.MoveToImmutable();
        return true;
    }

    private static bool TryReadPage(IEnumerable<NativePdfTextGlyph> glyphs, double pageHeight,
        out ImmutableArray<LayoutWord> words, CancellationToken token)
    {
        words = default;
        var result = ImmutableArray.CreateBuilder<LayoutWord>();
        var label = new StringBuilder();
        NativePdfTextGlyph previous = default;
        NativePdfBox previousInk = default;
        double start = 0, baseline = 0, right = 0, top = 0;
        int index = 0;
        foreach (var glyph in glyphs.OrderByDescending(glyph => glyph.Start.Y).ThenBy(glyph => glyph.Start.X))
        {
            if ((index++ & 255) == 0) token.ThrowIfCancellationRequested();
            double advance = glyph.End.X - glyph.Start.X;
            if (glyph.End.Y != glyph.Start.Y || advance <= 0 || glyph.Value.Length != 1 ||
                !IsSupported(glyph.Value[0]))
                return false;

            if (glyph.Ink is not { } ink)
            {
                if (!char.IsWhiteSpace(glyph.Value[0])) return false;
                FlushWord();
                continue;
            }

            if (label.Length > 0)
            {
                double lineGap = previous.Start.Y - glyph.Start.Y;
                double gap = glyph.Start.X - previous.End.X;
                double inkHeight = Math.Max(ink.Top - ink.Bottom, previousInk.Top - previousInk.Bottom);
                // Widely separated worksheet cells and slide labels are different words
                // regardless of local word spacing or a change in their font.
                bool separated = lineGap == 0 && gap > Math.Max(inkHeight, Math.Max(previous.PointSize, glyph.PointSize));
                if (lineGap > .5 || separated)
                    FlushWord();
                else
                {
                    // Within a word, only accept pairs that stay below the established spacing
                    // thresholds even when the preceding text changes the most frequent gap.
                    // The font-change spacing rule can only apply across different resources.
                    bool uncertainFontChange = glyph.FontResourceOffset != previous.FontResourceOffset && gap >= .09 * advance;
                    if (lineGap != 0 || glyph.Start.X <= previous.Start.X || glyph.PointSize != previous.PointSize ||
                        gap >= .15 * inkHeight || uncertainFontChange)
                        return false;
                }
            }

            double glyphRight = glyph.Start.X + Math.Max(advance, ink.Right - ink.Left);
            if (label.Length == 0)
            {
                start = glyph.Start.X;
                baseline = glyph.Start.Y;
                right = glyphRight;
                top = ink.Top;
            }
            else
            {
                right = Math.Max(right, glyphRight);
                top = Math.Max(top, ink.Top);
            }
            label.Append(glyph.Value);
            previous = glyph;
            previousInk = ink;
        }
        FlushWord();
        words = result.ToImmutable();
        return true;

        void FlushWord()
        {
            if (label.Length == 0) return;
            var bounds = new LayoutRect(start, pageHeight - Math.Max(top, baseline),
                right - start, Math.Abs(top - baseline));
            result.Add(new(label.ToString(), bounds));
            label.Clear();
        }
    }

    private static bool IsSupported(char value)
        => char.IsWhiteSpace(value) ||
            value is >= '!' and <= '~' or >= '\u00A1' and <= '\u024F' ||
            value is >= '\u2000' and <= '\u206F' && char.IsPunctuation(value);
}
