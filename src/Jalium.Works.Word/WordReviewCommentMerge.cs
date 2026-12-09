using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

internal static class WordReviewCommentMerge
{
    private sealed record Source(TextDocument Document, TextCommentThread Thread);

    internal static Func<TextDocument, Func<Guid, bool>, CancellationToken, ImmutableArray<TextCommentThread>> Prepare(
        WordReviewContent baseline, WordReviewContent current, WordReviewContent incoming,
        Func<WordReviewPart, string, WordReviewFragment?, WordReviewFragment?, WordReviewFragment?, Guid> conflict)
    {
        var first = baseline.Document.CommentThreads;
        var left = current.Document.CommentThreads;
        var right = incoming.Document.CommentThreads;
        if (first.IsEmpty && left.IsEmpty && right.IsEmpty) return static (_, _, _) => [];
        var leftMatches = Match(first, left);
        var rightMatches = Match(first, right);
        var candidates = new List<Func<Func<Guid, bool>, Source?>>();
        for (int index = 0; index < first.Length; index++)
            Plan(first[index], leftMatches.GetValueOrDefault(index, -1), rightMatches.GetValueOrDefault(index, -1));

        var usedLeft = leftMatches.Values.ToHashSet();
        var usedRight = rightMatches.Values.ToHashSet();
        var addedLeft = left.Where((_, index) => !usedLeft.Contains(index)).ToImmutableArray();
        var addedRight = right.Where((_, index) => !usedRight.Contains(index)).ToImmutableArray();
        var sharedNew = Match(addedLeft, addedRight);
        var usedShared = sharedNew.Values.ToHashSet();
        for (int index = 0; index < addedLeft.Length; index++)
            Choose(null, new(current.Document, addedLeft[index]),
                sharedNew.TryGetValue(index, out int other) ? new(incoming.Document, addedRight[other]) : null);
        for (int index = 0; index < addedRight.Length; index++)
            if (!usedShared.Contains(index)) Choose(null, null, new(incoming.Document, addedRight[index]));

        return (document, useIncoming, token) =>
        {
            var mapped = ImmutableArray.CreateBuilder<TextCommentThread>();
            var target = TextComments.Paragraphs(document).ToDictionary(paragraph => paragraph.Id);
            foreach (var group in candidates.Select(select => select(useIncoming)).OfType<Source>().GroupBy(entry => entry.Document, ReferenceEqualityComparer.Instance))
            {
                token.ThrowIfCancellationRequested();
                var owner = group.First().Document;
                var matches = ParagraphMatches(owner, document, token);
                var originals = TextComments.Paragraphs(owner).ToDictionary(paragraph => paragraph.Id);
                var spanning = group.Where(entry => entry.Thread.Anchor.End is not null).Select(entry => entry.Thread).ToImmutableArray();
                if (!spanning.IsEmpty) mapped.AddRange(MapSpanning(owner, document, matches, target, spanning));
                foreach (var anchors in group.Where(entry => entry.Thread.Anchor.End is null).GroupBy(entry => entry.Thread.Anchor.ParagraphId))
                {
                    token.ThrowIfCancellationRequested();
                    var threads = anchors.Select(entry => entry.Thread).ToImmutableArray();
                    if (!matches.TryGetValue(anchors.Key, out Guid id) || !originals.TryGetValue(anchors.Key, out var before))
                    {
                        mapped.AddRange(threads.Select(thread => thread.Anchor.CanLocate
                            ? thread with { Anchor = thread.Anchor.Detach(TextCommentAnchorState.ParagraphRemoved) }
                            : thread));
                        continue;
                    }
                    var after = target[id];
                    var renamed = before with { Id = id };
                    threads = [.. threads.Select(thread => thread with { Anchor = thread.Anchor with { ParagraphId = id } })];
                    var miniature = new TextDocument(document.Id, [renamed], document.Page) { CommentThreads = threads };
                    string text = renamed.Text;
                    foreach (var edit in WordTextDifferences.Find(id, text, after.Text).Reverse())
                    {
                        text = text[..edit.Start] + edit.Replacement + text[(edit.Start + edit.Original.Length)..];
                        miniature = TextComments.Remap(miniature, miniature with { Paragraphs = [renamed with { Runs = [new(text)] }] });
                    }
                    mapped.AddRange(miniature.CommentThreads);
                }
            }
            return mapped.ToImmutable();
        };

        void Plan(TextCommentThread baselineThread, int localIndex, int remoteIndex) =>
            Choose(baselineThread, localIndex < 0 ? null : new(current.Document, left[localIndex]),
                remoteIndex < 0 ? null : new(incoming.Document, right[remoteIndex]));

        void Choose(TextCommentThread? original, Source? ours, Source? theirs)
        {
            if (Equal(ours?.Thread, theirs?.Thread)) { candidates.Add(_ => ours ?? theirs); return; }
            if (Equal(original, ours?.Thread)) { candidates.Add(_ => theirs); return; }
            if (Equal(original, theirs?.Thread)) { candidates.Add(_ => ours); return; }
            if (original is not null && ours is not null && theirs is not null && Combine(original, ours, theirs) is { } combined)
            {
                candidates.Add(_ => combined);
                return;
            }
            var a = Fragment(baseline, original);
            var b = Fragment(current, ours?.Thread);
            var c = Fragment(incoming, theirs?.Thread);
            var id = conflict(WordReviewPart.Comment, (a ?? b ?? c)!.Location, a, b, c);
            candidates.Add(decide => decide(id) ? theirs : ours);
        }
    }

