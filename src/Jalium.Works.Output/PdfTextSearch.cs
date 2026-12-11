using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>Visible match rectangles, as fractions of the rotated crop box, from its upper left.</summary>
public sealed record PdfTextOccurrence(int Number, string Preview, ImmutableArray<LogicalBounds> Bounds);

public sealed record PdfSearchHit(int PageNumber, int Count, string Preview)
{
    /// <summary>Individually navigable matches. Count includes all matches on the page.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<PdfTextOccurrence> Occurrences { get; init; }
}

public sealed record PdfTextSearchReport(int PageCount, int PagesWithText, ImmutableArray<PdfSearchHit> Hits,
    bool OccurrencesLimited)
{
    public ImmutableArray<int> PagesWithoutText { get; init; } = [];
}

public static partial class DocumentOutput
{
    private const int MaximumSearchOccurrences = 600;
    private const int MaximumSearchPageCharacters = 500_000;
    private const int MaximumSearchCharacters = 8_000_000;

    public static Task<PdfTextSearchReport> SearchPdfTextAsync(ImmutableArray<byte> bytes, string query,
        CancellationToken cancellationToken = default) => SearchPdfTextCoreAsync(bytes, query, cancellationToken);

    internal static Task<PdfTextSearchReport> SearchPdfTextCoreAsync(ImmutableArray<byte> bytes, string query,
        CancellationToken token, ReadOnlyMemory<char>? protectedPassword = null) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query)) return new PdfTextSearchReport(0, 0, [], false);
        if (query.Length > 512) throw new ArgumentException("查找文字最多可输入 512 个字符。", nameof(query));
        if (bytes.IsDefaultOrEmpty || bytes.Length > PdfPageComposer.MaximumBytes)
            throw new InvalidDataException("输入无效或超过 PDF 文件预算。");
        if (protectedPassword is { } password)
        {
            if (NativePdfStructure.TryReadAuthorizedSearchPages(bytes.AsMemory(), password, 500, out var native, token) ||
                NativePdfStructure.TryReadAuthorizedSearchPages(bytes.AsMemory(), password, 500, out native, token,
                    NativePdfTextClipMode.Ignore))
                return BuildSearchReport(native.Length, number => native[number - 1], query, token);
            throw PdfAccessException.Unsupported();
        }
        if (NativePdfStructure.TryReadSearchPages(bytes.AsMemory(), 500, out var pages, token) ||
            NativePdfStructure.TryReadUnclippedTextPages(bytes.AsMemory(), 500, out pages, token))
            return BuildSearchReport(pages.Length, number => pages[number - 1], query, token);
        RequireSearchPageBudget(ReadUnprotectedPdfPageCount(bytes.AsMemory(), token));
        throw UnreadablePdfText();
    }, token);

    internal static PdfTextSearchReport BuildSearchReport(int pageCount, Func<int, NativePdfTextSearchPage> readPage,
        string query, CancellationToken token)
    {
        RequireSearchPageBudget(pageCount);
        string needle = string.Join(' ', Normalized(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var hits = ImmutableArray.CreateBuilder<PdfSearchHit>();
        var textlessPages = ImmutableArray.CreateBuilder<int>();
        int pagesWithText = 0, characters = 0, available = MaximumSearchOccurrences;
        bool limited = false;
        for (int number = 1; number <= pageCount; number++)
        {
            token.ThrowIfCancellationRequested();
            var page = readPage(number);
            var letters = page.Glyphs is IReadOnlyList<NativePdfTextGlyph> positioned
                ? OrderVerticalColumns(positioned, token, out _) : page.Glyphs;
            var index = PdfPageSearchIndex.Build(letters, number, token);
            if (index.Text.Length == 0)
            {
                textlessPages.Add(number);
                continue;
            }
            pagesWithText++;
            characters += index.Text.Length;
            if (characters > MaximumSearchCharacters)
                throw new InvalidDataException("此文件的文字量超过整本查找预算。");
            if (needle.Length == 0) continue;
            var occurrences = ImmutableArray.CreateBuilder<PdfTextOccurrence>();
            int count = 0;
            string preview = "";
            int offset = 0, position;
            while ((position = index.Text.IndexOf(needle, offset, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                if ((++count & 1023) == 0) token.ThrowIfCancellationRequested();
                if (count == 1) preview = index.Preview(position, needle.Length);
                // Keep one location for each matching page even when a common term consumes the detail budget.
                if (available > 0 || count == 1)
                {
                    var bounds = index.Bounds(position, needle.Length, page.Frame);
                    occurrences.Add(new(count, index.Preview(position, needle.Length), bounds));
                    available = Math.Max(0, available - 1);
                }
                else limited = true;
                offset = position + needle.Length;
            }
            if (count != 0) hits.Add(new(number, count, preview) { Occurrences = occurrences.ToImmutable() });
        }
        return new PdfTextSearchReport(pageCount, pagesWithText, hits.ToImmutable(), limited)
            { PagesWithoutText = textlessPages.ToImmutable() };
    }

    private static void RequireSearchPageBudget(int pageCount)
    {
        if (pageCount > 500)
            throw new NotSupportedException("整本查找目前支持最多 500 页。可以复制当前页的文本。");
    }

    private static string Normalized(string value)
    {
        try { return value.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { return value; }
    }

    private sealed record PdfPageSearchIndex(string Text, int[]? RawOffsets, List<SearchGlyph> Glyphs)
    {
        internal static PdfPageSearchIndex Build(IEnumerable<NativePdfTextGlyph> letters, int pageNumber, CancellationToken token)
        {
            var raw = new StringBuilder();
            var glyphs = new List<SearchGlyph>(letters.TryGetNonEnumeratedCount(out int count) ? Math.Min(count, 16_384) : 0);
            NativePdfTextGlyph? previous = null;
            bool whitespace = false;
            int line = 0;
            int visited = 0;
            foreach (var letter in letters)
            {
                if ((++visited & 1023) == 0) token.ThrowIfCancellationRequested();
                string value = letter.Value;
                if (string.IsNullOrWhiteSpace(value))
                {
                    if (!string.IsNullOrEmpty(value)) whitespace = true;
                    continue;
                }
                if (value.Length > MaximumSearchPageCharacters - raw.Length - 1)
                    throw new InvalidDataException($"第 {pageNumber} 页的文字量超过查找预算。");
                if (previous is { } previousLetter)
                {
                    var (nextLine, gap) = Separation(previousLetter, letter);
                    if (nextLine) line++;
                    var prior = raw[^1];
                    if (prior != ' ' && (whitespace || (nextLine || gap) && !(EastAsianSearch(prior) && EastAsianSearch(value[0]))))
                        raw.Append(' ');
                }
                int start = raw.Length;
                foreach (char valueChar in value)
                {
                    if (char.IsWhiteSpace(valueChar))
                    {
                        if (raw.Length > 0 && raw[^1] != ' ') raw.Append(' ');
                    }
                    else raw.Append(valueChar);
                }
                glyphs.Add(new(start, raw.Length, line, letter.Ink));
                previous = letter;
                whitespace = false;
            }
            string displayed = raw.ToString().TrimEnd();
            string normalized = Normalized(displayed);
            if (normalized.Length > MaximumSearchPageCharacters)
                throw new InvalidDataException($"第 {pageNumber} 页的文字量超过查找预算。");
            if (normalized == displayed) return new(displayed, null, glyphs);
            // One glyph may represent a ligature and several adjacent glyphs may form one Unicode grapheme.
            var offsets = new List<int>(normalized.Length);
            var pieces = new StringBuilder(normalized.Length);
            var iterator = StringInfo.GetTextElementEnumerator(displayed);
            while (iterator.MoveNext())
            {
                string piece = Normalized(iterator.GetTextElement());
                pieces.Append(piece);
                for (int i = 0; i < piece.Length; i++) offsets.Add(iterator.ElementIndex);
            }
            // A whole-page normalization that crosses an unexpected segment still remains searchable.
            return pieces.ToString() == normalized ? new(normalized, offsets.ToArray(), glyphs) : new(normalized, [], glyphs);
        }

        internal string Preview(int start, int length)
        {
            int first = Math.Max(0, start - 38), last = Math.Min(Text.Length, start + length + 45);
            if (first > 0 && char.IsLowSurrogate(Text[first])) first--;
            if (last < Text.Length && char.IsLowSurrogate(Text[last])) last++;
            return (first > 0 ? "…" : "") + Text[first..last].Trim() + (last < Text.Length ? "…" : "");
        }

        internal ImmutableArray<LogicalBounds> Bounds(int start, int length, NativePdfPageMetadata frame)
        {
            var crop = frame.CropBox;
            double width = crop.Right - crop.Left, height = crop.Top - crop.Bottom;
            if (RawOffsets is { Length: 0 } || !double.IsFinite(width + height) || width <= 0 || height <= 0)
                return [];
            if (RawOffsets is { } positions)
            {
                int end = start + length;
                start = positions[start];
                while (end < positions.Length && positions[end] == positions[end - 1]) end++;
                length = (end < positions.Length ? positions[end] : Glyphs[^1].End) - start;
            }
            int low = 0, high = Glyphs.Count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (Glyphs[middle].End <= start) low = middle + 1;
                else high = middle;
            }

            var boxes = ImmutableArray.CreateBuilder<LogicalBounds>();
            LogicalBounds? current = null;
            int line = -1;
            for (int i = low; i < Glyphs.Count && Glyphs[i].Start < start + length; i++)
            {
                var glyph = Glyphs[i];
                if (glyph.Rectangle is not { } b || !double.IsFinite(b.Left + b.Right + b.Top + b.Bottom)) continue;
                double left = Math.Clamp((b.Left - crop.Left) / width, 0, 1);
                double right = Math.Clamp((b.Right - crop.Left) / width, 0, 1);
                double top = Math.Clamp(1 - (b.Top - crop.Bottom) / height, 0, 1);
                double bottom = Math.Clamp(1 - (b.Bottom - crop.Bottom) / height, 0, 1);
                if (left >= right || top >= bottom) continue;
                (left, top, right, bottom) = frame.Rotation switch
                {
                    90 => (1 - bottom, left, 1 - top, right),
                    180 => (1 - right, 1 - bottom, 1 - left, 1 - top),
                    270 => (top, 1 - right, bottom, 1 - left),
                    _ => (left, top, right, bottom)
                };
                if (current is { } box && line == glyph.Line)
                    current = FromEdges(Math.Min(box.X, left), Math.Min(box.Y, top),
                        Math.Max(box.X + box.Width, right), Math.Max(box.Y + box.Height, bottom));
                else
                {
                    if (current is { } complete) boxes.Add(complete);
                    current = FromEdges(left, top, right, bottom);
                    line = glyph.Line;
                }
            }
            if (current is { } last) boxes.Add(last);
            return boxes.ToImmutable();
        }

        private static LogicalBounds FromEdges(double left, double top, double right, double bottom) =>
            new(left, top, right - left, bottom - top);
    }

    private readonly record struct SearchGlyph(int Start, int End, int Line, NativePdfBox? Rectangle);

    private static bool EastAsianSearch(char value) => value is >= '\u2e80' and <= '\u9fff' or >= '\uac00' and <= '\ud7af';

    private static (bool NewLine, bool WordSpace) Separation(NativePdfTextGlyph previous, NativePdfTextGlyph current)
    {
        var lastStart = previous.Start;
        var lastEnd = previous.End;
        var next = current.Start;
        double dx = lastEnd.X - lastStart.X, dy = lastEnd.Y - lastStart.Y;
        double length = Math.Sqrt(dx * dx + dy * dy);
        if (!double.IsFinite(length) || length <= .01) return (false, false);
        dx /= length;
        dy /= length;
        double em = Math.Max(1, Math.Min(previous.PointSize, current.PointSize));
        double cross = Math.Abs((next.X - lastStart.X) * dy - (next.Y - lastStart.Y) * dx);
        double along = (next.X - lastEnd.X) * dx + (next.Y - lastEnd.Y) * dy;
        double columnTolerance = previous.IsVertical && current.IsVertical ? VerticalColumnTolerance(em) : em * .65;
        bool line = cross > columnTolerance || Math.Abs(along) > 3 * em;
        return (line, along > em * .18);
    }
}
