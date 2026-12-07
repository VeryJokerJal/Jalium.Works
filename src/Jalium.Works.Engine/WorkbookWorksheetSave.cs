using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WorkbookWorksheetSave(WorkbookPackageEdit? Cells, WorkbookWorksheetAppend? Append, WorkbookWorksheetTabsEdit? Tabs)
{
    internal WorkbookPackageLayout? Layout => Tabs?.Layout ?? Append?.Layout;

    internal ImmutableArray<CompatibilityNotice> Notices =>
        [.. (Append is null ? [] : new[] { WorkbookWorksheetAppend.Notice }),
         .. (Append?.Copies.IsEmpty != false ? [] : new[] { WorkbookWorksheetCopySave.Notice }),
         .. (Tabs is null ? [] : new[] { WorkbookWorksheetTabsEdit.Notice }), .. Cells?.Notices ?? []];

    internal static WorkbookWorksheetSave? ForChanges(WorkbookDocument before, WorkbookDocument after, WorkbookPackageLayout native,
        out CompatibilityNotice? blocked, bool keepEmpty = false)
    {
        blocked = null;
        var append = WorkbookWorksheetAppend.Create(before, after, native, out blocked);
        if (blocked is not null) return null;
        var baseline = append?.Baseline ?? before;
        var layout = append?.Layout ?? native;
        if (baseline.Sheets.Length != after.Sheets.Length ||
            !baseline.Sheets.Select(sheet => sheet.Id).ToHashSet().SetEquals(after.Sheets.Select(sheet => sheet.Id)))
            return null;

        var tabs = WorkbookWorksheetTabsEdit.Create(baseline, after, layout, out blocked);
        if (blocked is not null) return null;
        var projected = tabs?.Baseline ?? baseline;
        var cells = WorkbookPackageEdit.ForChanges(projected, after, tabs?.Layout ?? layout, out blocked,
            keepEmpty || append?.Copies.IsEmpty == false);
        if (cells is null && (blocked is not null || append is null && tabs is null ||
            !DocumentStore.HasOnlyWorksheetViewChanges(after, projected)))
            return null;
        return new(cells, append, tabs);
    }
}
