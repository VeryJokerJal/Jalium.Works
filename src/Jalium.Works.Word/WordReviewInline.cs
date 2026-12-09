using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

internal sealed record WordReviewHunk(int Start, int Length, int RevisedStart, ImmutableArray<TextRun> Runs, bool Format)
{
    internal int End => Start + Length;
    internal int RevisedLength => Runs.Sum(run => run.Text.Length);
    internal bool Equivalent(WordReviewHunk other) => Start == other.Start && Length == other.Length && Format == other.Format &&
        Runs.SequenceEqual(other.Runs);
}

internal static class WordReviewInline
{
    internal static bool IsPlain(TextParagraph paragraph) => paragraph.Runs.All(run => run.Picture is null && run.Equation is null && run.ContentControl is null);

    internal static ImmutableArray<WordReviewHunk> Find(TextParagraph before, TextParagraph after)
    {
        var changes = ImmutableArray.CreateBuilder<WordReviewHunk>();
        string a = before.Text, b = after.Text;
        if (a == b && before.Runs.SequenceEqual(after.Runs)) return [];
        int old = 0, next = 0;
        var edits = WordTextDifferences.Find(before.Id, a, b);
        bool compareFormatting = IsPlain(before) && IsPlain(after);
        foreach (var edit in edits)
        {
            int unchanged = edit.Start - old;
            if (compareFormatting) CompareRuns(changes, before, after, old, next, unchanged);
            old = edit.Start + edit.Original.Length;
            next += unchanged;
            changes.Add(new(edit.Start, edit.Original.Length, next, TextRevisions.Slice(after.Runs, next, edit.Replacement.Length), false));
            next += edit.Replacement.Length;
        }
        if (compareFormatting) CompareRuns(changes, before, after, old, next, a.Length - old);
        return changes.ToImmutable();
    }

    internal static ImmutableArray<WordReviewHunk> FindForMerge(TextParagraph before, TextParagraph after, ImmutableArray<TextRevision> native)
    {
        if (native.IsEmpty || !IsPlain(before) || !IsPlain(after)) return Find(before, after);
        var recorded = ImmutableArray.CreateBuilder<WordReviewHunk>();
        string original = before.Text, revised = after.Text;
        int old = 0, next = 0;
        foreach (var group in native.GroupBy(item => item.Start).OrderBy(group => group.Key))
        {
            int gap = group.Key - next;
            if (gap < 0 || !EqualAt(gap)) return Find(before, after);
            CompareRuns(recorded, before, after, old, next, gap);
            old += gap;
            next += gap;
            string removed = string.Concat(group.Where(item => item.Length == 0).Select(item => TextRevisions.RunText(item.PreviousRuns)));
            var visible = group.FirstOrDefault(item => item.Length > 0);
            if (removed.Length > original.Length - old || !original.AsSpan(old, removed.Length).SequenceEqual(removed)) return Find(before, after);
            if (visible?.Kind is TextRevisionKind.Insertion or TextRevisionKind.MoveTo)
            {
                recorded.Add(new(old, removed.Length, next, TextRevisions.Slice(after.Runs, next, visible.Length), false));
                old += removed.Length;
                next += visible.Length;
                continue;
            }
            if (removed.Length > 0)
            {
                recorded.Add(new(old, removed.Length, next, [], false));
                old += removed.Length;
            }
            if (visible is { Kind: TextRevisionKind.Formatting })
            {
                if (!EqualAt(visible.Length)) return Find(before, after);
                CompareRuns(recorded, before, after, old, next, visible.Length);
                old += visible.Length;
                next += visible.Length;
            }
        }
        int tail = original.Length - old;
        if (tail != revised.Length - next || !EqualAt(tail)) return Find(before, after);
        CompareRuns(recorded, before, after, old, next, tail);
        return recorded.ToImmutable();

        bool EqualAt(int length) => length <= original.Length - old && length <= revised.Length - next &&
            original.AsSpan(old, length).SequenceEqual(revised.AsSpan(next, length));
    }

