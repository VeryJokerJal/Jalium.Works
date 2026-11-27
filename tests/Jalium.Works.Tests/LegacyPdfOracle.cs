using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

// Comparison implementation for verifying the production reader against earlier results.
internal static class LegacyPdfOracle
{
    internal static Task<string> ReadAsync(ImmutableArray<byte> bytes, int pageNumber, CancellationToken token) => Task.Run(() =>
    {
        using var document = PdfFile.Open(bytes.ToArray(), new() { UseActualText = true });
        var page = document.GetPage(pageNumber);
        var glyphs = page.Letters.Select(AdaptGlyph).ToArray();
        if (page.Rotation.Value == 0 && !glyphs.Any(glyph => glyph.IsRotated))
            return ContentOrderTextExtractor.GetText(page);
        var text = new DocumentOutput.RotatedPdfTextAccumulator();
        foreach (var glyph in glyphs)
        {
            token.ThrowIfCancellationRequested();
            text.Add(glyph);
        }
        return text.Read();
    }, token);

    internal static Task<PdfTextSearchReport> SearchAsync(ImmutableArray<byte> bytes, string query, CancellationToken token) => Task.Run(() =>
    {
        using var document = PdfFile.Open(bytes.ToArray(), new() { UseActualText = true });
        return DocumentOutput.BuildSearchReport(document.NumberOfPages, number =>
        {
            var page = document.GetPage(number);
            var frame = new NativePdfBox(0, 0, page.Width, page.Height);
            return new(new(frame, frame, 0), page.Letters.Select(AdaptGlyph));
        }, query, token);
    }, token);

    internal static PdfTextRecoveryResult Recover(byte[] bytes, long revision, PdfTextRecoveryOptions? options,
        string? authorizedPassword, IProgress<int>? progress, CancellationToken token)
    {
        var parsing = new UglyToad.PdfPig.ParsingOptions { UseActualText = true };
        if (authorizedPassword is not null) parsing.Password = authorizedPassword;
        using var document = PdfFile.Open(bytes, parsing);
        var (first, count) = DocumentOutput.ValidatePdfRecoveryRange(options, document.NumberOfPages);
        var readingOrder = new UnsupervisedReadingOrderDetector(useRenderingOrder: false);
        return DocumentOutput.BuildRecovery(revision, document.NumberOfPages, first, count, (index, remaining) =>
        {
            var page = document.GetPage(first + index);
            if (page.Letters.Count > remaining) throw new InvalidDataException("PDF recovery fixture exceeds the text budget.");
            var (paragraphs, order) = ReadParagraphs(page);
            return new(DocumentOutput.RecoveryPageSetup(page.Width, page.Height), paragraphs, order, page.Letters.Count,
                page.NumberOfImages, page.Paths.Count, page.Letters.Any(letter => letter.Value.Contains('\uFFFD')));
        }, progress, token);

        (ImmutableArray<TextParagraph>, PdfTextRecoveryOrder) ReadParagraphs(Page page)
        {
            if (page.Letters.Count <= 18_000 &&
                page.Letters.All(letter => letter.TextOrientation == TextOrientation.Horizontal && !DocumentOutput.ContainsRtl(letter.Value)))
            {
                var words = page.GetWords(NearestNeighbourWordExtractor.Instance)
                    .Where(word => !string.IsNullOrWhiteSpace(word.Text)).Take(3_001).ToArray();
                token.ThrowIfCancellationRequested();
                if (words.Length is > 0 and <= 3_000)
                {
                    var blocks = DocstrumBoundingBoxes.Instance.GetBlocks(words);
                    int covered = blocks.Sum(block => block.TextLines.Sum(line => line.Words.Count));
                    if (blocks.Count is > 0 and <= 384 && covered == words.Length)
                    {
                        double size = words.Select(word => DocumentOutput.WordSize(word.Letters[0].PointSize))
                            .Order().ElementAt(words.Length / 2);
                        var ordered = readingOrder.Get(blocks.OrderByDescending(block => block.BoundingBox.Top)
                            .ThenBy(block => block.BoundingBox.Left).ToArray());
                        var paragraphs = ordered.Select(block =>
                        {
                            var entries = block.TextLines.OrderByDescending(line => line.BoundingBox.Top)
                                .SelectMany(line => line.Words.OrderBy(word => word.BoundingBox.Left))
                                .Select(word => new DocumentOutput.RecoveryWord(word.Text, word.Letters[0].PointSize,
                                    word.Letters[0].FontName ?? "")).ToArray();
                            return DocumentOutput.RecoveredParagraph(entries, block.TextLines.Count, size);
                        }).OfType<TextParagraph>().ToImmutableArray();
                        if (!paragraphs.IsEmpty) return (paragraphs, PdfTextRecoveryOrder.Geometric);
                    }
                }
            }
            var fallback = DocumentOutput.RecoverContentParagraphs(ContentOrderTextExtractor.GetText(page, addDoubleNewline: true));
            return (fallback, fallback.IsEmpty ? PdfTextRecoveryOrder.NoText : PdfTextRecoveryOrder.ContentStream);
        }
    }

    internal static string ReplayDigest(byte[] bytes)
    {
        using var document = PdfFile.Open(bytes);
        using var buffer = new MemoryStream();
        using var data = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        data.Write(document.NumberOfPages);
        for (int index = 1; index <= document.NumberOfPages; index++)
        {
            var page = document.GetPage(index);
            data.Write(page.Width);
            data.Write(page.Height);
            data.Write(page.Letters.Count);
            foreach (var letter in page.Letters)
            {
                data.Write(letter.Value);
                data.Write(letter.StartBaseLine.X);
                data.Write(letter.StartBaseLine.Y);
                data.Write(letter.EndBaseLine.X);
                data.Write(letter.EndBaseLine.Y);
                data.Write(letter.Width);
            }
        }
        data.Flush();
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
    }

    private static NativePdfTextGlyph AdaptGlyph(Letter letter)
    {
        var box = letter.BoundingBox;
        return new(letter.Value, new(letter.StartBaseLine.X, letter.StartBaseLine.Y),
            new(letter.EndBaseLine.X, letter.EndBaseLine.Y), letter.PointSize, NativePdfTextMatrix.Enclose(
                new(box.BottomLeft.X, box.BottomLeft.Y), new(box.BottomRight.X, box.BottomRight.Y),
                new(box.TopLeft.X, box.TopLeft.Y), new(box.TopRight.X, box.TopRight.Y)));
    }
}
