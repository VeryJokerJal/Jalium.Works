using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public enum SlideSearchPattern { Text, RegularExpression }

[Flags]
public enum SlideSearchContent
{
    Shapes = 1, Tables = 2, Notes = 4, AlternativeText = 8, ChartTitles = 16, Comments = 32,
    All = Shapes | Tables | Notes | AlternativeText | ChartTitles | Comments
}

public enum SlideTextStory { Shape, TableCell, SpeakerNotes, AlternativeText, ChartTitle, Comment }

/// <summary>Filters on the effective character style. A null member accepts either state.</summary>
public sealed record SlideSearchFormat(bool? Bold = null, bool? Italic = null, bool? Underline = null)
{
    internal bool Matches(SlideRunStyle? style, SlideRunStyle inherited) =>
        (Bold is null || Bold == (style?.Bold ?? inherited.Bold ?? false)) &&
        (Italic is null || Italic == (style?.Italic ?? inherited.Italic)) &&
        (Underline is null || Underline == (style?.Underline ?? inherited.Underline));
}

/// <summary>Restricts a search to selected objects. A selected group includes its descendants.</summary>
public sealed record SlideSearchSelection(Guid SlideId, ImmutableArray<Guid> ObjectIds, SlideTableRange? TableCells = null);

/// <summary>Searches the entire deck by default, including hidden slides and speaker notes.</summary>
public sealed record SlideSearchOptions(string Query = "", SlideSearchPattern Pattern = SlideSearchPattern.Text,
    bool MatchCase = false, SlideSearchContent Content = SlideSearchContent.All, Guid? SlideId = null,
    SlideSearchSelection? Selection = null, SlideSearchFormat? Format = null)
{
    /// <summary>Rejects query matches adjacent to a Unicode letter, number, combining mark or underscore.</summary>
    public bool MatchWholeWord { get; init; }
}

/// <summary>Identifies the review message and its anchor as they appeared at the searched revision.</summary>
public sealed record SlideSearchComment(Guid ThreadId, Guid MessageId, Guid? ReplyTo, string Author, bool Resolved,
    SlideCommentAnchorState AnchorState);

/// <summary>Table coordinates are zero-based. SlideNumber is one-based, or zero for a review on a removed slide.</summary>
public sealed record SlideSearchLocation(Guid SlideId, int SlideNumber, SlideTextStory Story, Guid? ObjectId = null,
    Guid? RootObjectId = null, int? Row = null, int? Column = null)
{
    public SlideSearchComment? Comment { get; init; }
}

/// <summary>Addresses a match using UTF-16 indices in the story's readable text.</summary>
public sealed record SlideSearchMatch(SlideSearchLocation Location, int Start, string Text, string Before, string After);
public sealed record SlideSearchResult(Guid DocumentId, long Revision, ImmutableArray<SlideSearchMatch> Matches);
public sealed record SlideReplacement(SlideSearchMatch Match, string Replacement, string? BlockedReason)
{
    public bool WillChange => BlockedReason is null && Match.Text != Replacement;
}

/// <summary>A proposed batch of literal replacements tied to one presentation session and revision.</summary>
public sealed class SlideReplacePreview
{
    private readonly DocumentSession _session;
    private readonly DocumentSnapshot _snapshot;

    internal SlideReplacePreview(DocumentSession session, DocumentSnapshot snapshot,
        ImmutableArray<SlideReplacement> replacements, DocumentEdit? edit)
    {
        _session = session;
        _snapshot = snapshot;
        Replacements = replacements;
        ChangeCount = replacements.Count(item => item.WillChange);
        Edit = edit;
    }

    public Guid DocumentId => _snapshot.Document.Id;
    public long Revision => _snapshot.Revision;
    public ImmutableArray<SlideReplacement> Replacements { get; }
    public int ChangeCount { get; }
    internal DocumentEdit? Edit { get; }

    internal void RequireCurrent(DocumentSession session, DocumentSnapshot snapshot)
    {
        if (!ReferenceEquals(_session, session))
            throw new ArgumentException("替换预览来自另一个演示文稿会话。", nameof(session));
        if (snapshot.Revision != Revision || !ReferenceEquals(_snapshot.Document, snapshot.Document))
            throw new EditConflictException("演示文稿已更新，请重新预览替换。");
    }
}

public static partial class PowerPointSdk
{
    /// <summary>Searches native shapes, table cells, notes, metadata and review messages at a fixed revision.</summary>
    public static SlideSearchResult Find(WorksSession session, SlideSearchOptions options, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return Find(session.GetSnapshot(revision), options, cancellationToken);
    }

