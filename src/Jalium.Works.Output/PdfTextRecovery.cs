using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>A one-based inclusive source-page range. A missing last page means the end of the source.</summary>
public sealed record PdfTextRecoveryOptions(int FirstPage = 1, int? LastPage = null);

public enum PdfTextRecoveryOrder { Geometric, ContentStream, NoText }

/// <summary>Source page evidence and the corresponding zero-based range of recovered Word paragraphs.</summary>
public sealed record PdfRecoveredPage(int PageNumber, int ParagraphStart, int ParagraphCount,
    PdfTextRecoveryOrder ReadingOrder, int OmittedImages, int OmittedPaths);

/// <summary>Evidence for a text-layer recovery, suitable for a remote job report.</summary>
public sealed record PdfTextRecoveryReport(int SourcePageCount, ImmutableArray<PdfRecoveredPage> Pages,
    ImmutableArray<CompatibilityNotice> Notices);

/// <summary>A reflowable document independent of the source, with page-level fidelity information.</summary>
public sealed record PdfTextRecoveryResult(long SourceRevision, int SourcePageCount, TextDocument? Document,
    ImmutableArray<PdfRecoveredPage> Pages, ImmutableArray<CompatibilityNotice> Notices);

public static partial class DocumentOutput
{
    public const int MaximumPdfTextRecoveryPages = 160;
    private const int MaximumRecoveryLetters = 1_200_000;
    private const int MaximumGeometryLettersPerPage = 18_000;

