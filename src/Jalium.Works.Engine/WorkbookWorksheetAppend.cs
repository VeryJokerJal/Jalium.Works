using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WorkbookWorksheetAppend(int FirstIndex, WorkbookDocument Baseline, WorkbookPackageLayout Layout)
{
    internal const string PartPrefix = "works-sheet-";

    internal static CompatibilityNotice Notice { get; } = new("XLS-PACKAGE-WORKSHEET-APPEND", "Excel 工作簿",
        CompatibilityImpact.Information, "保存将在原包追加工作表和相关样式。原工作表及其它未涉及的部件会随文件保留。");

    internal static string PartDirectory(string workbookPart) => workbookPart[..(workbookPart.LastIndexOf('/') + 1)];

    internal static WorkbookWorksheetAppend? Create(WorkbookDocument before, WorkbookDocument after, WorkbookPackageLayout source)
    {
        int first = before.Sheets.Length;
        if (!source.CanPreserveIdentity || !source.CanAppendWorksheets || after.Sheets.Length <= first) return null;
        var existing = before.Sheets.Select(sheet => sheet.Id).ToHashSet();
        if (!existing.IsSubsetOf(after.Sheets.Select(sheet => sheet.Id))) return null;

        var sheets = before.Sheets.ToBuilder();
        var layout = source.Worksheets.ToBuilder();
        var parts = source.ReservedWorksheetParts.ToBuilder();
        string directory = PartDirectory(source.WorkbookPart);
        foreach (var sheet in after.Sheets.Where(sheet => !existing.Contains(sheet.Id)))
        {
            if (sheet.IsChartSheet) return null;
            // Base elements are emitted once. The regular package patcher then adds cells,
            // styles, grid settings, scenarios and other supported edits.
            sheets.Add(new(sheet.Id, sheet.Name, ImmutableDictionary<CellAddress, Cell>.Empty)
            {
                Visibility = sheet.Visibility,
                TabColor = sheet.TabColor,
                RightToLeft = sheet.RightToLeft,
                DefaultRowHeight = sheet.DefaultRowHeight,
                Protection = sheet.Protection,
                EditableRanges = sheet.EditableRanges,
                Merges = sheet.Merges
            });
            string stem = directory + PartPrefix + sheet.Id.ToString("N");
            string part = stem + ".xml";
            for (int suffix = 1; !parts.Add(part); suffix++) part = $"{stem}-{suffix}.xml";
            layout.Add(sheet.Id, new(part, OrderedCoordinates: true, ProtectedCells: [], RichTextCells: [],
                UnsupportedRichTextCells: [], ProtectedRanges: [], ModeledDynamicFormulas: [], ModeledDataTables: [],
                UnmodeledCells: false, OrderedColumnRanges: true, UnmodeledRowFilters: false, NativeAdvancedFilter: false,
                DefaultRowsHidden: false, CanUpdateManualVisibility: true,
                Structure: new(-1, -1, -1, -1, null, [], ImmutableDictionary<Guid, string>.Empty, null),
                SharedFormulas: WorksheetSharedFormulas.Empty, CanPatchPrintAreas: true, CanPatchPrintMedia: true,
                CanPatchRowBreaks: true, CanPatchColumnBreaks: true, CanPatchScenarios: true));
        }
        return new(first, before with { Sheets = sheets.ToImmutable() }, source with
        {
            Worksheets = layout.ToImmutable(), ReservedWorksheetParts = parts.ToImmutable()
        });
    }
}
