namespace Jalium.Works.Engine;

internal static class WorkbookCalculationEdits
{
    internal static WorkbookDocument AfterEdit(WorkbookDocument before, WorkbookDocument after)
    {
        WorkbookWorksheetChanges.CarryForward(before, after);
        if (ReferenceEquals(before, after) || (after.CalculationMode != WorkbookCalculationMode.Manual &&
            (after.CalculationMode != WorkbookCalculationMode.AutomaticExceptDataTables ||
             !after.Sheets.Any(sheet => !sheet.DataTables.IsEmpty))) ||
            !InputsChanged(before, after)) return after;
        var updated = after with { CalculationRevision = checked(before.CalculationRevision + 1) };
        WorkbookCellEdits.CarryForward(after, updated);
        WorkbookStructureEdits.CarryForward(after, updated);
        WorkbookWorksheetChanges.CarryForward(after, updated);
        return updated;
    }

    private static bool InputsChanged(WorkbookDocument before, WorkbookDocument after)
    {
        if (before.DateSystem != after.DateSystem || before.LegacyImplicitIntersection != after.LegacyImplicitIntersection ||
            before.PrecisionAsDisplayed != after.PrecisionAsDisplayed ||
            before.DefinedNames != after.DefinedNames || before.ExternalLinks != after.ExternalLinks ||
            before.Sheets.Length != after.Sheets.Length)
            return true;
        var edited = WorkbookCellEdits.Between(before, after)?.ToLookup(edit => edit.SheetId);
        for (int i = 0; i < before.Sheets.Length; i++)
        {
            var old = before.Sheets[i];
            var current = after.Sheets[i];
            if (ReferenceEquals(old, current)) continue;
            if (old.Id != current.Id || old.Name != current.Name ||
                old.Tables != current.Tables || old.Merges != current.Merges || old.PivotTables != current.PivotTables ||
                old.ArrayFormulas != current.ArrayFormulas || old.DataTables != current.DataTables ||
                old.AutoFilter != current.AutoFilter || old.AdvancedFilter != current.AdvancedFilter ||
                old.ManuallyHiddenRows != current.ManuallyHiddenRows || old.ManuallyHiddenColumns != current.ManuallyHiddenColumns ||
                old.Outline != current.Outline || old.ConditionalFormats != current.ConditionalFormats && WorksheetFilters.UsesVisuals(current))
                return true;
            if (ReferenceEquals(old.Cells, current.Cells)) continue;
            var addresses = edited is null ? old.Cells.Keys.Union(current.Cells.Keys) :
                edited[old.Id].SelectMany(item => item.Addresses);
            bool visualFilters = WorksheetFilters.UsesVisuals(current);
            foreach (var address in addresses)
            {
                var oldCell = old.Cells.GetValueOrDefault(address);
                var currentCell = current.Cells.GetValueOrDefault(address);
                if (Cell.ContentChanged(oldCell, currentCell) || visualFilters && oldCell?.Style != currentCell?.Style ||
                    after.PrecisionAsDisplayed && oldCell?.Style != currentCell?.Style &&
                    WorksheetNumberFormatting.GetCode(oldCell?.Style) != WorksheetNumberFormatting.GetCode(currentCell?.Style))
                    return true;
            }
        }
        return false;
    }
}
