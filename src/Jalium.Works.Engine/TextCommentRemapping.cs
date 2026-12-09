using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public static partial class TextComments
{
    internal static TextDocument Remap(TextDocument previous, TextDocument replacement,
        (Guid Paragraph, int Start, int OldEnd, int NewEnd)? exact = null)
    {
        if (previous.CommentThreads.IsEmpty) return replacement;
        var old = new TextCommentStory(previous);
        var current = new TextCommentStory(replacement);
        var edits = new Dictionary<Guid, CommentEdit?>();
        var threads = previous.CommentThreads.Select(thread => thread with { Anchor = Move(thread.Anchor) }).ToImmutableArray();
        return replacement with { CommentThreads = threads };

        TextCommentAnchor Move(TextCommentAnchor anchor)
        {
            if (!anchor.CanLocate) return anchor;
            if (anchor.End is not { } end)
                return current.Index.ContainsKey(anchor.ParagraphId)
                    ? MoveLocal(anchor, EditAt(anchor.ParagraphId))
                    : anchor.Detach(TextCommentAnchorState.ParagraphRemoved);

            int first = old.Index[anchor.ParagraphId], last = old.Index[end.ParagraphId];
            TextRangePoint? startPoint = null, endPoint = null;
            int lastSurvivor = -1;
            bool edited = false, hadText = false, keptText = false;
            for (int index = first; index <= last; index++)
            {
                var source = old.Paragraphs[index];
                int start = index == first ? anchor.Start : 0;
                int length = (index == last ? end.Offset : source.Text.Length) - start;
                hadText |= length > 0;
                if (!current.Index.TryGetValue(source.Id, out int targetIndex))
                {
                    edited = true;
                    continue;
                }
                if (targetIndex <= lastSurvivor) return anchor.Detach(TextCommentAnchorState.AmbiguousEdit);
                lastSurvivor = targetIndex;

                var local = new TextCommentAnchor(source.Id, start, length, anchor.OriginalQuote, anchor.State);
                var edit = EditAt(source.Id);
                if (index == last && local.IsPoint && edit is { } insertion &&
                    insertion.Start == local.Start && insertion.OldEnd == local.Start) edit = null;
                var mapped = MoveLocal(local, edit);
                if (mapped.State == TextCommentAnchorState.AmbiguousEdit)
                {
                    if (start != 0 || length != source.Text.Length) return anchor.Detach(mapped.State);
                    // A repeated edit inside a fully selected paragraph cannot move either selection boundary.
                    int newLength = current.Paragraphs[targetIndex].Text.Length;
                    mapped = new(source.Id, 0, newLength, anchor.OriginalQuote, TextCommentAnchorState.Edited);
                }
                edited |= mapped.State != local.State || !mapped.CanLocate ||
                    edit is { } changed && (index != first || changed.OldEnd > start) &&
                        (index != last || changed.Start < end.Offset);
                if (!mapped.CanLocate) continue;
                keptText |= mapped.Length > 0;
                startPoint ??= mapped.StartPoint;
                endPoint = mapped.EndPoint;
            }

            if (startPoint is null || endPoint is null || hadText && !keptText)
                return anchor.Detach(lastSurvivor == -1 ? TextCommentAnchorState.ParagraphRemoved : TextCommentAnchorState.TextRemoved);
            int from = current.Index[startPoint.ParagraphId], to = current.Index[endPoint.ParagraphId];
            for (int index = from; index <= to; index++)
            {
                if (!old.Index.TryGetValue(current.Paragraphs[index].Id, out int prior))
                    edited = true;
                else if (prior < first || prior > last)
                    return anchor.Detach(TextCommentAnchorState.AmbiguousEdit);
            }

            return anchor.WithRange(startPoint, endPoint) with { State = edited ? TextCommentAnchorState.Edited : anchor.State };
        }

        CommentEdit? EditAt(Guid id)
        {
            if (edits.TryGetValue(id, out var cached)) return cached;
            var source = old.Paragraphs[old.Index[id]];
            var target = current.Paragraphs[current.Index[id]];
            CommentEdit? result = null;
            if (source.Runs != target.Runs)
            {
                string before = source.Text, after = target.Text;
                if (before != after)
                {
                    var (start, oldEnd, newEnd) = exact is { } range && range.Paragraph == id
                        ? (range.Start, range.OldEnd, range.NewEnd) : TextNavigation.ChangedRange(before, after);
                    int earliest = exact?.Paragraph == id ? start : EarliestEquivalentEdit(before, after, start, oldEnd, newEnd);
                    result = new(start, oldEnd, newEnd, earliest);
                }
            }
            edits.Add(id, result);
            return result;
        }
    }

    internal static TextDocument RemapReplacement(TextDocument previous, TextDocument replacement,
        TextRangePoint from, TextRangePoint to, TextRangePoint insertedEnd)
    {
        if (previous.CommentThreads.IsEmpty) return replacement;
        var before = new TextCommentStory(previous);
        var after = new TextCommentStory(replacement);
        if (!before.Contains(from, to) || !after.Contains(from, insertedEnd) ||
            !before.Paragraphs[before.Index[from.ParagraphId]].Text.AsSpan(0, from.Offset)
                .SequenceEqual(after.Paragraphs[after.Index[from.ParagraphId]].Text.AsSpan(0, from.Offset)) ||
            !before.Paragraphs[before.Index[to.ParagraphId]].Text.AsSpan(to.Offset)
                .SequenceEqual(after.Paragraphs[after.Index[insertedEnd.ParagraphId]].Text.AsSpan(insertedEnd.Offset)))
            throw new InvalidDataException("段落替换的原文边界与批注映射不一致。");

        var threads = previous.CommentThreads.Select(thread => thread with { Anchor = Move(thread.Anchor) }).ToImmutableArray();
        return With(replacement, threads);

        TextCommentAnchor Move(TextCommentAnchor anchor)
        {
            if (!anchor.CanLocate) return anchor;
            var start = anchor.StartPoint;
            var end = anchor.EndPoint;
            if (!Before(start, to))
            {
                start = MapSuffix(start);
                end = MapSuffix(end);
            }
            else if (Before(from, end))
            {
                bool keepsPrefix = Before(start, from), keepsSuffix = Before(to, end);
                if (!keepsPrefix && !keepsSuffix) return anchor.Detach(TextCommentAnchorState.TextRemoved);
                start = keepsPrefix ? start : insertedEnd;
                end = keepsSuffix ? MapSuffix(end) : from;
                anchor = anchor with { State = TextCommentAnchorState.Edited };
            }
            return after.Contains(start, end) ? anchor.WithRange(start, end) : anchor.Detach(TextCommentAnchorState.AmbiguousEdit);
        }

        bool Before(TextRangePoint left, TextRangePoint right) => left.ParagraphId == right.ParagraphId
            ? left.Offset < right.Offset : before.Index[left.ParagraphId] < before.Index[right.ParagraphId];

        TextRangePoint MapSuffix(TextRangePoint point) => point.ParagraphId == to.ParagraphId
            ? new(insertedEnd.ParagraphId, insertedEnd.Offset + point.Offset - to.Offset) : point;
    }

    private static TextCommentAnchor MoveLocal(TextCommentAnchor anchor, CommentEdit? edit)
    {
        if (edit is not { } change) return anchor;
        var (start, oldEnd, newEnd, earliestStart) = change;
        int end = anchor.Start + anchor.Length;
        int delta = newEnd - oldEnd;
        bool uncertain = earliestStart < start && anchor.Start < oldEnd &&
            (anchor.IsPoint ? anchor.Start >= earliestStart : end > earliestStart);
        if (uncertain)
        {
            bool certainlyRemoved = start <= anchor.Start && earliestStart + oldEnd - start >= end;
            return anchor.Detach(certainlyRemoved ? TextCommentAnchorState.TextRemoved : TextCommentAnchorState.AmbiguousEdit);
        }
        if (oldEnd <= anchor.Start) return anchor with { Start = anchor.Start + delta };
        if (start >= end) return anchor;
        bool left = anchor.Start < start, right = end > oldEnd;
        if (!left && !right) return anchor.Detach(TextCommentAnchorState.TextRemoved);
        int first = left ? anchor.Start : newEnd;
        int last = right ? end + delta : start;
        return anchor with { Start = first, Length = last - first, State = TextCommentAnchorState.Edited };
    }

    private readonly record struct CommentEdit(int Start, int OldEnd, int NewEnd, int Earliest);
}
