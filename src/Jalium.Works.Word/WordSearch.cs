using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public enum WordSearchPattern { Text, Wildcard, RegularExpression }

[Flags]
public enum WordSearchScope
{
    Body = 1, Tables = 2, PageBands = 4, Notes = 8, Comments = 16, Shapes = 32,
    All = Body | Tables | PageBands | Notes | Comments | Shapes
}

public enum WordSearchStory { Body, TableCell, Header, Footer, Footnote, Endnote, Comment, Shape }
public enum WordPageBandVariant { Standard, First, Even }

public sealed record WordSearchFormat(bool? Bold = null, bool? Italic = null, bool? Underline = null);
public sealed record WordSearchSelection(TextRangePoint Start, TextRangePoint End);

public sealed record WordSearchOptions(string Query = "", WordSearchPattern Pattern = WordSearchPattern.Text,
    WordSearchScope Scope = WordSearchScope.All, bool MatchCase = false, bool MatchWholeWord = false,
    bool IgnoreWidth = false, WordSearchFormat? Format = null, WordSearchSelection? Selection = null);

/// <summary>Identifies one text fragment. Offsets are UTF-16 indices in that fragment.</summary>
public sealed record WordSearchLocation(WordSearchStory Story, string Label, Guid? ParagraphId = null, Guid? TableId = null,
    Guid? CellId = null, Guid? ItemId = null, Guid? ContainerId = null, WordPageBandVariant? BandVariant = null, int FragmentIndex = 0,
    int AnchorOffset = 0);

public sealed record WordSearchMatch(WordSearchLocation Location, int Start, string Text, string Before, string After);
public sealed record WordSearchResults(Guid DocumentId, long Revision, ImmutableArray<WordSearchMatch> Matches);
public sealed record WordReplacement(WordSearchMatch Match, string Replacement, string? BlockedReason)
{
    public bool WillChange => BlockedReason is null && Match.Text != Replacement;
}

public sealed class WordReplacePreview
{
    internal WordReplacePreview(Guid documentId, long revision, ImmutableArray<WordReplacement> replacements, DocumentEdit? edit)
    {
        DocumentId = documentId;
        Revision = revision;
        Replacements = replacements;
        ChangeCount = replacements.Count(item => item.WillChange);
        Edit = edit;
    }

    public Guid DocumentId { get; }
    public long Revision { get; }
    public ImmutableArray<WordReplacement> Replacements { get; }
    public int ChangeCount { get; }
    internal DocumentEdit? Edit { get; }

    internal void RequireCurrent(DocumentSnapshot snapshot)
    {
        if (snapshot.Document.Id != DocumentId || snapshot.Revision != Revision)
            throw new EditConflictException("文档已更新，请重新预览替换。");
    }
}

public static partial class WordSdk
{
    /// <summary>Searches a Word snapshot in document order, retaining the exact location of each match.</summary>
    public static WordSearchResults Find(WorksSession session, WordSearchOptions options, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return Find(session.GetSnapshot(revision), options, cancellationToken);
    }

    /// <summary>Previews a literal replacement for every match. An empty replacement removes the matched text.</summary>
    public static WordReplacePreview PreviewReplace(WorksSession session, WordSearchOptions options, string replacement,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewReplace(session.GetSnapshot(revision), options, replacement, "SDK", cancellationToken);
    }

