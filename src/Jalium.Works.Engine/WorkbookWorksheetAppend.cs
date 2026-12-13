using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WorkbookWorksheetAppend(int FirstIndex, WorkbookDocument Baseline, WorkbookPackageLayout Layout,
    ImmutableDictionary<Guid, WorkbookWorksheetCopySave> Copies)
{
    internal const string PartPrefix = "works-sheet-";

    internal static CompatibilityNotice Notice { get; } = new("XLS-PACKAGE-WORKSHEET-APPEND", "Excel 工作簿",
        CompatibilityImpact.Information, "保存将在原包追加工作表和相关样式。原工作表及其它未涉及的部件会随文件保留。");

    internal static string PartDirectory(string path) => path[..(path.LastIndexOf('/') + 1)];
    internal static string PartName(string path) => path[(path.LastIndexOf('/') + 1)..];

    internal static WorkbookWorksheetAppend? Create(WorkbookDocument before, WorkbookDocument after, WorkbookPackageLayout source,
        out CompatibilityNotice? blocked)
    {
        blocked = null;
        int first = before.Sheets.Length;
        if (!source.CanPreserveIdentity || !source.CanAppendWorksheets || after.Sheets.Length <= first) return null;
        var existing = before.Sheets.Select(sheet => sheet.Id).ToHashSet();
        var current = after.Sheets.ToDictionary(sheet => sheet.Id);
        if (!existing.IsSubsetOf(current.Keys)) return null;

        var requestedCopies = WorkbookWorksheetChanges.Copies(after)
            .Where(copy => !existing.Contains(copy.Copy.Id) && current.ContainsKey(copy.Copy.Id)).ToArray();
        var copyIds = requestedCopies.Select(copy => copy.Copy.Id).ToHashSet();
        var copies = ImmutableDictionary.CreateBuilder<Guid, WorkbookWorksheetCopySave>();
        var indices = before.Sheets.Select((sheet, index) => (sheet.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index);
        var sheets = before.Sheets.ToBuilder();
        var names = before.DefinedNames.ToBuilder();
        var layout = source.Worksheets.ToBuilder();
        var identities = source.WorksheetIdentities.ToBuilder();
        var copySources = source.CopySources.ToBuilder();
        var parts = source.ReservedWorksheetParts.ToBuilder();
        string directory = PartDirectory(source.WorkbookPart);
        int formulaCount = source.FormulaCount;
        foreach (var sheet in after.Sheets.Where(sheet => !existing.Contains(sheet.Id) && !copyIds.Contains(sheet.Id)))
        {
            if (sheet.IsChartSheet) return null;
            // Base elements are emitted once. The regular package patcher then adds cells and grid settings.
            indices.Add(sheet.Id, sheets.Count);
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
            string part = Allocate(directory + PartPrefix + sheet.Id.ToString("N"), ".xml");
            layout.Add(sheet.Id, new(part, OrderedCoordinates: true, ProtectedCells: [], RichTextCells: [],
                UnsupportedRichTextCells: [], ProtectedRanges: [], ModeledDynamicFormulas: [], ModeledDataTables: [],
                UnmodeledCells: false, OrderedColumnRanges: true, UnmodeledRowFilters: false, NativeAdvancedFilter: false,
                DefaultRowsHidden: false, CanUpdateManualVisibility: true,
                Structure: new(-1, -1, -1, -1, null, [], ImmutableDictionary<Guid, string>.Empty, null)
                {
                    DrawingAppendOrder = source.IsTransitional ? 0 : null
                },
                SharedFormulas: WorksheetSharedFormulas.Empty, CanPatchPrintAreas: true, CanPatchPrintMedia: true,
                CanPatchRowBreaks: true, CanPatchColumnBreaks: true, CanPatchScenarios: true));
            copySources.Add(sheet.Id, new(part,
                [new(part, "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml", WorksheetCopyPartKind.Worksheet, [])], 0, null));
        }

        var currentNames = after.Sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Name);
        var nativeNames = source.CopySources.Values.SelectMany(info => info.Parts).Where(part => part.NativeName is not null).ToLookup(part => part.Kind);
        var reservedTableNames = nativeNames[WorksheetCopyPartKind.Table].Select(part => part.NativeName!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reservedPivotNames = nativeNames[WorksheetCopyPartKind.PivotTable].Select(part => part.NativeName!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var copy in requestedCopies)
        {
            var sheet = current[copy.Copy.Id];
            var copySource = copySources.GetValueOrDefault(copy.Source.Id);
            if (!indices.TryGetValue(copy.Source.Id, out int from) || copySource is null ||
                copySource.Blocked is not null || copySource.Formulas != 0 && !source.CanChangeFormulas)
            {
                blocked = WorkbookWorksheetCopySave.Blocked(sheet.Name, copySource?.Blocked ??
                    "复制需要可追踪的工作表部件及计算链。可将编辑结果另存为兼容副本。");
                return null;
            }
            var projected = WorkbookWorksheetCopySave.Project(copy, sheets[from], sheet, currentNames, out var rewrite, out var definitions);
            if (projected is null || !CopyNamesAreAvailable(copySource, WorksheetCopyPartKind.Table,
                    copy.NamesOf(WorksheetCopyNameKind.Table), reservedTableNames) ||
                !CopyNamesAreAvailable(copySource, WorksheetCopyPartKind.PivotTable,
                    copy.NamesOf(WorksheetCopyNameKind.PivotTable), reservedPivotNames))
            {
                blocked = WorkbookWorksheetCopySave.Blocked(sheet.Name, "源工作表的对象、结构或副本名称无法与文件部件对应。");
                return null;
            }

            int index = sheets.Count;
            var locations = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int partIndex = 0; partIndex < copySource.Parts.Length; partIndex++)
            {
                var raw = copySource.Parts[partIndex];
                string suffix = partIndex == 0 ? "" : "-" + partIndex;
                string folder = partIndex == 0 ? directory : PartDirectory(raw.Path);
                string extension = partIndex == 0 ? ".xml" : Path.GetExtension(raw.Path);
                locations.Add(raw.Path, Allocate(folder + PartPrefix + sheet.Id.ToString("N") + suffix, extension));
            }
            var map = WorkbookWorksheetCopySave.CopyIdentities(copy, from, index, identities);
            var clone = new WorkbookWorksheetCopySave(copy, projected, copySource, from, index, sheets[from].TabColor,
                locations.ToImmutable(), definitions, map, rewrite);
            if (layout.TryGetValue(copy.Source.Id, out var original)) layout.Add(sheet.Id, clone.Relocate(original));
            copies.Add(sheet.Id, clone);
            copySources.Add(sheet.Id, copySource.Relocate(clone.Parts, copy));
            foreach (var (key, id) in map) identities.Add(key, id);
            formulaCount += copySource.Formulas;
            indices.Add(sheet.Id, index);
            names.AddRange(definitions);
            sheets.Add(projected);
        }
        return new(first, before with { Sheets = sheets.ToImmutable(), DefinedNames = names.ToImmutable() }, source with
        {
            Worksheets = layout.ToImmutable(), ReservedWorksheetParts = parts.ToImmutable(), FormulaCount = formulaCount,
            CopySources = copySources.ToImmutable(), WorksheetIdentities = identities.ToImmutable()
        }, copies.ToImmutable());

        string Allocate(string stem, string extension)
        {
            string part = stem + extension;
            for (int suffix = 1; !parts.Add(part); suffix++) part = $"{stem}-{suffix}{extension}";
            return part;
        }
    }

    private static bool CopyNamesAreAvailable(WorksheetCopySource source, WorksheetCopyPartKind kind,
        IReadOnlyDictionary<string, string> copied, ISet<string> reserved)
    {
        var native = source.Parts.Where(part => part.Kind == kind).ToArray();
        return native.Length == copied.Count && native.All(part => part.NativeName is { } name &&
            copied.TryGetValue(name, out var alias) && reserved.Add(alias));
    }
}
