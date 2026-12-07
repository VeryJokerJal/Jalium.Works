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
        {
            // A batch can finish with cell edits before its structural snapshot enters the undo history.
            var structuralBase = WorkbookStructureEdits.HasEdits(previous) ? previous : StructuralBase(previous);
            History.Add(current, new CellEdit(new WeakReference<WorkbookDocument>(previous), sheetId, [.. edits.Keys], structuralBase));
        }
    }

    internal static IReadOnlyList<CellEdit>? Between(WorkbookDocument previous, WorkbookDocument current)
        => Trace(current, previous) ?? Trace(previous, current);

    internal static WorkbookDocument? StructuralBase(WorkbookDocument current)
        => History.TryGetValue(current, out var edit) ? edit.StructuralBase : null;

    internal static void CarryForward(WorkbookDocument current, WorkbookDocument updated)
    {
        if (History.TryGetValue(current, out var edit)) History.Add(updated, edit);
    }

    internal static void KeepStructuralBase(WorkbookDocument previous, WorkbookDocument current)
    {
        var baseline = WorkbookStructureEdits.HasEdits(previous) ? previous : StructuralBase(previous);
        if (baseline is not null && !ReferenceEquals(previous, current))
            History.Add(current, new CellEdit(new WeakReference<WorkbookDocument>(previous), Guid.Empty, default, baseline));
    }

    private static List<CellEdit>? Trace(WorkbookDocument current, WorkbookDocument ancestor)
    {
        List<CellEdit>? changes = null;
        for (int revision = 0; revision < MaximumRevisions; revision++)
        {
            if (!History.TryGetValue(current, out var edit) || !edit.Previous.TryGetTarget(out var previous))
                return null;
            if (edit.Addresses.IsDefault) return null;
            (changes ??= []).Add(edit);
            if (ReferenceEquals(previous, ancestor)) return changes;
            current = previous;
        }
        return null;
    }

    // Keep at most the structural baseline alive outside the undo window.
    internal sealed record CellEdit(WeakReference<WorkbookDocument> Previous, Guid SheetId, ImmutableArray<CellAddress> Addresses,
        WorkbookDocument? StructuralBase);
}