    /// <summary>Applies a preview to its original revision as a single undoable operation.</summary>
    public static EditResult ApplyReplace(WorksSession session, WordReplacePreview preview)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        preview.RequireCurrent(session.GetSnapshot());
        return preview.Edit is { } edit
            ? session.ApplyCommands(new ApplyRequest(preview.DocumentId, preview.Revision, Guid.NewGuid(), "word.search", [edit]))
            : new EditResult(preview.Revision, false, []);
    }

    internal static WordSearchResults Find(DocumentSnapshot snapshot, WordSearchOptions options, CancellationToken token) =>
        new(snapshot.Document.Id, snapshot.Revision, [.. FindWordText(snapshot, options, token).Select(hit => hit.Match)]);

    internal static WordReplacePreview PreviewReplace(DocumentSnapshot snapshot, WordSearchOptions options, string replacement,
        string author, CancellationToken token, WordSearchMatch? only = null)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        replacement = replacement.ReplaceLineEndings("\n");
        if (replacement.Length > DocumentValidation.MaximumParagraphCharacters || !TextNotes.SafeBody(replacement))
            throw new ArgumentException("替换文字包含无效字符或长度超出限制。", nameof(replacement));
        var hits = FindWordText(snapshot, options, token);
        if (only is not null) hits = [.. hits.Where(hit => hit.Match == only)];
        var document = (TextDocument)snapshot.Document;
        var paragraphs = ImmutableArray.CreateBuilder<TextRangeReplacement>();
        var replacements = ImmutableArray.CreateBuilder<WordReplacement>(hits.Length);
        var related = new SearchStoryEdits();
        var now = DateTimeOffset.UtcNow;
        long added = 0;
        foreach (var group in hits.GroupBy(hit => hit.Source))
        {
            token.ThrowIfCancellationRequested();
            var source = group.Key;
            var groupRows = new List<WordReplacement>();
            var accepted = new List<WordReplacement>();
            long length = source.Text.Length;
            foreach (var (_, match) in group)
            {
                string? blocked = null;
                if (match.Text != replacement)
                {
                    blocked = source.Paragraph is { } paragraph
                        ? ReplaceTextRanges.Blocked(document, paragraph, new(paragraph.Id, match.Start, match.Text, replacement), author, now)
                        : source.Blocked(document, match);
                }
                var row = new WordReplacement(match, replacement, blocked);
                groupRows.Add(row);
                if (row.WillChange)
                {
                    accepted.Add(row);
                    length += replacement.Length - match.Text.Length;
                }
            }
            if (length > source.MaximumLength)
            {
                replacements.AddRange(groupRows.Select(row => row.WillChange ? row with { BlockedReason = "替换后的文字超出该位置的容量。" } : row));
                continue;
            }
            replacements.AddRange(groupRows);
            if (accepted.Count == 0) continue;
            added += Math.Max(0, length - source.Text.Length);
            if (added > DocumentValidation.MaximumParagraphCharacters * 8L)
                throw new ArgumentException("单次替换的新增文字量超出限制，请缩小查找范围。", nameof(replacement));
            if (source.Paragraph is { } target)
                paragraphs.AddRange(accepted.Select(row => new TextRangeReplacement(target.Id, row.Match.Start, row.Match.Text, replacement)));
            else related.Add(source, accepted);
        }
        // Update related text before paragraph edits so note and comment anchors can be rebased once.
        var edits = related.Build(document).ToBuilder();
        if (paragraphs.Count != 0) edits.Add(new ReplaceTextRanges(paragraphs.ToImmutable(), author, now));
        token.ThrowIfCancellationRequested();
        var edit = edits.Count == 0 ? null : new EditBatch(edits.ToImmutable());
        if (edit is not null) DocumentValidation.Validate(edit.ApplyChecked(document));
        return new(document.Id, snapshot.Revision, replacements.MoveToImmutable(), edit);
    }

    private static ImmutableArray<SearchHit> FindWordText(DocumentSnapshot snapshot, WordSearchOptions options, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (snapshot.Document is not TextDocument document) throw new ArgumentException("仅文字文档支持此查找操作。", nameof(snapshot));
        if (options.Query is null || options.Query.Length > 1024 || !Enum.IsDefined(options.Pattern) ||
            (options.Scope & ~WordSearchScope.All) != 0 || options.Scope == 0)
            throw new ArgumentException("查找文字长度、方式或范围无效。", nameof(options));
        if (options.Query.Length == 0 && options.Format is null) return [];

        var regex = options.Query.Length == 0 ? null : CreateSearchPattern(options);
        var selection = options.Selection is { } range ? SelectionRanges(document, range) : null;
        var results = ImmutableArray.CreateBuilder<SearchHit>();
        var startTime = Stopwatch.GetTimestamp();
        foreach (var source in SearchSources(document, options.Scope))
        {
            token.ThrowIfCancellationRequested();
            if (regex is not null && options.Pattern != WordSearchPattern.Text && Stopwatch.GetElapsedTime(startTime).TotalSeconds > 4)
                throw new InvalidOperationException("查找用时过长，请缩小查找范围或简化表达式。");
            int lower = 0, upper = source.Text.Length;
            if (selection is not null)
            {
                if (source.Paragraph is not { } paragraph || !selection.TryGetValue(paragraph.Id, out var span)) continue;
                (lower, upper) = span;
            }
            if (lower == upper || options.Format is not null && source.Paragraph is null) continue;
            var formatted = options.Format is { } filter ? FormatRanges(source, filter) : null;
            int formatIndex = 0;
            int[]? elements = null;
            if (regex is null)
            {
                foreach (var (start, end) in formatted!)
                {
                    int first = Math.Max(start, lower), last = Math.Min(end, upper);
                    if (last > first && Boundary(source.Text, first, ref elements) && Boundary(source.Text, last, ref elements))
                        Add(first, last);
                }
                continue;
            }
            var (scan, map) = options.IgnoreWidth ? FoldSearchWidth(source.Text) : (source.Text, null);
            try
            {
                foreach (Match match in regex.Matches(scan))
                {
                    token.ThrowIfCancellationRequested();
                    if (match.Length == 0) continue;
                    int first = map is null ? match.Index : map[match.Index];
                    int last = map is null ? match.Index + match.Length : map[match.Index + match.Length];
                    if (first < lower || last > upper || last <= first || !Boundary(source.Text, first, ref elements) ||
                        !Boundary(source.Text, last, ref elements)) continue;
                    if (formatted is not null)
                    {
                        while (formatIndex < formatted.Count && formatted[formatIndex].End <= first) formatIndex++;
                        if (formatIndex == formatted.Count) break;
                        var span = formatted[formatIndex];
                        if (first < span.Start || last > span.End) continue;
                    }
                    Add(first, last);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                throw new InvalidOperationException("此表达式的匹配超时，请缩小查找范围或简化表达式。");
            }

            void Add(int first, int last)
            {
                if (last <= first) return;
                if (results.Count == ReplaceTextRanges.MaximumRanges)
                    throw new InvalidOperationException("结果超过 20,000 处，请缩小查找范围。");
                string before = Context(source.Text, Math.Max(0, first - 24), first, leading: true);
                string after = Context(source.Text, last, Math.Min(source.Text.Length, last + 48), leading: false);
                results.Add(new(source, new(source.Location, first, source.Text[first..last], before, after)));
            }
        }
        return results.ToImmutable();
    }

    private static string Context(string text, int start, int end, bool leading)
    {
        if (start < end && char.IsLowSurrogate(text[start])) start++;
        if (end > start && char.IsHighSurrogate(text[end - 1])) end--;
        return (leading && start > 0 ? "…" : "") + text[start..end] + (!leading && end < text.Length ? "…" : "");
    }

    private static Regex CreateSearchPattern(WordSearchOptions options)
    {
        string query = options.IgnoreWidth && options.Pattern == WordSearchPattern.Text ? FoldSearchWidth(options.Query).Text : options.Query;
        string expression = options.Pattern switch
        {
            WordSearchPattern.Text => Regex.Escape(query),
            WordSearchPattern.Wildcard => Wildcard(query, options.IgnoreWidth),
            _ => query
        };
        if (options.MatchWholeWord) expression = @"(?<![\p{L}\p{N}\p{M}_])(?:" + expression + @")(?![\p{L}\p{N}\p{M}_])";
        try
        {
            return new Regex(expression, RegexOptions.CultureInvariant | (options.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase),
                TimeSpan.FromMilliseconds(180));
        }
        catch (ArgumentException)
        {
            throw new ArgumentException("表达式语法无效，请检查括号与转义。", nameof(options));
        }
    }

    private static string Wildcard(string query, bool ignoreWidth)
    {
        const string character = @"(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|[^\r\n\uD800-\uDFFF])\p{M}*";
        var pattern = new StringBuilder();
        var literal = new StringBuilder();
        for (int index = 0; index < query.Length; index++)
        {
            char current = query[index];
            if (current == '\\' && index + 1 < query.Length) literal.Append(query[++index]);
            else if (current is '*' or '?')
            {
                Flush();
                if (current == '*')
                {
                    while (index + 1 < query.Length && query[index + 1] == '*') index++;
                    pattern.Append("(?:").Append(character).Append(index + 1 == query.Length ? ")*" : ")*?");
                }
                else pattern.Append(character);
            }
            else literal.Append(current);
        }
        Flush();
        return pattern.ToString();

        void Flush()
        {
            if (literal.Length == 0) return;
            string value = literal.ToString();
            pattern.Append(Regex.Escape(ignoreWidth ? FoldSearchWidth(value).Text : value));
            literal.Clear();
        }
    }

    private static (string Text, int[]? Boundaries) FoldSearchWidth(string input)
    {
        if (input.AsSpan().IndexOfAnyInRange('\uFF01', '\uFF9F') < 0 && !input.Contains('\u3000')) return (input, null);
        var text = new StringBuilder(input.Length);
        var offsets = new List<int>(input.Length + 1) { 0 };
        var elements = StringInfo.GetTextElementEnumerator(input);
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            string folded = element[0] switch
            {
                >= '\uFF01' and <= '\uFF5E' => (char)(element[0] - 0xFEE0) + element[1..],
                '\u3000' => " " + element[1..],
                >= '\uFF61' and <= '\uFF9F' => element.Normalize(NormalizationForm.FormKC),
                _ => element
            };
            text.Append(folded);
            for (int index = 1; index < folded.Length; index++) offsets.Add(-1);
            offsets.Add(elements.ElementIndex + element.Length);
        }
        return (text.ToString(), offsets.ToArray());
    }

    private static bool Boundary(string text, int offset, ref int[]? elements)
    {
        if (offset == 0 || offset == text.Length) return true;
        if (offset < 0) return false;
        if (text[offset - 1] < 128 && text[offset] < 128 && !(text[offset - 1] == '\r' && text[offset] == '\n')) return true;
        elements ??= StringInfo.ParseCombiningCharacters(text);
        return Array.BinarySearch(elements, offset) >= 0;
    }

    private static Dictionary<Guid, (int Start, int End)> SelectionRanges(TextDocument document, WordSearchSelection range)
    {
        ArgumentNullException.ThrowIfNull(range.Start);
        ArgumentNullException.ThrowIfNull(range.End);
        var results = new Dictionary<Guid, (int, int)>();
        bool inside = false;
        foreach (var paragraph in ParagraphsInReadingOrder(document))
        {
            if (paragraph.Id == range.Start.ParagraphId) inside = true;
            if (!inside) continue;
            string text = paragraph.Text;
            int first = paragraph.Id == range.Start.ParagraphId ? range.Start.Offset : 0;
            int last = paragraph.Id == range.End.ParagraphId ? range.End.Offset : text.Length;
            if (first < 0 || last < first || last > text.Length) break;
            int[]? elements = null;
            if (!Boundary(text, first, ref elements) || !Boundary(text, last, ref elements)) break;
            results[paragraph.Id] = (first, last);
            if (paragraph.Id == range.End.ParagraphId) return results;
        }
        throw new ArgumentException("所选文字范围无效。", nameof(range));
    }

    private static List<(int Start, int End)> FormatRanges(SearchSource source, WordSearchFormat filter)
    {
        var result = new List<(int Start, int End)>();
        foreach (var segment in TextNavigation.Segments(source.Paragraph!))
        {
            if (segment.Run.Text.Length == 0 || segment.Run.Equation is not null || segment.Run.ContentControl is not null) continue;
            var format = source.Styles!.EffectiveRun(segment.Run.Format, source.Style!, segment.Link is not null);
            if (filter.Bold is { } bold && format.Bold != bold || filter.Italic is { } italic && format.Italic != italic ||
                filter.Underline is { } underline && format.Underline != underline) continue;
            int end = segment.Offset + segment.Run.Text.Length;
            if (result.Count > 0 && result[^1].End == segment.Offset) result[^1] = (result[^1].Start, end);
            else result.Add((segment.Offset, end));
        }
        return result;
    }

    private sealed record SearchHit(SearchSource Source, WordSearchMatch Match);
}