    /// <summary>Previews literal replacements, including a reason for each match that cannot be edited.</summary>
    public static SlideReplacePreview PreviewReplace(WorksSession session, SlideSearchOptions options, string replacement,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewReplace(session.GetEditorSession(), session.GetSnapshot(revision), options, replacement, cancellationToken);
    }

    /// <summary>Applies the proposed replacements as one undoable edit at the previewed revision.</summary>
    public static EditResult ApplyReplace(WorksSession session, SlideReplacePreview preview)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        preview.RequireCurrent(session.GetEditorSession(), session.GetSnapshot());
        return preview.Edit is { } edit
            ? session.ApplyCommands(new(preview.DocumentId, preview.Revision, Guid.NewGuid(), "powerpoint.search", [edit]))
            : new EditResult(preview.Revision, false, []);
    }

    internal static SlideSearchResult Find(DocumentSnapshot snapshot, SlideSearchOptions options, CancellationToken token) =>
        new(snapshot.Document.Id, snapshot.Revision, [.. ScanSlides(snapshot, options, token).Select(hit => hit.Match)]);

    internal static SlideReplacePreview PreviewReplace(DocumentSession session, DocumentSnapshot snapshot,
        SlideSearchOptions options, string replacement, CancellationToken token, SlideSearchMatch? only = null)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        replacement = replacement.ReplaceLineEndings("\n");
        if (replacement.Length > SlideRichText.MaximumCharacters || replacement.Contains(TextEquation.Anchor) || !TextNotes.SafeBody(replacement))
            throw new ArgumentException("替换文字包含无效字符或长度超出支持范围。", nameof(replacement));

        var hits = ScanSlides(snapshot, options, token);
        if (only is not null) hits.RemoveAll(hit => hit.Match != only);
        var rows = ImmutableArray.CreateBuilder<SlideReplacement>(hits.Count);
        var updates = new List<UpdatedSlideStory>();
        long growth = 0;

        foreach (var story in hits.GroupBy(hit => hit.Source))
        {
            token.ThrowIfCancellationRequested();
            var source = story.Key;
            var replacements = story.Select(hit => new SlideReplacement(hit.Match, replacement,
                hit.Match.Text == replacement ? null : source.ProtectedReason(hit.Match))).ToArray();
            var changes = replacements.Where(item => item.WillChange).ToArray();
            if (changes.Length != 0)
            {
                long length = source.ModelLength + changes.Sum(row => (long)replacement.Length - row.Match.Text.Length);
                try
                {
                    if (length > source.MaximumLength)
                        throw new InvalidDataException("替换后的文字超出该位置的容量。");
                    if (growth + Math.Max(0, length - source.ModelLength) > SlideRichText.MaximumCharacters * 8L)
                        throw new ArgumentException("单次替换的新增文字量超出限制，请缩小查找范围。", nameof(replacement));
                    if (source.Projection is { } projection)
                    {
                        var rich = projection.Replace(changes);
                        rich.Validate();
                        updates.Add(new(source.Location, rich.PlainText, rich));
                    }
                    else
                    {
                        var text = RewriteStory(source.Text, changes);
                        if (source.Location.Story == SlideTextStory.ChartTitle &&
                            text.IndexOfAny(['\r', '\n', '\t']) >= 0)
                            throw new InvalidDataException("图表标题不接受换行符或制表符。");
                        updates.Add(new(source.Location, text, null));
                    }
                    growth += Math.Max(0, length - source.ModelLength);
                }
                catch (InvalidDataException issue)
                {
                    replacements = replacements.Select(row => row.WillChange ? row with { BlockedReason = issue.Message } : row).ToArray();
                }
            }
            rows.AddRange(replacements);
        }

        var deck = RequirePresentation(snapshot);
        var edit = updates.Count == 0 ? null : new SetSlides(RewriteSlides(deck, updates, token));
        token.ThrowIfCancellationRequested();
        if (edit is not null) DocumentValidation.Validate(edit.ApplyChecked(deck));
        return new(session, snapshot, rows.MoveToImmutable(), edit);
    }

    private static string RewriteStory(string text, IReadOnlyList<SlideReplacement> changes)
    {
        var output = new StringBuilder();
        int position = 0;
        foreach (var change in changes)
        {
            output.Append(text.AsSpan(position, change.Match.Start - position));
            output.Append(change.Replacement);
            position = change.Match.Start + change.Match.Text.Length;
        }
        return output.Append(text.AsSpan(position)).ToString();
    }

    private static ImmutableArray<Slide> RewriteSlides(PresentationDocument deck, List<UpdatedSlideStory> updates, CancellationToken token)
    {
        var bySlide = updates.ToLookup(update => update.Location.SlideId);
        return [.. deck.Slides.Select(slide =>
        {
            token.ThrowIfCancellationRequested();
            if (!bySlide.Contains(slide.Id)) return slide;
            var stories = bySlide[slide.Id];
            var byObject = stories.Where(item => item.Location.ObjectId is not null).ToLookup(item => item.Location.ObjectId!.Value);
            var objects = SlideObjectTree.Map(slide.Objects, item =>
            {
                foreach (var change in byObject[item.Id])
                {
                    item = change.Location.Story switch
                    {
                        SlideTextStory.Shape => DocumentOutput.FitSlideTextFrame(
                            change.RichText is { } rich ? item.WithRichText(rich) : item with { Text = change.Text }),
                        SlideTextStory.AlternativeText => item with { AlternateText = change.Text },
                        SlideTextStory.ChartTitle => UpdateChartTitle(item, change.Text),
                        SlideTextStory.TableCell => UpdateTableCell(item, change),
                        _ => item
                    };
                }
                return item;
            });
            return slide with
            {
                Objects = objects,
                Notes = stories.FirstOrDefault(item => item.Location.Story == SlideTextStory.SpeakerNotes)?.Text ?? slide.Notes
            };
        })];
    }

    private static SlideObject UpdateTableCell(SlideObject item, UpdatedSlideStory change)
    {
        var table = item.Table!;
        var row = change.Location.Row!.Value;
        var column = change.Location.Column!.Value;
        var cell = table.Rows[row].Cells[column];
        var updated = change.RichText is { } rich ? cell.WithRichText(rich) : cell.WithText(change.Text);
        return item with { Table = table.WithCell(row, column, updated) };
    }

    private static SlideObject UpdateChartTitle(SlideObject item, string title) => item with { Chart = item.Chart! with { Title = title } };

    private static List<SlideHit> ScanSlides(DocumentSnapshot snapshot, SlideSearchOptions options, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        var deck = RequirePresentation(snapshot);
        const int maximumQueryLength = 1_024;
        if (options.Query is null || options.Query.Length > maximumQueryLength || !Enum.IsDefined(options.Pattern) ||
            (options.Content & ~SlideSearchContent.All) != 0)
            throw new ArgumentException("查找表达式或搜索范围无效。", nameof(options));
        var format = options.Format is { Bold: null, Italic: null, Underline: null } ? null : options.Format;
        if (options.Query.Length == 0 && format is null) return [];
        Regex? pattern = CreatePattern(options);
        var comparison = options.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var watch = Stopwatch.StartNew();
        var found = new List<SlideHit>();
        foreach (var source in EnumerateSlideStories(deck, options, token))
        {
            token.ThrowIfCancellationRequested();
            CheckDuration();
            if (source.Text.Length == 0 || format is not null && source.InheritedStyle is null) continue;
            int[]? boundaries = null;
            foreach (var (start, length) in MatchStory(source, options.Query, pattern, comparison, format))
            {
                token.ThrowIfCancellationRequested();
                CheckDuration();
                if (length == 0 || !OnBoundary(start) || !OnBoundary(start + length)) continue;
                if (options.MatchWholeWord && options.Query.Length != 0 && !WholeSlideWord(source.Text, start, length)) continue;
                if (format is not null && options.Query.Length != 0 && !source.MatchesFormat(start, length, format)) continue;
                if (found.Count >= ReplaceTextRanges.MaximumRanges)
                    throw new InvalidOperationException("匹配超过 20,000 处，请缩小查找范围。");
                int end = start + length;
                found.Add(new(source, new(source.Location, start, source.Text[start..end],
                    Context(source.Text, Math.Max(0, start - 25), start, leading: true),
                    Context(source.Text, end, Math.Min(source.Text.Length, end + 38), leading: false))));
            }

            bool OnBoundary(int position) => position == source.Text.Length ||
                Array.BinarySearch(boundaries ??= StringInfo.ParseCombiningCharacters(source.Text), position) >= 0;
        }
        return found;

        void CheckDuration()
        {
            if (pattern is not null && watch.Elapsed > TimeSpan.FromSeconds(4))
                throw new InvalidOperationException("正则查找超时，请简化表达式或缩小幻灯片范围。");
        }
    }

    private static bool WholeSlideWord(string text, int start, int length)
    {
        int end = start + length;
        Rune.DecodeLastFromUtf16(text.AsSpan(0, start), out var before, out _);
        Rune.DecodeFromUtf16(text.AsSpan(end), out var after, out _);
        return !IsWord(before) && !IsWord(after);

        static bool IsWord(Rune value) => value.Value == '_' || Rune.IsLetterOrDigit(value) || Rune.GetUnicodeCategory(value) is
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or
            UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;
    }

    private static Regex? CreatePattern(SlideSearchOptions options)
    {
        if (options.Pattern != SlideSearchPattern.RegularExpression || options.Query.Length == 0) return null;
        try
        {
            return new Regex(options.Query, RegexOptions.CultureInvariant |
                (options.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase), TimeSpan.FromMilliseconds(180));
        }
        catch (ArgumentException error) { throw new ArgumentException("正则表达式无效，请检查查找文字。", nameof(options), error); }
    }

    private static IEnumerable<(int Start, int Length)> MatchStory(SlideStory source, string query, Regex? pattern,
        StringComparison comparison, SlideSearchFormat? format)
    {
        if (query.Length == 0)
        {
            if (source.Projection is { } rich)
            {
                foreach (var range in rich.FormatRanges(format!, source.InheritedStyle!)) yield return range;
            }
            else if (format!.Matches(null, source.InheritedStyle!))
                yield return (0, source.Text.Length);
            yield break;
        }

        if (pattern is null)
        {
            for (int start = 0; (start = source.Text.IndexOf(query, start, comparison)) >= 0; start += query.Length)
                yield return (start, query.Length);
            yield break;
        }

        var match = NextRegexMatch(() => pattern.Match(source.Text));
        while (match.Success)
        {
            yield return (match.Index, match.Length);
            match = NextRegexMatch(match.NextMatch);
        }
    }

    private static Match NextRegexMatch(Func<Match> find)
    {
        try { return find(); }
        catch (RegexMatchTimeoutException) { throw new InvalidOperationException("正则查找超时，请简化表达式或缩小范围。"); }
    }

    private static IEnumerable<SlideStory> EnumerateSlideStories(PresentationDocument deck, SlideSearchOptions options, CancellationToken token)
    {
        var selection = options.Selection;
        token.ThrowIfCancellationRequested();
        var comments = options.Content.HasFlag(SlideSearchContent.Comments) && selection?.TableCells is null && !deck.CommentThreads.IsEmpty
            ? deck.CommentThreads.ToLookup(thread => thread.Anchor.SlideId) : null;
        for (int i = 0; i < deck.Slides.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var slide = deck.Slides[i];
            if (options.SlideId is { } id && slide.Id != id || selection is not null && slide.Id != selection.SlideId)
                continue;
            if (selection is null && options.Content.HasFlag(SlideSearchContent.Notes))
                yield return new(new(slide.Id, i + 1, SlideTextStory.SpeakerNotes), slide.Notes, 100_000);
            var targets = comments?.Contains(slide.Id) == true ? new Dictionary<Guid, Guid>() : null;
            foreach (var item in slide.Objects)
            {
                foreach (var text in ObjectStories(slide.Id, i + 1, item, item.Id, options, selected: selection is null, targets, token))
                    yield return text;
            }
            if (targets is not null)
                foreach (var text in ReviewStories(comments![slide.Id], i + 1, targets, selection is not null, token))
                    yield return text;
        }
        if (comments is null || selection is not null) yield break;
        var remaining = deck.Slides.Select(slide => slide.Id).ToHashSet();
        foreach (var orphan in comments)
            if (!remaining.Contains(orphan.Key) && (options.SlideId is null || options.SlideId == orphan.Key))
                foreach (var text in ReviewStories(orphan, 0, null, false, token)) yield return text;
    }

    private static IEnumerable<SlideStory> ReviewStories(IEnumerable<SlideCommentThread> threads, int number,
        IReadOnlyDictionary<Guid, Guid>? targets, bool restrictToSelection, CancellationToken token)
    {
        foreach (var thread in threads)
        {
            token.ThrowIfCancellationRequested();
            var anchor = thread.Anchor;
            Guid? root = anchor.ObjectId is { } id && targets is not null && targets.TryGetValue(id, out var owner) ? owner : null;
            if (restrictToSelection && root is null) continue;
            var state = number == 0 ? SlideCommentAnchorState.SlideRemoved : anchor.ObjectId is null ? SlideCommentAnchorState.Slide :
                root is null ? SlideCommentAnchorState.ObjectRemoved : SlideCommentAnchorState.Object;
            foreach (var message in thread.Messages)
            {
                var location = new SlideSearchLocation(anchor.SlideId, number, SlideTextStory.Comment, anchor.ObjectId, root)
                {
                    Comment = new(thread.Id, message.Id, message.ReplyTo, message.Author, thread.Resolved, state)
                };
                yield return new(location, message.Body, SlideComments.MaximumBody, writable: false);
            }
        }
    }

    private static IEnumerable<SlideStory> ObjectStories(Guid slideId, int slideNumber, SlideObject item, Guid root,
        SlideSearchOptions options, bool selected, Dictionary<Guid, Guid>? targets, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var selection = options.Selection;
        selected |= selection is not null && !selection.ObjectIds.IsDefaultOrEmpty && selection.ObjectIds.Contains(item.Id);
        var content = options.Content;
        if (selected)
        {
            targets?.TryAdd(item.Id, root);
            if (selection?.TableCells is null)
            {
                if (content.HasFlag(SlideSearchContent.Shapes) && (item.Text.Length != 0 || item.RichText is not null))
                    yield return new(Location(SlideTextStory.Shape), item.Text, SlideRichText.MaximumCharacters,
                        item.RichText, new SlideRunStyle(Bold: item.Bold), writable: CanEditRichText(item));
                if (content.HasFlag(SlideSearchContent.AlternativeText) && item.AlternateText.Length != 0)
                    yield return new(Location(SlideTextStory.AlternativeText), item.AlternateText, 4096);
                if (content.HasFlag(SlideSearchContent.ChartTitles) && item.Chart is { Title.Length: > 0 } chart)
                    yield return new(Location(SlideTextStory.ChartTitle), chart.Title, 255);
            }

            if (content.HasFlag(SlideSearchContent.Tables) && item.Table is { } table)
                foreach (var placed in table.Layout(item.Bounds))
                {
                    token.ThrowIfCancellationRequested();
                    if (selection?.TableCells is { } cells && !cells.Intersects(placed.Range)) continue;
                    var cell = placed.Cell;
                    if (cell.Text.Length == 0 && cell.RichText is null) continue;
                    yield return new(Location(SlideTextStory.TableCell) with { Row = placed.Range.Top, Column = placed.Range.Left },
                        cell.Text, SlideRichText.MaximumCharacters, cell.RichText, cell.DefaultRunStyle);
                }
        }

        if (item.Group is { } group)
            foreach (var member in group.Children)
                foreach (var text in ObjectStories(slideId, slideNumber, member, root, options, selected, targets, token)) yield return text;

        SlideSearchLocation Location(SlideTextStory story) => new(slideId, slideNumber, story, item.Id, root);
    }

    private static string Context(string text, int start, int end, bool leading)
    {
        if (start < end && char.IsLowSurrogate(text[start])) start++;
        if (end > start && char.IsHighSurrogate(text[end - 1])) end--;
        return (leading && start > 0 ? "…" : "") + text[start..end] + (!leading && end < text.Length ? "…" : "");
    }

    private static PresentationDocument RequirePresentation(DocumentSnapshot state) =>
        state.Document as PresentationDocument ?? throw new ArgumentException("只有演示文稿支持查找和替换。");

    private sealed record SlideHit(SlideStory Source, SlideSearchMatch Match);
    private sealed record UpdatedSlideStory(SlideSearchLocation Location, string Text, SlideRichText? RichText);

    private sealed class SlideStory(SlideSearchLocation location, string text, int maximumLength, SlideRichText? rich = null,
        SlideRunStyle? defaults = null, bool writable = true)
    {
        internal SlideSearchLocation Location { get; } = location;
        internal SlideSearchRichText? Projection { get; } = rich is not null ? new(rich) : null;
        internal string Text => Projection?.Text ?? text;
        internal int MaximumLength => maximumLength;
        internal int ModelLength => Projection?.ModelLength ?? text.Length;
        internal SlideRunStyle? InheritedStyle => defaults;

        internal bool MatchesFormat(int start, int length, SlideSearchFormat format) =>
            Projection?.MatchesFormat(start, length, format, defaults!) ?? format.Matches(null, defaults!);

        internal string? ProtectedReason(SlideSearchMatch match) =>
            Location.Comment is not null ? "批注和回复保留审阅原文。请在批注面板中回复或处理。" :
            !writable ? "该对象的文字需要使用其编辑工具修改。" :
            Projection?.ContainsEquation(match.Start, match.Text.Length) == true ? "匹配包含公式，保留其数学结构。" : null;
    }
}