    /// <summary>Recovers paragraphs from an unprotected PDF revision. No OCR or image fallback is applied.</summary>
    public static Task<PdfTextRecoveryResult> RecoverPdfTextAsync(DocumentSnapshot snapshot, PdfTextRecoveryOptions? options = null,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Document is not PdfDocument pdf)
            throw new ArgumentException("请选择 PDF 文档。", nameof(snapshot));
        return RecoverPdfTextCoreAsync(pdf.Bytes, snapshot.Revision, options, progress, cancellationToken);
    }

    internal static Task<PdfTextRecoveryResult> RecoverPdfTextCoreAsync(ImmutableArray<byte> bytes, long revision,
        PdfTextRecoveryOptions? options, IProgress<int>? progress, CancellationToken token,
        ReadOnlyMemory<char>? protectedPassword = null)
        => Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (bytes.IsDefaultOrEmpty || bytes.Length > PdfPageComposer.MaximumBytes)
                throw new InvalidDataException("输入无效或超过 PDF 文件预算。");
            var input = ImmutableCollectionsMarshal.AsArray(bytes)!;
            if (protectedPassword is { } password)
            {
                if (TryRecoverAuthorizedNativePdf(input, password, revision, options, progress, token, out var native) ||
                    TryRecoverAuthorizedNativePdf(input, password, revision, options, progress, token, out native, spatialOrder: true))
                    return native;
                throw PdfAccessException.Unsupported();
            }
            if (TryRecoverNativePdf(input, revision, options, progress, token, out var recovered) ||
                TryRecoverNativePdf(input, revision, options, progress, token, out recovered, spatialOrder: true))
                return recovered;
            ValidatePdfRecoveryRange(options, ReadUnprotectedPdfPageCount(input, token));
            throw UnreadablePdfText();
        }, token);

    internal static (int First, int Count) ValidatePdfRecoveryRange(PdfTextRecoveryOptions? options, int pageCount)
    {
        int first = options?.FirstPage ?? 1;
        int last = options?.LastPage ?? pageCount;
        if (first < 1 || last < first || last > pageCount)
            throw new ArgumentOutOfRangeException(nameof(options), "选择范围须位于 PDF 实际页码内。");
        if (last - first + 1 > MaximumPdfTextRecoveryPages)
            throw new ArgumentOutOfRangeException(nameof(options), $"一次最多恢复 {MaximumPdfTextRecoveryPages} 页。");
        return (first, last - first + 1);
    }

    internal sealed record RecoveryPage(PageSetup Setup, ImmutableArray<TextParagraph> Paragraphs, PdfTextRecoveryOrder Order,
        int Letters, int Images, int Paths, bool Unmapped);

    internal static PdfTextRecoveryResult BuildRecovery(long revision, int sourcePageCount, int first, int count,
        Func<int, int, RecoveryPage> readPage, IProgress<int>? progress, CancellationToken token)
    {
        var pages = ImmutableArray.CreateBuilder<PdfRecoveredPage>(count);
        var paragraphs = ImmutableArray.CreateBuilder<TextParagraph>();
        var sections = ImmutableArray.CreateBuilder<TextSectionBreak>();
        var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        notices.Add(new("PDF_TEXT_RECOVERY_REFLOW", "/", CompatibilityImpact.PotentialLoss,
            "将 PDF 文字恢复为可编辑段落并重新分页。图形、原版式、表格结构、批注和字段留在源 PDF 中。"));

        PageSetup? firstSetup = null;
        int totalLetters = 0, recovered = 0;
        for (int index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            int pageNumber = first + index;
            var page = readPage(index, MaximumRecoveryLetters - totalLetters);
            totalLetters += page.Letters;
            var setup = page.Setup;
            if (firstSetup is null) firstSetup = setup;
            else sections.Add(new(paragraphs[^1].Id, TextSectionStart.NextPage, setup));

            int start = paragraphs.Count;
            var (content, order) = (page.Paragraphs, page.Order);
            paragraphs.AddRange(content);
            recovered += content.Length;
            if (content.IsEmpty)
                paragraphs.Add(TextParagraph.Create());
            pages.Add(new(pageNumber, start, content.Length, order, page.Images, page.Paths));
            string location = $"/pages/{pageNumber}";
            if (content.IsEmpty)
                notices.Add(new("PDF_RECOVERY_NO_TEXT", location, CompatibilityImpact.PotentialLoss,
                    "没有可恢复的文字。若是扫描页，请先建立文字层。"));
            else if (order == PdfTextRecoveryOrder.ContentStream)
                notices.Add(new("PDF_RECOVERY_CONTENT_ORDER", location, CompatibilityImpact.Limited,
                    "此页沿用 PDF 内容流文字顺序，请检查图片旁边及多栏文字的顺序。"));
            if (page.Images > 0 || page.Paths > 0)
                notices.Add(new("PDF_RECOVERY_ARTWORK_OMITTED", location, CompatibilityImpact.PotentialLoss,
                    $"此页有 {page.Images} 个图片对象和 {page.Paths} 条图形路径，文字副本未包含这些对象。"));
            if (page.Unmapped)
                notices.Add(new("PDF_RECOVERY_UNMAPPED_TEXT", location, CompatibilityImpact.PotentialLoss,
                    "此页有缺少有效 Unicode 映射的字符，请对照原页校正。"));
            progress?.Report(pageNumber);
        }

        TextDocument? document = recovered == 0 ? null
            : new TextDocument(Guid.NewGuid(), paragraphs.ToImmutable(), firstSetup!) { SectionBreaks = sections.ToImmutable() };
        return new PdfTextRecoveryResult(revision, sourcePageCount, document, pages.MoveToImmutable(), notices.ToImmutable());
    }

    internal static PageSetup RecoveryPageSetup(double pageWidth, double pageHeight)
    {
        double width = ValidSize(pageWidth, 595.28), height = ValidSize(pageHeight, 841.89);
        double horizontal = Math.Min(46, width * .11), vertical = Math.Min(46, height * .11);
        return new(width, height, horizontal, vertical, horizontal, vertical);

        static double ValidSize(double value, double fallback) => double.IsFinite(value) ? Math.Clamp(value, 72, 1440) : fallback;
    }

    internal static ImmutableArray<TextParagraph> RecoverContentParagraphs(string content) =>
        content.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(raw => CleanText(raw.Replace('\n', ' ')).Trim()).Where(text => text.Length > 0)
            .Select(text => TextParagraph.Create(text)).ToImmutableArray();

    internal readonly record struct RecoveryWord(string Text, double Size, string Face);

    internal static TextParagraph? RecoveredParagraph(IReadOnlyList<RecoveryWord> words, int lineCount, double typicalSize)
    {
        var runs = ImmutableArray.CreateBuilder<TextRun>();
        var text = new StringBuilder();
        TextFormat? previous = null;
        char previousCharacter = '\0';
        foreach (var word in words)
        {
            string value = CleanText(word.Text).Trim();
            if (value.Length == 0) continue;
            string family = word.Face;
            var format = new TextFormat(PointSize: WordSize(word.Size),
                Bold: family.Contains("bold", StringComparison.OrdinalIgnoreCase) || family.Contains("demi", StringComparison.OrdinalIgnoreCase),
                Italic: family.Contains("ital", StringComparison.OrdinalIgnoreCase) || family.Contains("oblique", StringComparison.OrdinalIgnoreCase));
            bool addSpace = previousCharacter != '\0' &&
                !(EastAsian(previousCharacter) && EastAsian(value[0])) && !",.;:!?)]}".Contains(value[0]);
            if (previous is not null && previous != format)
            {
                if (addSpace) text.Append(' ');
                runs.Add(new(text.ToString(), previous));
                text.Clear();
            }
            else if (addSpace) text.Append(' ');
            text.Append(value);
            previousCharacter = value[^1];
            previous = format;
        }
        if (previous is null) return null;
        runs.Add(new(text.ToString(), previous));
        bool heading = lineCount == 1 && words.Count <= 20
            && runs.All(run => run.Format.PointSize >= typicalSize * 1.29);
        return new(Guid.NewGuid(), runs.ToImmutable(), heading ? ParagraphRole.Heading : ParagraphRole.Body);
    }

    internal static bool ContainsRtl(string value) => value.EnumerateRunes().Any(rune =>
        rune.Value is >= 0x0590 and <= 0x08ff or >= 0xfb1d and <= 0xfdff or >= 0xfe70 and <= 0xfeff or >= 0x1ee00 and <= 0x1eeff);

    private static bool EastAsian(char value) =>
        value is >= '\u2e80' and <= '\u9fff' or >= '\uac00' and <= '\ud7af' or >= '\uff00' and <= '\uffef';

    internal static double WordSize(double size)
    {
        return double.IsFinite(size) && size > 0 ? Math.Clamp(Math.Round(size * 2) / 2, 6, 96) : 11;
    }

    private static string CleanText(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
            if (rune.Value is >= 32 and not (0xfffe or 0xffff) && !Rune.IsControl(rune)) builder.Append(rune);
            else if (Rune.IsWhiteSpace(rune)) builder.Append(' ');
        return builder.ToString();
    }
}
