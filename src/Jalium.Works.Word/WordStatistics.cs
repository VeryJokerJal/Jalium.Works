using System.Globalization;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>Controls the text included in Word statistics. Each included Han character can contribute one word.</summary>
public sealed record WordStatisticsOptions(
    bool IncludeFootnotes = false,
    bool IncludeEndnotes = false,
    bool IncludeHiddenText = false,
    bool CountHanAsWords = true);

/// <summary>Text totals and the number of physical pages covered by the same source revision.</summary>
public sealed record WordStatistics(
    Guid DocumentId, long Revision, bool IsSelection, int Pages, long Paragraphs, long Words,
    long HanCharacters, long Characters, long CharactersWithoutWhitespace);

public static partial class WordSdk
{
    /// <summary>
    /// Counts the whole document or the union of the supplied selection ranges. Character totals count Unicode text elements.
    /// Footnotes and endnotes contribute text when included. Selection pages are the physical pages covered by body or table text.
    /// </summary>
    public static Task<WordStatistics> GetStatisticsAsync(WorksSession session, WordStatisticsOptions? options = null,
        WordPageTextSelection? selection = null, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return CalculateStatisticsAsync(session.GetSnapshot(revision ?? selection?.Revision), options ?? new(), selection, cancellationToken);
    }

    internal static Task<WordStatistics> CalculateStatisticsAsync(DocumentSnapshot snapshot, WordStatisticsOptions options,
        WordPageTextSelection? selection, CancellationToken cancellationToken)
    {
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("字数统计需要文字文档。", nameof(snapshot));
        selection?.RequireSnapshot(snapshot);
        var culture = CultureInfo.CurrentCulture;
        return Task.Run(() => WordStatisticsCalculator.Calculate(snapshot, document, options, selection, culture, cancellationToken),
            cancellationToken);
    }
}

internal static class WordStatisticsCalculator
{
    private static readonly char[] NoteParagraphBreaks = ['\r', '\n', '\u0085', '\u2029'];

    internal static WordStatistics Calculate(DocumentSnapshot snapshot, TextDocument document, WordStatisticsOptions options,
        WordPageTextSelection? selection, CultureInfo culture, CancellationToken token)
    {
        var source = selection is null ? null : new WordPageTextLayout.TextSource(document, token);
        var ranges = source is null ? null : SelectedSpans(source, selection!, token);
        var paragraphs = source?.Paragraphs ?? new TextTableHierarchy(document.Tables).BodyParagraphs(document.Paragraphs);
        var text = CountText(document, paragraphs, options, ranges, token);
        int pages = 0;
        if (ranges is null)
            pages = DocumentOutput.CountWordPages(snapshot, culture, options.IncludeHiddenText, token);
        else if (ranges.Count != 0)
        {
            var selectedPages = new HashSet<int>();
            DocumentOutput.CountWordPages(snapshot, culture, options.IncludeHiddenText, token, (paragraph, start, end, page) =>
            {
                if (selectedPages.Contains(page) || !ranges.TryGetValue(paragraph, out var spans)) return;
                if (Intersects(spans, start, end)) selectedPages.Add(page);
            });
            pages = selectedPages.Count;
        }
        return new(document.Id, snapshot.Revision, selection is not null, pages, text.Paragraphs, text.Words,
            text.HanCharacters, text.Characters, text.CharactersWithoutWhitespace);
    }

    internal static TextTotals CountMainText(TextDocument document, CancellationToken token) =>
        CountText(document, new TextTableHierarchy(document.Tables).BodyParagraphs(document.Paragraphs), new(), null, token);

