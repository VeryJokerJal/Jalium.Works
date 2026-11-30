using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Jalium.Works.Engine;

internal static class WorkbookAxisEdits
{
    private const int MaximumRevisions = 32;
    private static readonly ConditionalWeakTable<WorkbookDocument, Trail> History = new();

    internal static bool HasEdits(WorkbookDocument document) => History.TryGetValue(document, out _);

    internal static void Record(WorkbookDocument before, WorkbookDocument after, Guid sheet, WorksheetStructureChange change)
    {
        if (ReferenceEquals(before, after)) return;
        var previous = History.TryGetValue(before, out var trail) ? trail.Entries : [];
        History.Add(after, new Trail([new(new(before), new(sheet, change)), .. previous.Take(MaximumRevisions - 1)]));
    }

    internal static ImmutableArray<WorkbookAxisEdit> Between(WorkbookDocument before, WorkbookDocument after)
    {
        if (!History.TryGetValue(after, out var trail)) return [];
        var steps = new List<WorkbookAxisEdit>();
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

    private sealed record Trail(ImmutableArray<Entry> Entries);
    private readonly record struct Entry(WeakReference<WorkbookDocument> Before, WorkbookAxisEdit Edit);
}

internal readonly record struct WorkbookAxisEdit(Guid Sheet, WorksheetStructureChange Change);
