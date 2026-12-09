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
        return TextNavigation.RemapBookmarks(before, document, changes) with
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
            StructureRevisions = document.StructureRevisions.Any(item => item is TextParagraphBoundaryRevision { RemovedOffset: not null })
                ? Map(document.StructureRevisions, item => item is TextParagraphBoundaryRevision { RemovedOffset: { } offset } mark
                    ? mark with { RemovedOffset = Point(mark.ParagraphId, offset, end: true) } : item)
                : document.StructureRevisions,
            CommentThreads = Map(document.CommentThreads, thread =>
            {
                var anchor = thread.Anchor;
                if (!anchor.CanLocate || !changes.TryGetValue(anchor.ParagraphId, out var ranges)) return thread;
                int start = Point(anchor.ParagraphId, anchor.Start);
                if (detachConsumedComments && ConsumesQuote(anchor, ranges))
                    return thread with { Anchor = anchor with { Start = start, Length = 0, State = TextCommentAnchorState.TextRemoved } };
                int end = Point(anchor.ParagraphId, anchor.Start + anchor.Length, end: true);
                bool edited = ranges.Any(change => change.Start < anchor.Start + anchor.Length && change.End > anchor.Start);
                return thread with { Anchor = anchor with { Start = start, Length = Math.Max(0, end - start),
                    State = edited ? TextCommentAnchorState.Edited : anchor.State } };
            })
        };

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

    private static bool ConsumesQuote(TextCommentAnchor anchor, List<TextCacheChange> ranges)
    {
        if (anchor.Length == 0) return false;
        int covered = anchor.Start;
        for (int index = ranges.Count - 1; index >= 0; index--)
        {
            var change = ranges[index];
            if (change.Start > covered) return false;
            covered = Math.Max(covered, change.End);
            if (covered >= anchor.Start + anchor.Length) return true;
        }
        return false;
    }

    private static ImmutableArray<T> Map<T>(ImmutableArray<T> values, Func<T, T> replace) =>
        values.IsEmpty ? values : [.. values.Select(replace)];
}
