using System.Collections.Immutable;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public sealed record SlideRevisionState(Guid Id, int Number, bool Hidden, string? Background, string Notes, SlideTransition? Transition);
public sealed record SlideObjectRevisionState(Guid SlideId, int Layer, SlideObject Item)
{
    public int ReadingIndex { get; init; }
}
public sealed record SlideRevisionDifference(Guid Id, SlideRevisionState? Before, SlideRevisionState? After);
public sealed record SlideObjectRevisionDifference(Guid Id, SlideObjectRevisionState? Before, SlideObjectRevisionState? After);

public sealed record PresentationRevisionComparison(Guid DocumentId, long BeforeRevision, long AfterRevision,
    ImmutableArray<SlideRevisionDifference> Slides, ImmutableArray<SlideObjectRevisionDifference> Objects);

public sealed record SlideObjectMergeConflict(Guid ObjectId, SlideObjectRevisionState? Baseline, SlideObjectRevisionState? Current,
    SlideObjectRevisionState? Incoming);

public sealed record PresentationMergeReview(Guid DocumentId, long BaselineRevision, long CurrentRevision,
    ImmutableArray<SlideObjectMergeConflict> Conflicts);

public static partial class PowerPointSdk
{
    private const int MaximumComparedObjects = 200_000;

    /// <summary>Compares stable slide and object identities across available session revisions.</summary>
    public static PresentationRevisionComparison CompareRevisions(WorksSession session, long beforeRevision, long? afterRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var before = session.GetSnapshot(beforeRevision);
        var after = session.GetSnapshot(afterRevision);
        var first = SlideComments.Presentation(before.Document);
        var second = SlideComments.Presentation(after.Document);
        var beforeSlides = SlideStates(first);
        var afterSlides = SlideStates(second);
        var slides = ImmutableArray.CreateBuilder<SlideRevisionDifference>();
        foreach (Guid id in beforeSlides.Keys.Concat(afterSlides.Keys).Distinct().Order())
        {
            var previous = beforeSlides.GetValueOrDefault(id);
            var current = afterSlides.GetValueOrDefault(id);
            if (previous != current) slides.Add(new(id, previous, current));
        }

        var firstObjects = ObjectStates(first);
        var secondObjects = ObjectStates(second);
        var objects = ImmutableArray.CreateBuilder<SlideObjectRevisionDifference>();
        foreach (Guid id in firstObjects.Keys.Concat(secondObjects.Keys).Distinct().Order())
        {
            var previous = firstObjects.GetValueOrDefault(id);
            var current = secondObjects.GetValueOrDefault(id);
            if (!SameState(previous, current)) objects.Add(new(id, previous, current));
        }
        return new(first.Id, before.Revision, after.Revision, slides.ToImmutable(), objects.ToImmutable());
    }

    /// <summary>Locates divergent edits to the same stable object and returns all three versions for review.</summary>
    public static PresentationMergeReview ReviewObjectMerge(WorksSession session, long baselineRevision,
        PresentationDocument incoming, long? currentRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(incoming);
        var baseline = session.GetSnapshot(baselineRevision);
        var current = session.GetSnapshot(currentRevision);
        if (incoming.Id != session.DocumentId)
            throw new ArgumentException("待合并副本的演示文稿标识不一致。", nameof(incoming));
        var ancestor = ObjectStates(SlideComments.Presentation(baseline.Document));
        var local = ObjectStates(SlideComments.Presentation(current.Document));
        var remote = ObjectStates(incoming);
        var conflicts = ImmutableArray.CreateBuilder<SlideObjectMergeConflict>();
        foreach (Guid id in ancestor.Keys.Concat(local.Keys).Concat(remote.Keys).Distinct().Order())
        {
            var original = ancestor.GetValueOrDefault(id);
            var a = local.GetValueOrDefault(id);
            var b = remote.GetValueOrDefault(id);
            if (!SameState(original, a) && !SameState(original, b) && !SameState(a, b) && !CanCombine(original, a, b))
                conflicts.Add(new(id, original, a, b));
        }
        return new(session.DocumentId, baseline.Revision, current.Revision, conflicts.ToImmutable());
    }

    private static Dictionary<Guid, SlideRevisionState> SlideStates(PresentationDocument deck) =>
        deck.Slides.Select((slide, index) => new SlideRevisionState(slide.Id, index + 1, slide.Hidden, slide.Background, slide.Notes, slide.Transition))
            .ToDictionary(item => item.Id);

    private static Dictionary<Guid, SlideObjectRevisionState> ObjectStates(PresentationDocument deck)
    {
        var states = new Dictionary<Guid, SlideObjectRevisionState>();
        foreach (var slide in deck.Slides)
        {
            var order = SlideReadingOrder.Resolve(slide).Select((item, index) => (item.Id, index))
                .ToDictionary(entry => entry.Id, entry => entry.index);
            int index = 0;
            foreach (var item in SlideObjectTree.Project(slide.Objects, includeGroups: true))
            {
                if (states.Count == MaximumComparedObjects)
                    throw new InvalidDataException("演示文稿超出可比较对象的数量预算。");
                states.Add(item.Id, new SlideObjectRevisionState(slide.Id, index++, item) { ReadingIndex = order.GetValueOrDefault(item.Id, -1) });
            }
        }
        return states;
    }

    private static bool CanCombine(SlideObjectRevisionState? basis, SlideObjectRevisionState? current,
        SlideObjectRevisionState? incoming)
    {
        if (basis is null || current is null || incoming is null || basis.SlideId != current.SlideId ||
            basis.SlideId != incoming.SlideId || CompetingOrder(basis.Layer, current.Layer, incoming.Layer) ||
            CompetingOrder(basis.ReadingIndex, current.ReadingIndex, incoming.ReadingIndex))
            return false;
        try
        {
            _ = PresentationReconciliation.MergeObject(basis.Item, current.Item, incoming.Item);
            return true;
        }
        catch (EditConflictException) { return false; }

        static bool CompetingOrder(int old, int left, int right) => left != old && right != old && left != right;
    }

    private static bool SameState(SlideObjectRevisionState? left, SlideObjectRevisionState? right)
    {
        if (left == right) return true;
        if (left is null || right is null || left.SlideId != right.SlideId || left.Layer != right.Layer || left.ReadingIndex != right.ReadingIndex)
            return false;
        if (left.Item.Group is { } before && right.Item.Group is { } after)
            return before.Name == after.Name && before.ChildBounds == after.ChildBounds &&
                before.Children.Select(item => item.Id).SequenceEqual(after.Children.Select(item => item.Id)) &&
                (left.Item with { Group = null }) == (right.Item with { Group = null });
        if (left.Item.Chart is { } firstChart && right.Item.Chart is { } secondChart)
            return (left.Item with { Chart = null }) == (right.Item with { Chart = null }) && firstChart.HasSameData(secondChart);
        if (left.Item.Table is not { } first || right.Item.Table is not { } second ||
            (left.Item with { Table = null }) != (right.Item with { Table = null }))
            return false;
        // Reopened presentations do not share the immutable arrays inside slide tables with the baseline.
        return JsonSerializer.SerializeToUtf8Bytes(first, DocumentJson.Default.SlideTable).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(second, DocumentJson.Default.SlideTable));
    }
}
