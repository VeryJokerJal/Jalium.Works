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
    bool IgnoreWidth = false, WordSearchFormat? Format = null, WordSearchSelection? Selection = null)
{
    /// <summary>Limits the search to the union of this revision's page selection ranges.</summary>
    public WordPageTextSelection? PageSelection { get; init; }

    /// <summary>Searches consecutive paragraphs in one story. Text and wildcard patterns accept paragraph and line break codes.</summary>
    public bool AcrossParagraphs { get; init; }
}

/// <summary>Identifies one text fragment. Offsets are UTF-16 indices in that fragment.</summary>
public sealed record WordSearchLocation(WordSearchStory Story, string Label, Guid? ParagraphId = null, Guid? TableId = null,
    Guid? CellId = null, Guid? ItemId = null, Guid? ContainerId = null, WordPageBandVariant? BandVariant = null, int FragmentIndex = 0,
    int AnchorOffset = 0);

public sealed record WordSearchMatch(WordSearchLocation Location, int Start, string Text, string Before, string After)
{
    /// <summary>The exclusive endpoint when a match continues into another paragraph.</summary>
    public TextRangePoint? EndParagraph { get; init; }

    /// <summary>The logical source range for a match in the body or a table cell.</summary>
    public WordTextRange? SourceRange => Location is { Story: WordSearchStory.Body or WordSearchStory.TableCell, ParagraphId: { } id }
        ? new(new(id, Start), EndParagraph ?? new(id, Start + Text.Length)) : null;
}
public sealed record WordSearchResults(Guid DocumentId, long Revision, ImmutableArray<WordSearchMatch> Matches);
public sealed record WordReplacement(WordSearchMatch Match, string Replacement, string? BlockedReason)
{
    public bool WillChange => BlockedReason is null && Match.Text != Replacement;
}

public sealed class WordReplacePreview
{
    private readonly DocumentSnapshot _snapshot;

    internal WordReplacePreview(DocumentSnapshot snapshot, ImmutableArray<WordReplacement> replacements, DocumentEdit? edit)
    {
        _snapshot = snapshot;
        DocumentId = snapshot.Document.Id;
        Revision = snapshot.Revision;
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
        if (!ReferenceEquals(snapshot.Document, _snapshot.Document) || snapshot.Revision != Revision)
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
        ArgumentNullException.ThrowIfNull(options);
        return Find(session.GetSnapshot(revision ?? options.PageSelection?.Revision), options, cancellationToken);
    }