    private static ImmutableArray<TextCommentThread> MapSpanning(TextDocument source, TextDocument target,
        Dictionary<Guid, Guid> matches, Dictionary<Guid, TextParagraph> targetParagraphs, ImmutableArray<TextCommentThread> threads)
    {
        var identities = new Dictionary<Guid, Guid>();
        var paragraphs = TextNavigation.Story(source).Select(paragraph =>
        {
            // Keep unmatched paragraphs in the old story so remapping can recognize removed endpoints.
            // Avoid reusing an identity that would resolve to a different paragraph in the new story.
            var id = matches.TryGetValue(paragraph.Id, out var mapped) ? mapped :
                targetParagraphs.ContainsKey(paragraph.Id) ? Guid.NewGuid() : paragraph.Id;
            identities.Add(paragraph.Id, id);
            return paragraph with { Id = id };
        }).ToImmutableArray();
        var before = new TextDocument(source.Id, paragraphs, source.Page)
        {
            CommentThreads = [.. threads.Select(thread =>
            {
                var anchor = thread.Anchor;
                if (!anchor.CanLocate) return thread;
                return thread with { Anchor = anchor.WithRange(Point(anchor.StartPoint), Point(anchor.EndPoint)) };
            })]
        };
        var after = TextComments.Remap(before, target);
        return after.CommentThreads;

        TextRangePoint Point(TextRangePoint point) => point with { ParagraphId = identities[point.ParagraphId] };
    }

    private static WordReviewFragment? Fragment(WordReviewContent owner, TextCommentThread? thread)
    {
        if (thread is null) return null;
        var summary = WordReviewContent.Excerpt(thread.Messages[^1].Body);
        var anchor = thread.Anchor;
        var paragraph = TextComments.Paragraphs(owner.Document).FirstOrDefault(item => item.Id == anchor.ParagraphId);
        if (paragraph is null || !anchor.CanLocate) return new("批注线程", summary);
        int length = anchor.End is null ? anchor.Length : paragraph.Text.Length - anchor.Start;
        return owner.Paragraph(paragraph, anchor.Start, length, summary);
    }

    private static bool Equal(TextCommentThread? left, TextCommentThread? right) => ReferenceEquals(left, right) ||
        left is not null && right is not null && WordReviewContent.Same(left, right with { Id = left.Id });

    private static Dictionary<int, int> Match(ImmutableArray<TextCommentThread> before, ImmutableArray<TextCommentThread> after)
    {
        var identities = after.Select((thread, index) => (thread.Id, index)).ToDictionary(item => item.Id, item => item.index);
        var matches = new Dictionary<int, int>();
        for (int index = 0; index < before.Length; index++)
            if (identities.TryGetValue(before[index].Id, out int target)) matches.Add(index, target);
        var originals = before.Select((thread, index) => (thread, index)).Where(item => !matches.ContainsKey(item.index))
            .GroupBy(item => Key(item.thread)).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().index);
        var used = matches.Values.ToHashSet();
        foreach (var group in after.Select((thread, index) => (thread, index)).Where(item => !used.Contains(item.index)).GroupBy(item => Key(item.thread))
            .Where(group => group.Count() == 1))
            if (originals.TryGetValue(group.Key, out int old)) matches.Add(old, group.Single().index);
        return matches;