    private static void CompareRuns(ImmutableArray<WordReviewHunk>.Builder changes, TextParagraph before, TextParagraph after,
        int oldStart, int newStart, int length)
    {
        if (length == 0) return;
        var old = TextRevisions.Slice(before.Runs, oldStart, length);
        var next = TextRevisions.Slice(after.Runs, newStart, length);
        int i = 0, j = 0, from = 0, to = 0, offset = 0;
        while (i < old.Length && j < next.Length)
        {
            int count = Math.Min(old[i].Text.Length - from, next[j].Text.Length - to);
            if (count > 0 && old[i].Format != next[j].Format)
            {
                var run = next[j] with { Text = next[j].Text.Substring(to, count) };
                changes.Add(new(oldStart + offset, count, newStart + offset, [run], true));
            }
            from += count;
            to += count;
            offset += count;
            if (from == old[i].Text.Length) { i++; from = 0; }
            if (to == next[j].Text.Length) { j++; to = 0; }
        }
    }

    internal static bool ExistingOverlap(TextDocument document, Guid paragraph, int at, int length) =>
        document.Revisions.Any(revision => revision.ParagraphId == paragraph &&
            Overlaps(at, at + length, revision.Start, revision.Start + revision.Length));

    // An insertion belongs to the following character, including a zero-length competing insertion.
    internal static bool Overlaps(int start, int end, int otherStart, int otherEnd) =>
        start == end ? otherStart == otherEnd ? start == otherStart : otherStart <= start && start < otherEnd :
        otherStart == otherEnd ? start <= otherStart && otherStart < end : start < otherEnd && otherStart < end;

    internal static bool CanRecord(TextDocument document, TextParagraph before, TextParagraph after, WordReviewHunk change)
    {
        if (!IsPlain(before) || !IsPlain(after) ||
            !TextComments.ValidRange(before.Text, change.Start, change.Length) ||
            !TextComments.ValidRange(after.Text, change.RevisedStart, change.RevisedLength) ||
            ExistingOverlap(document, after.Id, change.RevisedStart, change.RevisedLength) ||
            before.Links.Any(link => Overlaps(change.Start, change.End, link.Start, link.Start + link.Length)) ||
            before.Fields.Any(field => Overlaps(change.Start, change.End, field.Start, field.Start + field.Length)) ||
            before.Bookmarks.Any(bookmark => Overlaps(change.Start, change.End, bookmark.Start, bookmark.Start + bookmark.Length))) return false;
        var styles = document.Styles?.CharacterStyles ?? [];
        if (TextRevisions.Slice(before.Runs, change.Start, change.Length)
            .Any(run => run.Format.CharacterStyleId is { } id && !styles.Any(style => style.Id == id))) return false;
        try
        {
            TextRevisions.EnsureSafe(document, after, change.RevisedStart, change.RevisedStart + change.RevisedLength);
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    internal static IEnumerable<TextRevision> Create(TextParagraph before, Guid result, WordReviewHunk change, int at,
        string author, DateTimeOffset time, ImmutableArray<TextRevision> provenance)
    {
        var prior = TextRevisions.Slice(before.Runs, change.Start, change.Length);
        if (change.Format)
        {
            yield return Make(TextRevisionKind.Formatting, change.RevisedLength, prior);
            yield break;
        }
        if (change.Length > 0) yield return Make(TextRevisionKind.Deletion, 0, prior);
        if (change.RevisedLength > 0) yield return Make(TextRevisionKind.Insertion, change.RevisedLength, []);

        TextRevision Make(TextRevisionKind kind, int length, ImmutableArray<TextRun> previous)
        {
            var native = provenance.FirstOrDefault(item => item.Start == change.RevisedStart && item.Length == length &&
                (item.Kind == kind || kind == TextRevisionKind.Insertion && item.Kind == TextRevisionKind.MoveTo ||
                    kind == TextRevisionKind.Deletion && item.Kind == TextRevisionKind.MoveFrom) &&
                TextRevisions.RunText(previous) == TextRevisions.RunText(item.PreviousRuns));
            var evidence = native ?? provenance.FirstOrDefault(item => item.Length > 0 && length > 0 &&
                Overlaps(change.RevisedStart, change.RevisedStart + length, item.Start, item.Start + item.Length)) ??
                provenance.FirstOrDefault(item => kind == TextRevisionKind.Deletion && item.Kind == TextRevisionKind.Deletion &&
                    item.Start == change.RevisedStart && TextRevisions.RunText(item.PreviousRuns)
                        .Contains(TextRevisions.RunText(previous), StringComparison.Ordinal));
            return new(native?.Id ?? Guid.NewGuid(), native?.Kind ?? kind, result, at, length, evidence?.Author ?? author,
                evidence is null ? time : evidence.At, previous, native?.MoveId);
        }
    }
}