    /// <summary>Previews a literal replacement for every match. An empty replacement removes the matched text.</summary>
    public static WordReplacePreview PreviewReplace(WorksSession session, WordSearchOptions options, string replacement,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        return PreviewReplace(session.GetSnapshot(revision ?? options.PageSelection?.Revision), options, replacement, "SDK", cancellationToken);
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
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(replacement);
        bool marked = options.AcrossParagraphs;
        replacement = marked ? DecodeBreakCodes(replacement) : replacement.ReplaceLineEndings("\n");
        string written = marked ? replacement.Replace('\v', '\n') : replacement;
        if (replacement.Length > DocumentValidation.MaximumParagraphCharacters || !TextNotes.SafeBody(written))
            throw new ArgumentException("替换文字包含无效字符或长度超出限制。", nameof(replacement));

        var hits = FindWordText(snapshot, options, token);
        if (only is not null) hits = [.. hits.Where(hit => hit.Match == only)];
        var document = (TextDocument)snapshot.Document;
        var paragraphs = ImmutableArray.CreateBuilder<TextRangeReplacement>();
        var replacements = new Dictionary<WordSearchMatch, WordReplacement>();
        var related = new SearchStoryEdits();
        var now = DateTimeOffset.UtcNow;
        bool insertsParagraph = marked && replacement.Contains('\n');
        var structural = hits.Where(SpansParagraphs).ToArray();
        long added = 0;

        foreach (var group in hits.Where(hit => !SpansParagraphs(hit)).GroupBy(hit => hit.Source))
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
                    if (source.Paragraph is { } paragraph)
                        blocked = ReplaceTextRanges.Blocked(document, paragraph, TextEdit(source, match), author, now);
                    else if (insertsParagraph)
                        blocked = "此位置支持手动换行，段落拆分可用于正文和表格单元格。";
                    else blocked = source.Blocked(document, match);
                }
                var row = new WordReplacement(match, replacement, blocked);
                groupRows.Add(row);
                if (!row.WillChange) continue;
                accepted.Add(row);
                length += written.Length - match.Text.Length;
            }
            if (length > source.MaximumLength)
            {
                foreach (var row in groupRows)
                    replacements.Add(row.Match, row.WillChange ? row with { BlockedReason = "替换后的文字超出该位置的容量。" } : row);
                continue;
            }
            foreach (var row in groupRows) replacements.Add(row.Match, row);
            if (accepted.Count == 0) continue;
            CheckGrowth(length - source.Text.Length);
            if (source.Paragraph is not null)
                paragraphs.AddRange(accepted.Select(row => TextEdit(source, row.Match)));
            else related.Add(source, accepted.Select(row => row with { Replacement = written }).ToList());
        }

        // Update related text before paragraph edits so note and comment anchors can be rebased once.
        var edits = related.Build(document).ToBuilder();
        if (paragraphs.Count != 0) edits.Add(new ReplaceTextRanges(paragraphs.ToImmutable(), author, now));
        token.ThrowIfCancellationRequested();
        if (edits.Count != 0) document = (TextDocument)new EditBatch(edits.ToImmutable()).ApplyChecked(document);

        if (structural.Length != 0)
        {
            var shifts = paragraphs.ToLookup(range => range.ParagraphId);
            for (int index = structural.Length - 1; index >= 0; index--)
            {
                token.ThrowIfCancellationRequested();
                var match = structural[index].Match;
                var row = new WordReplacement(match, replacement, null);
                if (row.WillChange && match.SourceRange is { } range)
                {
                    CheckGrowth(replacement.Length - match.Text.Length);
                    try
                    {
                        var plan = WordTextEditing.Prepare(document, Shift(range.Start), Shift(range.End), replacement,
                            author, markedBreaks: marked);
                        if (plan.Edit is { } step)
                        {
                            document = (TextDocument)step.ApplyChecked(document);
                            edits.Add(step);
                        }
                    }
                    catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException)
                    {
                        row = row with { BlockedReason = error.Message };
                    }
                }
                replacements.Add(match, row);
            }

            TextRangePoint Shift(TextRangePoint point) => point with
            {
                Offset = point.Offset + shifts[point.ParagraphId]
                    .Where(range => range.Start + range.Original.Length <= point.Offset)
                    .Sum(range => range.Replacement.Length - range.Original.Length)
            };
        }

        token.ThrowIfCancellationRequested();
        if (edits.Count != 0) DocumentValidation.Validate(document);
        return new(snapshot, [.. hits.Select(hit => replacements[hit.Match])],
            edits.Count == 0 ? null : new EditBatch(edits.ToImmutable()));

        bool SpansParagraphs(SearchHit hit) => hit.Match.EndParagraph is not null || insertsParagraph && hit.Source.Paragraph is not null;

        TextRangeReplacement TextEdit(SearchSource source, WordSearchMatch match) =>
            new(source.Paragraph!.Id, match.Start, source.Text.Substring(match.Start, match.Text.Length), written);

        void CheckGrowth(long change)
        {
            added += Math.Max(0, change);
            if (added > DocumentValidation.MaximumParagraphCharacters * 8L)
                throw new ArgumentException("单次替换的新增文字量超出限制，请缩小查找范围。", nameof(replacement));
        }
    }

    private static ImmutableArray<SearchHit> FindWordText(DocumentSnapshot snapshot, WordSearchOptions options, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (snapshot.Document is not TextDocument document) throw new ArgumentException("仅文字文档支持此查找操作。", nameof(snapshot));
        if (options.Query is null || options.Query.Length > 1024 || !Enum.IsDefined(options.Pattern) ||
            (options.Scope & ~WordSearchScope.All) != 0 || options.Scope == 0)
            throw new ArgumentException("查找文字长度、方式或范围无效。", nameof(options));
        if (options is { Selection: not null, PageSelection: not null })
            throw new ArgumentException("请选择一种文字范围。", nameof(options));
        options.PageSelection?.RequireSnapshot(snapshot);
        if (options.Query.Length == 0 && options.Format is null) return [];

        var regex = options.Query.Length == 0 ? null : CreateSearchPattern(options);
        var selection = SearchParagraphSelection.Create(document, options, token);
        bool across = options.AcrossParagraphs;
        var results = ImmutableArray.CreateBuilder<SearchHit>();
        var startTime = Stopwatch.GetTimestamp();
        foreach (var region in SearchRegions(document, options.Scope, across, token))
        {
            token.ThrowIfCancellationRequested();
            CheckDuration();
            if (region.Text.Length == 0 || options.Format is not null && region.Sources[0].Paragraph is null) continue;

            var formatted = options.Format is { } filter ? region.FormatSpans(filter) : null;
            var (scan, map) = regex is not null && options.IgnoreWidth ? FoldSearchWidth(region.Text) : (region.Text, null);
            int[]? elements = null;
            int formatIndex = 0, mapIndex = 0;
            if (selection is null) Scan(new(0, region.Text.Length));
            else foreach (var span in selection.Intersect(region)) Scan(span);

            void Scan(WordParagraphSpan span)
            {
                if (span.Start == span.End) return;
                if (regex is null)
                {
                    while (formatIndex < formatted!.Count && formatted[formatIndex].Start < span.End)
                    {
                        var (start, end) = formatted[formatIndex];
                        int first = Math.Max(start, span.Start), last = Math.Min(end, span.End);
                        if (last > first && region.IsBoundary(first, ref elements) && region.IsBoundary(last, ref elements))
                            Add(first, last);
                        if (end > span.End) break;
                        formatIndex++;
                    }
                    return;
                }
                int lower = FoldedOffset(span.Start), upper = FoldedOffset(span.End);
                // Keep whole-word checks relative to the original text when a selection cuts through a word.
                if (options.MatchWholeWord)
                {
                    while (lower > 0 && lower < upper && WordCharacter(scan[lower - 1]) && WordCharacter(scan[lower])) lower++;
                    while (upper < scan.Length && upper > lower && WordCharacter(scan[upper - 1]) && WordCharacter(scan[upper])) upper--;
                }
                if (lower >= upper) return;

                try
                {
                    for (var match = regex.Match(scan, lower, upper - lower); match.Success; match = match.NextMatch())
                    {
                        token.ThrowIfCancellationRequested();
                        CheckDuration();
                        if (match.Length == 0) continue;
                        int first = map is null ? match.Index : map[match.Index];
                        int last = map is null ? match.Index + match.Length : map[match.Index + match.Length];
                        if (first < span.Start || last > span.End || last <= first || !region.IsBoundary(first, ref elements) ||
                            !region.IsBoundary(last, ref elements)) continue;
                        if (formatted is not null)
                        {
                            while (formatIndex < formatted.Count && formatted[formatIndex].End <= first) formatIndex++;
                            if (formatIndex == formatted.Count) break;
                            var format = formatted[formatIndex];
                            if (first < format.Start || last > format.End) continue;
                        }
                        Add(first, last);
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    throw new InvalidOperationException("此表达式的匹配超时，请缩小查找范围或简化表达式。");
                }
            }

            int FoldedOffset(int offset)
            {
                if (map is null) return offset;
                if (offset == region.Text.Length) return map.Length - 1;
                while (mapIndex < map.Length && map[mapIndex] != offset) mapIndex++;
                return mapIndex;
            }

            void Add(int first, int last)
            {
                token.ThrowIfCancellationRequested();
                if (results.Count == ReplaceTextRanges.MaximumRanges)
                    throw new InvalidOperationException("结果超过 20,000 处，请缩小查找范围。");
                results.Add(region.Match(first, last));
            }
        }
        return results.ToImmutable();

        void CheckDuration()
        {
            if (regex is not null && options.Pattern != WordSearchPattern.Text && Stopwatch.GetElapsedTime(startTime).TotalSeconds > 4)
                throw new InvalidOperationException("查找用时过长，请缩小查找范围或简化表达式。");
        }

        static bool WordCharacter(char value) => char.GetUnicodeCategory(value) is UnicodeCategory.UppercaseLetter or
            UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or
            UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber or
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark || value == '_';
    }

    private static string Context(string text, int start, int end, bool leading)
    {
        if (start < end && char.IsLowSurrogate(text[start])) start++;
        if (end > start && char.IsHighSurrogate(text[end - 1])) end--;
        return (leading && start > 0 ? "…" : "") + text[start..end] + (!leading && end < text.Length ? "…" : "");
    }

    private static Regex CreateSearchPattern(WordSearchOptions options)
    {
        string query = options.AcrossParagraphs && options.Pattern != WordSearchPattern.RegularExpression
            ? DecodeBreakCodes(options.Query) : options.Query;
        if (options.IgnoreWidth && options.Pattern == WordSearchPattern.Text) query = FoldSearchWidth(query).Text;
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
        const string character = @"(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|[^\r\n\v\uD800-\uDFFF])\p{M}*";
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