        static (string Author, string Body, DateTimeOffset? CreatedAt, string Quote) Key(TextCommentThread thread) =>
            (thread.Messages[0].Author, thread.Messages[0].Body, thread.Messages[0].CreatedAt, thread.Anchor.OriginalQuote);
    }

    private static Source? Combine(TextCommentThread baseline, Source current, Source incoming)
    {
        var a = current.Thread;
        var b = incoming.Thread;
        int length = baseline.Messages.Length;
        if (a.Messages.Length < length || b.Messages.Length < length ||
            !baseline.Messages.Zip(a.Messages.Take(length)).All(pair => SameMessage(pair.First, pair.Second)) ||
            !baseline.Messages.Zip(b.Messages.Take(length)).All(pair => SameMessage(pair.First, pair.Second)) ||
            a.Anchor.ParagraphId != b.Anchor.ParagraphId || a.Anchor.End?.ParagraphId != b.Anchor.End?.ParagraphId ||
            a.Anchor.OriginalQuote != b.Anchor.OriginalQuote ||
            !a.Anchor.CanLocate || !b.Anchor.CanLocate) return null;
        bool changedLeft = a.Resolved != baseline.Resolved || !a.History.SequenceEqual(baseline.History);
        bool changedRight = b.Resolved != baseline.Resolved || !b.History.SequenceEqual(baseline.History);
        if (changedLeft && changedRight && !a.History.SequenceEqual(b.History)) return null;
        var status = changedRight ? b : a;
        var messages = a.Messages.ToBuilder();
        var known = a.Messages.ToDictionary(message => message.Id);
        var remap = new Dictionary<Guid, Guid>();
        for (int index = 0; index < length; index++) remap.Add(b.Messages[index].Id, a.Messages[index].Id);
        foreach (var reply in b.Messages.Skip(length))
        {
            if (known.TryGetValue(reply.Id, out var existing))
            {
                if (!SameMessage(existing, reply)) return null;
            }
            else
            {
                Guid parent = reply.ReplyTo is { } original && remap.TryGetValue(original, out var translated) ? translated : a.Messages[0].Id;
                messages.Add(reply with { ReplyTo = parent });
            }
            remap.Add(reply.Id, reply.Id);
        }
        return new(current.Document, a with { Messages = messages.ToImmutable(), Resolved = status.Resolved, History = status.History });

        static bool SameMessage(TextCommentMessage a, TextCommentMessage b) =>
            WordReviewContent.Same(a, b with { Id = a.Id, ReplyTo = a.ReplyTo });
    }

    private static Dictionary<Guid, Guid> ParagraphMatches(TextDocument original, TextDocument merged, CancellationToken token)
    {
        var result = new Dictionary<Guid, Guid>();
        Add(original.Paragraphs, merged.Paragraphs);
        foreach (var table in WordReviewAlignment.Tables(original.Tables, merged.Tables, token))
        {
            var a = original.Tables[table.Before];
            var b = merged.Tables[table.After];
            foreach (var row in WordReviewAlignment.Rows(a.Rows, b.Rows, token))
            {
                var left = a.Rows[row.Before].Cells;
                var right = b.Rows[row.After].Cells;
                foreach (var cell in WordReviewAlignment.Cells(left, right, token)) Add(left[cell.Before].Paragraphs, right[cell.After].Paragraphs);
            }
        }
        return result;

        void Add(ImmutableArray<TextParagraph> before, ImmutableArray<TextParagraph> after)
        {
            var uniqueBefore = before.Where(item => item.Text.Length > 0).GroupBy(item => item.Text).Where(group => group.Count() == 1)
                .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            var uniqueAfter = after.Where(item => item.Text.Length > 0).GroupBy(item => item.Text).Where(group => group.Count() == 1)
                .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var pair in WordReviewAlignment.Paragraphs(before, after, token))
            {
                var a = before[pair.Before];
                var b = after[pair.After];
                if (a.Id == b.Id || a.NativeParagraphId is { } native && b.NativeParagraphId == native ||
                    a.Text == b.Text && uniqueBefore.Contains(a.Text) && uniqueAfter.Contains(b.Text))
                    result.TryAdd(a.Id, b.Id);
            }
        }
    }
}
