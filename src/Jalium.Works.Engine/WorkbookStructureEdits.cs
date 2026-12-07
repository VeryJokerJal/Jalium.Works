using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Jalium.Works.Engine;

internal static class WorkbookStructureEdits
{
    private const int MaximumRevisions = 32;
    private static readonly ConditionalWeakTable<WorkbookDocument, Trail> History = new();

    internal static bool HasEdits(WorkbookDocument document) => History.TryGetValue(document, out _);

    internal static bool HasCoordinateEdits(WorkbookDocument document) =>
        History.TryGetValue(document, out var trail) && trail.HasCoordinateEdits;

    internal static void CarryForward(WorkbookDocument current, WorkbookDocument updated)
    {
        if (History.TryGetValue(current, out var trail)) History.Add(updated, trail);
    }

    internal static void Record(WorkbookDocument before, WorkbookDocument after, WorkbookStructureOperation operation)
    {
        if (ReferenceEquals(before, after)) return;
        var previous = History.TryGetValue(before, out var trail) ? trail.Entries : [];
        History.Add(after, new Trail([new(new(before), operation), .. previous.Take(MaximumRevisions - 1)],
            operation is not WorkbookSheetRename || trail?.HasCoordinateEdits == true));
    }

    internal static ImmutableArray<WorkbookStructureOperation> Between(WorkbookDocument before, WorkbookDocument after)
    {
        if (!History.TryGetValue(after, out var trail)) return [];
        var steps = new List<WorkbookStructureOperation>();
        // Keep the commands for batched edits even when their intermediate documents are collected.
        foreach (var entry in trail.Entries)
        {
            steps.Add(entry.Edit);
            if (!entry.Before.TryGetTarget(out var document) || !ReferenceEquals(document, before)) continue;
            steps.Reverse();
            return [.. steps];
        }
        return [];
    }

    private sealed record Trail(ImmutableArray<Entry> Entries, bool HasCoordinateEdits);
    private readonly record struct Entry(WeakReference<WorkbookDocument> Before, WorkbookStructureOperation Edit);
}

internal abstract record WorkbookStructureOperation;
internal sealed record WorkbookAxisEdit(Guid Sheet, WorksheetStructureChange Change) : WorkbookStructureOperation;
internal sealed record WorkbookRegionEdit(WorksheetRangeTranslation Map) : WorkbookStructureOperation;
internal sealed record WorkbookSheetRename(Guid Sheet, string From, string To) : WorkbookStructureOperation;
