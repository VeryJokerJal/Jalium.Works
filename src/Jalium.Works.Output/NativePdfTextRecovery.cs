using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct NativePdfRecoveryPage(NativePdfPageMetadata Frame, IReadOnlyList<NativePdfTextGlyph> Glyphs,
    int Images, int Paths);

internal sealed partial class NativePdfStructure
{
    internal static bool TryReadRecoveryPages(ReadOnlyMemory<byte> bytes, PdfTextRecoveryOptions? options,
        out (int SourcePageCount, int FirstPage, ImmutableArray<NativePdfRecoveryPage> Pages) result,
        out Dictionary<int, string> fonts, CancellationToken token, bool spatialOrder = false)
    {
        token.ThrowIfCancellationRequested();
        result = default;
        fonts = [];
        if (bytes.Length is < 20 or > MaximumBytes) return false;
        try
        {
            var document = new NativePdfStructure(bytes, token);
            return document.ReadDocumentRecoveryPages(document.Read(), options, out result, fonts, spatialOrder);
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
        {
            return false;
        }
    }

    private bool ReadDocumentRecoveryPages(NativePdfMetadata metadata, PdfTextRecoveryOptions? options,
        out (int SourcePageCount, int FirstPage, ImmutableArray<NativePdfRecoveryPage> Pages) result, Dictionary<int, string> fonts,
        bool spatialOrder)
    {
        result = default;
        var (first, count) = DocumentOutput.ValidatePdfRecoveryRange(options, metadata.Pages.Length);
        var pages = ImmutableArray.CreateBuilder<NativePdfRecoveryPage>(count);
        int totalGlyphs = 0;
        for (int page = first - 1; page < first - 1 + count; page++)
        {
            var frame = metadata.Pages[page];
            if (!spatialOrder && (frame.Rotation != 0 || frame.MediaBox != frame.CropBox ||
                frame.MediaBox.Left != 0 || frame.MediaBox.Bottom != 0))
                return false;
            var clipMode = spatialOrder ? NativePdfTextClipMode.Ignore : NativePdfTextClipMode.Layout;
            var program = ReadProgram(_pageReferences[page], new(frame.CropBox, clipMode), fonts, allowAdvancingFonts: spatialOrder);
            var glyphs = program?.ReadGlyphs() ?? [];
            totalGlyphs += glyphs.Count;
            if (totalGlyphs > 250_000) return false;
            pages.Add(new(frame, glyphs, program?.ImageCount ?? 0, program?.PathCount ?? 0));
        }
        result = (metadata.Pages.Length, first, pages.MoveToImmutable());
        return true;
    }
}

public static partial class DocumentOutput
{
    private readonly record struct NativeRecoveryWord(RecoveryWord Word, double Left, double Right, double Baseline, double Top);

    internal static bool TryRecoverNativePdf(byte[] bytes, long revision, PdfTextRecoveryOptions? options,
        IProgress<int>? progress, CancellationToken token, [NotNullWhen(true)] out PdfTextRecoveryResult? recovery,
        bool spatialOrder = false)
    {
        recovery = null;
        if (!NativePdfStructure.TryReadRecoveryPages(bytes, options, out var source, out var fonts, token, spatialOrder))
            return false;
        return TryBuildNativeRecovery(source, fonts, revision, progress, token, out recovery, spatialOrder);
    }

    internal static bool TryRecoverAuthorizedNativePdf(byte[] bytes, ReadOnlyMemory<char> password, long revision,
        PdfTextRecoveryOptions? options, IProgress<int>? progress, CancellationToken token,
        [NotNullWhen(true)] out PdfTextRecoveryResult? recovery, bool spatialOrder = false)
    {
        recovery = null;
        if (!NativePdfStructure.TryReadAuthorizedRecoveryPages(bytes, password, options, out var source, out var fonts, token, spatialOrder))
            return false;
        return TryBuildNativeRecovery(source, fonts, revision, progress, token, out recovery, spatialOrder);
    }