    private static TextTotals CountText(TextDocument document, IEnumerable<TextParagraph> paragraphs, WordStatisticsOptions options,
        Dictionary<Guid, List<Span>>? selection, CancellationToken token)
    {
        var counter = new Counter(options.CountHanAsWords, token);
        var notes = options.IncludeFootnotes || options.IncludeEndnotes
            ? document.Notes.Where(note => note.Kind == TextNoteKind.Footnote ? options.IncludeFootnotes : options.IncludeEndnotes)
                .ToLookup(note => note.ParagraphId)
            : null;
        var styles = options.IncludeHiddenText ? null : new TextStyleResolver(document.Styles ?? TextStyleResolver.BuiltIn);
        var cellStyles = styles is null ? null : CellStyles(document, token);
        var projected = new StringBuilder();
        foreach (var paragraph in paragraphs)
        {
            token.ThrowIfCancellationRequested();
            List<Span>? spans = null;
            if (selection is not null && !selection.TryGetValue(paragraph.Id, out spans)) continue;

            var inherited = styles?.ForParagraph(paragraph, cellStyles?.GetValueOrDefault(paragraph.Id));
            int length = TextLength(paragraph);
            int runIndex = 0, runStart = 0;
            if (spans is null)
                CountSpan(new(0, length));
            else
                foreach (var span in spans) CountSpan(span);
            counter.Paragraphs++;

            if (notes is null) continue;
            foreach (var note in notes[paragraph.Id])
            {
                if (spans is not null && !spans.Any(span => span.ContainsAnchor(note.Offset, length))) continue;
                ReadOnlySpan<char> body = note.Body;
                while (true)
                {
                    int end = body.IndexOfAny(NoteParagraphBreaks);
                    counter.Paragraphs++;
                    if (end < 0)
                    {
                        counter.Count(body);
                        break;
                    }
                    counter.Count(body[..end]);
                    bool crlf = body[end] == '\r' && end + 1 < body.Length && body[end + 1] == '\n';
                    body = body[(end + (crlf ? 2 : 1))..];
                }
            }

            void CountSpan(Span span)
            {
                projected.Clear();
                while (runIndex < paragraph.Runs.Length && runStart < span.End)
                {
                    if ((runIndex & 1023) == 0) token.ThrowIfCancellationRequested();
                    var run = paragraph.Runs[runIndex];
                    int runEnd = runStart + run.Text.Length;
                    int start = Math.Max(runStart, span.Start);
                    int end = Math.Min(runEnd, span.End);
                    if (end > start && !IsHidden(run, inherited, styles))
                    {
                        if (run.ContentControl is { } control)
                        {
                            projected.Append(TextContentControl.Anchor);
                            if (control.HasValue && control.Kind is not (TextControlKind.Picture or TextControlKind.CheckBox))
                            {
                                if (control.Kind == TextControlKind.RichText && !control.RichRuns.IsEmpty)
                                {
                                    foreach (var part in control.RichRuns)
                                        if (!IsHidden(part, inherited, styles)) projected.Append(part.Text);
                                }
                                else projected.Append(control.DisplayText());
                            }
                            projected.Append(TextContentControl.Anchor);
                        }
                        else projected.Append(run.Text, start - runStart, end - start);
                    }
                    if (runEnd > span.End) break;
                    runStart = runEnd;
                    runIndex++;
                }
                counter.Count(projected.ToString());
            }
        }
        return counter.Totals;
    }

    private static bool IsHidden(TextRun run, TextStyleProperties? inherited, TextStyleResolver? styles) =>
        styles is not null && inherited is not null && styles.EffectiveRun(run.Format, inherited).Hidden == true;

    private static Dictionary<Guid, TextStyleProperties?> CellStyles(TextDocument document, CancellationToken token)
    {
        var styles = new TextTableStyleResolver(document.TableStyles);
        var byParagraph = new Dictionary<Guid, TextStyleProperties?>();
        foreach (var table in document.Tables)
        {
            token.ThrowIfCancellationRequested();
            var appearance = styles.ForTable(table);
            foreach (var slot in new TextTableGrid(table).Owners())
            {
                var text = appearance.Resolve(slot).Text;
                foreach (var paragraph in slot.Cell.Paragraphs) byParagraph[paragraph.Id] = text;
            }
        }
        return byParagraph;
    }

