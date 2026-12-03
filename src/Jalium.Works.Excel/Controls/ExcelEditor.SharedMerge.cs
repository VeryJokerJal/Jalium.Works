using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private List<(CellGrid Grid, SheetViewState State)>? CaptureMergedSelections(WorkbookDocument? before,
        WorkbookDocument after, long revision)
    {
        if (before is null || Session?.IsSharedMerge(revision) != true ||
            !WorkbookCoordinateHistory.TryBetween(before, after, out var steps) || steps.IsEmpty)
            return null;

        foreach (var sheet in _views.Keys.ToArray())
            if (after.Sheets.Any(item => item.Id == sheet && item.IsVisible))
                _views[sheet] = Map(_views[sheet], sheet, steps);
            else
                _views.Remove(sheet);

        return [.. _panes.Where(pane => pane.Visible).Select(pane => (pane.Grid, Map(pane.Grid.Capture(), _selectedSheet, steps)))];
    }

    private void RestoreMergedSelections(List<(CellGrid Grid, SheetViewState State)> views)
    {
        _updatingPanes = true;
        try
        {
            foreach (var (grid, state) in views)
            {
                var pane = _panes.FirstOrDefault(item => item.Visible && ReferenceEquals(item.Grid, grid));
                if (pane is null) continue;
                grid.Restore(state);
                pane.Origin = grid.ViewportOrigin;
            }
        }
        finally { _updatingPanes = false; }
        UpdateSelection();
    }

    private static SheetViewState Map(SheetViewState original, Guid sheet, ImmutableArray<WorkbookCoordinateStep> steps)
    {
        bool changed = steps.Any(step => step.Edit switch
        {
            WorkbookAxisChange axis => axis.SheetId == sheet,
            WorkbookRangeSort sort => sort.SheetId == sheet,
            WorkbookSortBoundary boundary => boundary.SheetId == sheet,
            WorkbookUnknownCoordinates => true,
            _ => false
        });
        if (!changed) return original;

        var origin = new CellAddress(original.Row, original.Column);
        if (WorkbookCellReconciliation.TryMove(steps, sheet, origin, out var movedOrigin)) origin = movedOrigin;
        if (!WorkbookCellReconciliation.TryMove(steps, sheet, original.Anchor, out var active)) active = origin;
        // A rectangular selection can become discontinuous after an insertion or
        // a sort. Keep the active record, rather than selecting unrelated cells.
        return new(active, active, origin.Row, origin.Column);
    }
}
