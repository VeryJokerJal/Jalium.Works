using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace Jalium.Works.Engine;

internal static class WorkbookCellEdits
{
    private const int MaximumRevisions = 32;
    private const int MaximumRecordedAddresses = 32_768;
    private static readonly ConditionalWeakTable<WorkbookDocument, CellEdit> History = new();

    internal static void Record(WorkbookDocument previous, WorkbookDocument current, Guid sheetId,
        ImmutableDictionary<CellAddress, Cell?> edits)
    {
        if (edits.Count <= MaximumRecordedAddresses)
            History.Add(current, new CellEdit(new WeakReference<WorkbookDocument>(previous), sheetId, [.. edits.Keys]));
    }

    internal static IReadOnlyList<CellEdit>? Between(WorkbookDocument previous, WorkbookDocument current)
        => Trace(current, previous) ?? Trace(previous, current);

    private static List<CellEdit>? Trace(WorkbookDocument current, WorkbookDocument ancestor)
    {
        List<CellEdit>? changes = null;
        for (int revision = 0; revision < MaximumRevisions; revision++)
        {
            if (!History.TryGetValue(current, out var edit) || !edit.Previous.TryGetTarget(out var previous))
                return null;
            (changes ??= []).Add(edit);
            if (ReferenceEquals(previous, ancestor)) return changes;
            current = previous;
        }
        return null;
    }

    // Neither a live document nor its provenance keeps successive snapshots alive outside the undo window.
    internal sealed record CellEdit(WeakReference<WorkbookDocument> Previous, Guid SheetId, ImmutableArray<CellAddress> Addresses);
}
