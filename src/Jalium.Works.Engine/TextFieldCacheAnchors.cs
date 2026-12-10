using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal readonly record struct TextCacheChange(int Start, int OldLength, int NewLength)
{
    internal int End => Start + OldLength;
}

internal static class TextFieldCacheAnchors
{
    internal static TextDocument Rebase(TextDocument before, TextDocument document, IReadOnlyDictionary<Guid, List<TextCacheChange>> changes,
        bool detachConsumedComments = false)
    {
        if (changes.Count == 0) return document;
        var story = document.CommentThreads.IsEmpty ? null : new TextCommentStory(before);
        var rebased = TextNavigation.RemapBookmarks(before, document, changes);
        rebased = TextNavigation.RemapTableBookmarks(before, rebased, change: null, navigationSupplied: false);
        return rebased with
        {
            Notes = Map(document.Notes, note => note with { Offset = Point(note.ParagraphId, note.Offset) }),
            EditableRanges = Map(document.EditableRanges, range => range with
            {
                Start = range.Start with { Offset = Point(range.Start.ParagraphId, range.Start.Offset) },
                End = range.End with { Offset = Point(range.End.ParagraphId, range.End.Offset, end: range.End != range.Start) }
            }),
            Revisions = Map(document.Revisions, revision =>
            {
                int start = Point(revision.ParagraphId, revision.Start);
                int end = revision.Length == 0 ? start : Point(revision.ParagraphId, revision.Start + revision.Length, end: true);
                return revision with { Start = start, Length = Math.Max(0, end - start) };
            }),
            StructureRevisions = document.StructureRevisions.Any(item => item is TextBoundaryRevision { RemovedOffset: not null })
                ? Map(document.StructureRevisions, item => item is TextBoundaryRevision { RemovedOffset: { } offset } mark
                    ? mark with { RemovedOffset = Point(mark.ParagraphId, offset, end: true) } : item)
                : document.StructureRevisions,
            CommentThreads = Map(document.CommentThreads, RebaseComment)
        };

        TextCommentThread RebaseComment(TextCommentThread thread)
        {
            var anchor = thread.Anchor;
            if (!anchor.CanLocate) return thread;
            var start = anchor.StartPoint;
            var end = anchor.EndPoint;
            var mappedStart = start with { Offset = Point(start.ParagraphId, start.Offset) };
            var mappedEnd = anchor.IsPoint ? mappedStart : end with { Offset = Point(end.ParagraphId, end.Offset, end: true) };
            bool edited = false, hadText = false, survives = false;
            if (story is not null)
            {
                int first = story.Index[start.ParagraphId], last = story.Index[end.ParagraphId];
                for (int index = first; index <= last; index++)
                {
                    var paragraph = story.Paragraphs[index];
                    int from = index == first ? start.Offset : 0;
                    int to = index == last ? end.Offset : paragraph.Text.Length;
                    if (to <= from) continue;
                    hadText = true;
                    if (!changes.TryGetValue(paragraph.Id, out var ranges))
                    {
                        survives = true;
                        continue;
                    }
                    edited |= ranges.Any(change => change.Start < to && change.End > from);
                    survives |= !detachConsumedComments || !ConsumesQuote(from, to, ranges);
                }
            }
            if (detachConsumedComments && hadText && !survives)
                return thread with { Anchor = anchor.Detach(TextCommentAnchorState.TextRemoved) with { Start = mappedStart.Offset } };
            if (mappedEnd.ParagraphId == mappedStart.ParagraphId && mappedEnd.Offset < mappedStart.Offset)
                mappedEnd = mappedStart;
            return thread with
            {
                Anchor = anchor.WithRange(mappedStart, mappedEnd) with { State = edited ? TextCommentAnchorState.Edited : anchor.State }
            };
        }

        int Point(Guid paragraph, int offset, bool end = false)
        {
            if (!changes.TryGetValue(paragraph, out var ranges)) return offset;
            foreach (var change in ranges)
            {
                if (offset < change.Start || offset == change.Start && end) continue;
                if (offset >= change.End) offset += change.NewLength - change.OldLength;
                else if (offset > change.Start) offset = change.Start + (end ? change.NewLength : 0);
            }
            return offset;
        }
    }

    private static bool ConsumesQuote(int start, int end, List<TextCacheChange> ranges)
    {
        int covered = start;
        for (int index = ranges.Count - 1; index >= 0; index--)
        {
            var change = ranges[index];
            if (change.Start > covered) return false;
            covered = Math.Max(covered, change.End);
            if (covered >= end) return true;
        }
        return false;
    }

    private static ImmutableArray<T> Map<T>(ImmutableArray<T> values, Func<T, T> replace) =>
        values.IsEmpty ? values : [.. values.Select(replace)];
}