    private static bool TryBuildNativeRecovery((int SourcePageCount, int FirstPage, ImmutableArray<NativePdfRecoveryPage> Pages) source,
        Dictionary<int, string> fonts, long revision, IProgress<int>? progress, CancellationToken token,
        [NotNullWhen(true)] out PdfTextRecoveryResult? recovery, bool spatialOrder)
    {
        recovery = null;
        var pages = ImmutableArray.CreateBuilder<RecoveryPage>(source.Pages.Length);
        foreach (var page in source.Pages)
        {
            token.ThrowIfCancellationRequested();
            PdfTextRecoveryOrder order = PdfTextRecoveryOrder.Geometric;
            ImmutableArray<TextParagraph> paragraphs = [];
            if (page.Glyphs.Any(glyph => glyph.IsVertical))
            {
                var glyphs = OrderVerticalColumns(page.Glyphs, token, out bool orderedByColumns);
                paragraphs = RecoverContentParagraphs(ReadPdfGlyphText(glyphs, token, recoverParagraphs: true));
                if (!orderedByColumns) order = PdfTextRecoveryOrder.ContentStream;
            }
            else
            {
                bool canUseGeometry = page.Frame.Rotation == 0 &&
                    (!spatialOrder || !page.Glyphs.Any(glyph => ContainsRtl(glyph.Value)));
                var glyphs = spatialOrder && canUseGeometry
                    ? page.Glyphs.OrderByDescending(glyph => glyph.Start.Y).ThenBy(glyph => glyph.Start.X).ToArray()
                    : page.Glyphs;
                if (!canUseGeometry || !TryRecoverNativeParagraphs(glyphs, fonts, token, out paragraphs) &&
                    (!spatialOrder || !TryRecoverSeparatedLines(glyphs, fonts, token, out paragraphs)))
                {
                    if (!spatialOrder) return false;
                    paragraphs = RecoverContentParagraphs(ReadPdfGlyphText(page.Glyphs, token, recoverParagraphs: true));
                    order = PdfTextRecoveryOrder.ContentStream;
                }
            }
            if (paragraphs.IsEmpty) order = PdfTextRecoveryOrder.NoText;
            var box = page.Frame.CropBox;
            double width = box.Right - box.Left, height = box.Top - box.Bottom;
            var setup = page.Frame.Rotation is 90 or 270 ? RecoveryPageSetup(height, width) : RecoveryPageSetup(width, height);
            pages.Add(new(setup, paragraphs, order, page.Glyphs.Count, page.Images, page.Paths,
                page.Glyphs.Any(glyph => glyph.Value.Contains('\uFFFD'))));
        }
        recovery = BuildRecovery(revision, source.SourcePageCount, source.FirstPage, pages.Count,
            (index, _) => pages[index], progress, token);
        return true;
    }

    private static bool TryRecoverNativeLine(IReadOnlyList<NativePdfTextGlyph> glyphs, int first, int end,
        Dictionary<int, string> fonts, List<NativeRecoveryWord> words, CancellationToken token)
    {
        double baseline = glyphs[first].Start.Y;
        var text = new StringBuilder();
        double left = 0, right = 0, top = 0, points = 0;
        string? face = null;
        for (int index = first; index < end; index++)
        {
            if ((index & 255) == 0) token.ThrowIfCancellationRequested();
            var glyph = glyphs[index];
            if (glyph.End.Y != baseline || glyph.End.X - glyph.Start.X <= RecoveryTolerance ||
                glyph.Value.Length != 1 || !SupportedRecoveryCharacter(glyph.Value[0]) ||
                index > first && glyph.Start.X - glyphs[index - 1].Start.X <= RecoveryTolerance)
                return false;
            if (glyph.Ink is not { } ink)
            {
                if (glyph.Value != " ") return false;
                CompleteWord(words);
                continue;
            }
            if (!fonts.TryGetValue(glyph.FontResourceOffset, out string? fontName))
                return false;

            // Only accept a monotonic chain of neighboring glyphs. Explicit spaces terminate
            // the chain and a distant or ambiguous intra-word neighbor uses full recovery.
            if (index + 1 < end)
            {
                var next = glyphs[index + 1];
                double distance = Math.Abs(next.Start.X - glyph.End.X);
                if (index > first && distance + RecoveryTolerance >= glyph.End.X - glyphs[index - 1].Start.X ||
                    index + 2 < end && distance + RecoveryTolerance >= glyphs[index + 2].Start.X - glyph.End.X)
                    return false;
                if (next.Ink is not null && distance + RecoveryTolerance >= .2 * Math.Max(NeighborWidth(glyph), NeighborWidth(next)))
                    return false;
            }

            if (text.Length == 0)
            {
                left = glyph.Start.X;
                right = left;
                top = ink.Top;
                points = glyph.PointSize;
                face = fontName;
            }
            text.Append(glyph.Value);
            right = Math.Max(right, glyph.Start.X + Math.Max(glyph.End.X - glyph.Start.X, ink.Right - ink.Left));
            top = Math.Max(top, ink.Top);
        }
        CompleteWord(words);
        return true;

        void CompleteWord(List<NativeRecoveryWord> result)
        {
            if (text.Length == 0) return;
            result.Add(new(new(text.ToString(), points, face!), left, right, baseline, top));
            text.Clear();
        }

    }

    private static double NeighborWidth(NativePdfTextGlyph glyph) =>
        Math.Max(glyph.PointSize, Math.Max(glyph.End.X - glyph.Start.X,
            glyph.Ink is { } box ? box.Right - box.Left : 0));

    private static bool SupportedRecoveryCharacter(char value) =>
        value is >= ' ' and <= '~' or >= '\u00a1' and <= '\u024f' ||
        value is >= '\u2000' and <= '\u206f' && char.IsPunctuation(value) ||
        value is >= '\u20a0' and <= '\u20cf' && char.GetUnicodeCategory(value) == UnicodeCategory.CurrencySymbol ||
        EastAsian(value);
}
