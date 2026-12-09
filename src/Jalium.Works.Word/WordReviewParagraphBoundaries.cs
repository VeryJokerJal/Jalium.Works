using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

internal sealed class WordReviewParagraphBoundaries(WordReviewContent before, WordReviewContent after, string author, DateTimeOffset at,
    ImmutableArray<TextStructureRevision>.Builder revisions)
{
    internal readonly record struct Match(int Before, int After, bool Joined);

    private readonly HashSet<Guid> _beforeAnchors = Anchors(before.Document);
    private readonly HashSet<Guid> _afterAnchors = Anchors(after.Document);
    private readonly HashSet<Guid> _inline = after.Document.Revisions.Select(item => item.ParagraphId).ToHashSet();
    private readonly ILookup<Guid, TextParagraphBoundaryRevision> _existing = after.Document.StructureRevisions
        .OfType<TextParagraphBoundaryRevision>().ToLookup(item => item.ParagraphId);

    internal IEnumerable<Match> Find(ImmutableArray<TextParagraph> original, ImmutableArray<TextParagraph> revised,
        WordReviewAlignment.Match[] pairs, CancellationToken token)
    {
        if (original.Length < 2 && revised.Length < 2) yield break;
        var oldMatches = pairs.ToDictionary(item => item.Before, item => item.After);
        var newMatches = pairs.ToDictionary(item => item.After, item => item.Before);
        var oldText = UniqueText(original);
        var newText = UniqueText(revised);
        var seenBefore = new HashSet<int>();
        var seenAfter = new HashSet<int>();
        for (int index = 0; index < original.Length - 1; index++)
        {
            token.ThrowIfCancellationRequested();
            var first = original[index];
            var second = original[index + 1];
            if (seenBefore.Contains(index) || seenBefore.Contains(index + 1) ||
                !newText.TryGetValue(first.Text + second.Text, out int target) || target < 0 || seenAfter.Contains(target) ||
                !PairMatches(oldMatches, newMatches, index, target) ||
                !TryJoin(first, second, revised[target])) continue;
            seenBefore.Add(index);
            seenBefore.Add(index + 1);
            seenAfter.Add(target);
            yield return new(index, target, Joined: true);
        }
        for (int index = 0; index < revised.Length - 1; index++)
        {
            token.ThrowIfCancellationRequested();
            var first = revised[index];
            var second = revised[index + 1];
            if (seenAfter.Contains(index) || seenAfter.Contains(index + 1) ||
                !oldText.TryGetValue(first.Text + second.Text, out int source) || source < 0 || seenBefore.Contains(source) ||
                !PairMatches(newMatches, oldMatches, index, source) ||
                !TrySplit(original[source], first, second)) continue;
            seenAfter.Add(index);
            seenAfter.Add(index + 1);
            seenBefore.Add(source);
            yield return new(source, index, Joined: false);
        }
    }

    private bool TryJoin(TextParagraph first, TextParagraph second, TextParagraph joined)
    {
        if (!Independent(first, _beforeAnchors) || !Independent(second, _beforeAnchors) || !Independent(joined, _afterAnchors) ||
            !SameRuns(first, second, joined)) return false;
        if (_existing[joined.Id].Any(item => item.IsDeletion && item.RemovedOffset == first.Text.Length)) return true;
        if (revisions.Count >= TextRevisions.Maximum || _existing.Contains(joined.Id) || _inline.Contains(joined.Id) ||
            before.TransferParagraphProperties(first, Guid.NewGuid(), after) is not { } previous) return false;
        revisions.Add(new TextParagraphBoundaryRevision(Guid.NewGuid(), author, at, joined.Id, RemovedOffset: first.Text.Length,
            RemovedParagraph: previous with { NativeParagraphId = first.NativeParagraphId }));
        return true;
    }

    private bool TrySplit(TextParagraph original, TextParagraph first, TextParagraph second)
    {
        if (!Independent(original, _beforeAnchors) || !Independent(first, _afterAnchors) || !Independent(second, _afterAnchors) ||
            !SameRuns(first, second, original)) return false;
        if (_existing[first.Id].Any(item => item.FollowingParagraphId == second.Id)) return true;
        if (revisions.Count >= TextRevisions.Maximum || _existing.Contains(first.Id) || _existing.Contains(second.Id)) return false;
        revisions.Add(new TextParagraphBoundaryRevision(Guid.NewGuid(), author, at, first.Id, FollowingParagraphId: second.Id));
        return true;
    }

    private static bool PairMatches(Dictionary<int, int> fromPair, Dictionary<int, int> fromSingle, int pair, int single) =>
        (!fromPair.TryGetValue(pair, out int first) || first == single) &&
        (!fromPair.TryGetValue(pair + 1, out int second) || second == single) &&
        (!fromSingle.TryGetValue(single, out int position) || position == pair || position == pair + 1);

    private static bool SameRuns(TextParagraph first, TextParagraph second, TextParagraph joined) =>
        TextNavigation.JoinPlainRuns([.. first.Runs.Concat(second.Runs).Where(run => run.Text.Length != 0)])
            .SequenceEqual(TextNavigation.JoinPlainRuns([.. joined.Runs.Where(run => run.Text.Length != 0)]));

    private static bool Independent(TextParagraph paragraph, HashSet<Guid> anchors) =>
        !anchors.Contains(paragraph.Id) && paragraph.Fields.IsEmpty && paragraph.Bookmarks.IsEmpty &&
        paragraph.Links.IsEmpty && WordReviewInline.IsPlain(paragraph);

    private static Dictionary<string, int> UniqueText(ImmutableArray<TextParagraph> paragraphs)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int index = 0; index < paragraphs.Length; index++)
            if (!result.TryAdd(paragraphs[index].Text, index)) result[paragraphs[index].Text] = -1;
        return result;
    }

    private static HashSet<Guid> Anchors(TextDocument document) =>
        [.. document.SectionBreaks.Select(item => item.AfterParagraphId), .. document.Tables.Select(item => item.AfterParagraphId).OfType<Guid>(),
            .. document.Figures.Select(item => item.AnchorParagraphId), .. document.Notes.Select(item => item.ParagraphId),
            .. document.CommentThreads.Where(item => item.Anchor.CanLocate).SelectMany(item => item.Anchor.End is { } end
                ? new[] { item.Anchor.ParagraphId, end.ParagraphId } : [item.Anchor.ParagraphId]),
            .. document.FieldSpans.SelectMany(item => new[] { item.Start.ParagraphId, item.End.ParagraphId }),
            .. document.EditableRanges.SelectMany(item => new[] { item.Start.ParagraphId, item.End.ParagraphId }),
            .. TextNavigation.Bookmarks(document).SelectMany(item => new[] { item.Start.ParagraphId, item.End.ParagraphId })];
}