    private static Dictionary<Guid, List<Span>> SelectedSpans(WordPageTextLayout.TextSource source, WordPageTextSelection selection,
        CancellationToken token)
    {
        var byParagraph = new Dictionary<Guid, List<Span>>();
        foreach (var range in selection.Ranges)
        {
            if (!source.Indices.TryGetValue(range.Start.ParagraphId, out int first) ||
                !source.Indices.TryGetValue(range.End.ParagraphId, out int last)) continue;
            var (startPoint, endPoint) = (range.Start, range.End);
            if (first > last || first == last && startPoint.Offset > endPoint.Offset)
                (first, last, startPoint, endPoint) = (last, first, endPoint, startPoint);
            for (int index = first; index <= last; index++)
            {
                token.ThrowIfCancellationRequested();
                var paragraph = source.Paragraphs[index];
                int length = TextLength(paragraph);
                int start = index == first ? Math.Clamp(startPoint.Offset, 0, length) : 0;
                int end = index == last ? Math.Clamp(endPoint.Offset, 0, length) : length;
                if (start == end && (length != 0 || index == last)) continue;
                if (!byParagraph.TryGetValue(paragraph.Id, out var spans)) byParagraph.Add(paragraph.Id, spans = []);
                spans.Add(new(start, end));
            }
        }
        foreach (var spans in byParagraph.Values)
        {
            if (spans.Count < 2) continue;
            spans.Sort(static (left, right) => left.Start.CompareTo(right.Start));
            int count = 1;
            for (int index = 1; index < spans.Count; index++)
            {
                var next = spans[index];
                var previous = spans[count - 1];
                if (next.Start <= previous.End) spans[count - 1] = previous with { End = Math.Max(previous.End, next.End) };
                else spans[count++] = next;
            }
            spans.RemoveRange(count, spans.Count - count);
        }
        return byParagraph;
    }

    private static int TextLength(TextParagraph paragraph) => paragraph.Runs.Sum(run => run.Text.Length);

    private static bool Intersects(List<Span> spans, int start, int end)
    {
        if (start == end) return spans.Count == 1 && spans[0] == new Span(start, end);
        int left = 0, right = spans.Count;
        while (left < right)
        {
            int middle = left + (right - left) / 2;
            if (spans[middle].End <= start) left = middle + 1;
            else right = middle;
        }
        return left < spans.Count && spans[left].Start < end;
    }

    private readonly record struct Span(int Start, int End)
    {
        internal bool ContainsAnchor(int offset, int length) =>
            offset >= Start && (offset < End || offset == End && End == length);
    }

    internal readonly record struct TextTotals(long Paragraphs, long Words, long HanCharacters, long Characters, long CharactersWithoutWhitespace);

    private sealed class Counter(bool countHanAsWords, CancellationToken token)
    {
        private long _words, _han, _characters, _nonWhitespace;
        public long Paragraphs { get; set; }
        internal TextTotals Totals => new(Paragraphs, _words, _han, _characters, _nonWhitespace);

        internal void Count(ReadOnlySpan<char> text)
        {
            bool inWord = false;
            int element = 0;
            while (!text.IsEmpty)
            {
                if ((element++ & 4095) == 0) token.ThrowIfCancellationRequested();
                int length = StringInfo.GetNextTextElementLength(text);
                Rune.DecodeFromUtf16(text, out var rune, out _);
                text = text[length..];
                if (rune.Value is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029' or TextColumnLayout.Break or
                    TextParagraphPagination.PageBreak or TextContentControl.Anchor)
                {
                    inWord = false;
                    continue;
                }
                _characters++;
                if (!Rune.IsWhiteSpace(rune)) _nonWhitespace++;
                if (IsHan(rune))
                {
                    _han++;
                    if (countHanAsWords) _words++;
                    inWord = false;
                }
                else if (IsWordLetter(rune))
                {
                    if (!inWord) _words++;
                    inWord = true;
                }
                else if (!inWord || !IsInternalJoiner(rune, text)) inWord = false;
            }
        }

        private static bool IsWordLetter(Rune rune) => Rune.IsLetterOrDigit(rune) ||
            Rune.GetUnicodeCategory(rune) == UnicodeCategory.LetterNumber;

        private static bool IsInternalJoiner(Rune current, ReadOnlySpan<char> next)
        {
            if (next.IsEmpty || current.Value is not ('\'' or '\u2019' or '-' or '\u2010' or '\u2011')) return false;
            Rune.DecodeFromUtf16(next, out var rune, out _);
            return IsWordLetter(rune) && !IsHan(rune);
        }

        private static bool IsHan(Rune rune) =>
            (rune.Value is 0x3007 or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or
                >= 0x20000 and <= 0x2A6DF or >= 0x2A700 and <= 0x2EE5F or >= 0x2F800 and <= 0x2FA1F or
                >= 0x30000 and <= 0x3347F) &&
            Rune.GetUnicodeCategory(rune) is UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber;
    }
}
