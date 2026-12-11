using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed record WorkbookProtection(SpreadsheetProtectionKey? Key = null, bool LockStructure = true, bool LockWindows = false);
public sealed record WorksheetProtection(SpreadsheetProtectionKey? Key = null, bool AllowFormatting = false,
    bool AllowSort = false, bool AllowFilter = false)
{
    public ImmutableDictionary<string, bool> OtherRestrictions { get; init; } = ImmutableDictionary<string, bool>.Empty;
}
public sealed record WorksheetEditableRange(string Name, ImmutableArray<CellRange> Areas, SpreadsheetProtectionKey? Key = null,
    string? SecurityDescriptor = null);

public sealed class SpreadsheetProtectionException(string message, Guid? sheetId = null, CellAddress? address = null)
    : InvalidOperationException(message)
{
    public Guid? SheetId { get; } = sheetId;
    public CellAddress? Address { get; } = address;
}

public sealed record SetWorkbookProtection(WorkbookProtection? Protection) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (workbook.Protection == Protection) return workbook;
        WorksheetProtectionPolicy.RequireNoPassword(workbook.Protection?.Key);
        WorksheetProtectionPolicy.Validate(Protection);
        return workbook with { Protection = Protection };
    }
}

public sealed record SetWorksheetProtection(Guid SheetId, WorksheetProtection? Protection) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        if (sheet.Protection == Protection) return workbook;
        WorksheetProtectionPolicy.RequireNoPassword(sheet.Protection?.Key, SheetId);
        WorksheetProtectionPolicy.Validate(Protection);
        return workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { Protection = Protection }) };
    }
}

public sealed record SetWorksheetEditableRanges(Guid SheetId, ImmutableArray<WorksheetEditableRange> Ranges) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        WorksheetProtectionPolicy.ValidateRanges(Ranges);
        return sheet.EditableRanges.SequenceEqual(Ranges) ? workbook :
            workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { EditableRanges = Ranges }) };
    }
}

internal sealed record VerifiedProtectionRemoval(Guid? WorksheetId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => WorksheetId is { } id ? [id] : [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var workbook = (WorkbookDocument)document;
        if (WorksheetId is not { } sheetId)
            return workbook.Protection is null ? workbook : workbook with { Protection = null };
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == sheetId);
        var sheet = workbook.Sheets[index];
        return sheet.Protection is null ? workbook :
            workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { Protection = null }) };
    }
}

public static class WorksheetProtectionPolicy
{
    internal static readonly string[] AdditionalAttributes =
    [
        "objects", "scenarios", "formatColumns", "formatRows", "insertColumns", "insertRows", "insertHyperlinks",
        "deleteColumns", "deleteRows", "selectLockedCells", "selectUnlockedCells", "pivotTables"
    ];
    public static bool CanWriteCell(Worksheet sheet, CellAddress address) =>
        sheet.Protection is null || HasUnlockedStyle(sheet, address) ||
        sheet.EditableRanges.Any(range => GrantsIndependentWrite(range) && range.Areas.Any(area => area.Contains(address)));

    private static bool HasUnlockedStyle(Worksheet sheet, CellAddress address) =>
        sheet.Cells.GetValueOrDefault(address)?.Style?.Locked == false;

    private static bool GrantsIndependentWrite(WorksheetEditableRange range) =>
        range.Key is null && range.SecurityDescriptor is null;

    public static bool CanShowFormula(Worksheet sheet, CellAddress address) =>
        sheet.Protection is null || sheet.Cells.GetValueOrDefault(address)?.Style?.HiddenFormula != true;

    internal static bool Changed(OfficeDocument previous, OfficeDocument current, DocumentEdit edit)
    {
        if (previous is not WorkbookDocument before || current is not WorkbookDocument after || !ChangesProtection(edit)) return false;
        if (before.Protection != after.Protection) return true;
        for (int index = 0; index < after.Sheets.Length; index++)
        {
            var sheet = after.Sheets[index];
            var prior = index < before.Sheets.Length && before.Sheets[index].Id == sheet.Id ? before.Sheets[index] :
                before.Sheets.FirstOrDefault(item => item.Id == sheet.Id);
            if (prior is not null && prior.Protection != sheet.Protection) return true;
        }
        return false;

        static bool ChangesProtection(DocumentEdit command) => command is SetWorkbookProtection or SetWorksheetProtection or VerifiedProtectionRemoval ||
            command is EditBatch batch && batch.Edits.Any(ChangesProtection);
    }

    internal static void CheckCommand(WorkbookDocument workbook, DocumentEdit command, CancellationToken cancellationToken = default)
    {
        if (command is SortRows sort)
        {
            SortWriteRegion.Authorize(workbook, sort, cancellationToken);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (command is ApplyWorkbookCalculation) return;
        if (command is AddWorksheet or RenameWorksheet or DeleteWorksheet or MoveWorksheet or CopyWorksheet or
            SetWorksheetVisibility or SetWorksheetTabColor or MoveWorksheetChart or SetWorkbookDataModel)
        {
            if (workbook.Protection is { LockStructure: true })
                throw new SpreadsheetProtectionException("工作簿结构已保护。请先取消工作簿保护。");
            return;
        }
        if (command is not (EditBatch or SetWorksheetChart or SetWorksheetPrintSettings or SetWorkbookName or RenameWorkbookName or DeleteWorkbookName) &&
            workbook.Sheets.Any(sheet => sheet.IsChartSheet && command.Targets.Contains(sheet.Id)))
            throw new InvalidOperationException("图表工作表没有可编辑的单元格。");
        if (command is EditBatch or SetWorkbookSlicer or RefreshWorkbookSlicer or SetCells or ApplyWorksheetScenario or ImportWorksheetDelimitedText or SetWorkbookCells or FillRange or AutoFillWorksheetRange or SetWorkbookProtection or SetWorksheetProtection or VerifiedProtectionRemoval or
            SetFrozenPane or SetWorksheetSplitView or SetWorksheetPrintSettings or ApplyWorksheetAdvancedFilter { CopyTo: not null })
            return;

        var targets = command.Targets;
        foreach (var sheet in workbook.Sheets)
        {
            if (sheet.Protection is not { } protection || !targets.Contains(sheet.Id)) continue;
            if (command is SetWorksheetFilter { Filter: { } filter } && protection.AllowFilter && sheet.AutoFilter?.Range == filter.Range)
                continue;
            if (command is SetWorkbookTableFilter tableFilter && protection.AllowFilter &&
                sheet.Tables.Any(table => table.Id == tableFilter.TableId && table.ShowFilterButtons))
                continue;
            if (protection.AllowFilter && (command is ClearWorksheetAdvancedFilter ||
                command is ApplyWorksheetAdvancedFilter advanced && sheet.AdvancedFilter is { IsActive: true } active && advanced.Source == active.Source))
                continue;
            if ((command is SetWorksheetRowHeight or RestoreWorksheetAutomaticRowHeight or SetWorksheetColumnWidth or SetWorksheetAxisSizes or SetWorksheetAxisVisibility) &&
                protection.AllowFormatting) continue;
            throw new SpreadsheetProtectionException("工作表已保护，当前操作需要先取消保护。", sheet.Id);
        }
    }

    internal static Cell? CheckCellChange(Worksheet sheet, CellAddress address, Cell? replacement, SortWriteRegion? sortWriteRegion = null)
    {
        if (sheet.IsChartSheet)
            throw new InvalidOperationException("图表工作表没有可编辑的单元格。");
        if (sheet.Protection is not { } protection) return replacement;
        var previous = sheet.Cells.GetValueOrDefault(address);
        bool content = Cell.ContentChanged(previous, replacement) ||
            previous?.ImportedCache != replacement?.ImportedCache || previous?.ImportedCacheKind != replacement?.ImportedCacheKind;
        if (content && sortWriteRegion?.Contains(sheet, address) != true && !CanWriteCell(sheet, address))
            throw Locked(sheet, address);
        var style = replacement?.Style ?? previous?.Style;
        if (style is not null)
        {
            bool? locked = previous?.Style?.Locked;
            bool hidden = previous?.Style?.HiddenFormula == true;
            var link = style.NamedStyle;
            if (link is not null && (style.Locked != locked || style.HiddenFormula != hidden))
                link = link with { Inherited = link.Inherited & ~WorksheetStyleParts.Protection };
            style = style with { Locked = locked, HiddenFormula = hidden, NamedStyle = link };
        }
        if (style == new CellStyle()) style = null;
        var priorStyle = previous?.Style == new CellStyle() ? null : previous?.Style;
        bool richFormatting = !content && previous?.RichText != replacement?.RichText;
        if (content && replacement?.RichText is { } rich)
            richFormatting = previous?.RichText?.EditText(replacement.Input).Runs.SequenceEqual(rich.Runs) != true;
        if ((style != priorStyle || richFormatting) && !protection.AllowFormatting)
            throw new SpreadsheetProtectionException($"工作表保护禁止更改 {address} 的格式。", sheet.Id, address);
        return replacement is null ? style is null ? null : new Cell("", Style: style) : replacement with { Style = style };
    }

    internal static void CheckGeneratedChanges(Worksheet original, Worksheet candidate, IReadOnlyDictionary<CellAddress, Cell?>? generated)
    {
        if (original.Protection is null) return;
        if (!original.Tables.SequenceEqual(candidate.Tables))
            throw new SpreadsheetProtectionException("工作表保护禁止自动扩展表格。", original.Id);
        if (generated is null) return;
        foreach (var (address, cell) in generated)
            if (CheckCellChange(original, address, cell) != cell)
                throw new SpreadsheetProtectionException($"自动写入不能替换 {address} 的保护格式。", original.Id, address);
    }

    internal sealed class SortWriteRegion
    {
        private readonly Worksheet _sheet;
        private readonly CellRange _data;

        private SortWriteRegion(Worksheet sheet, CellRange data)
        {
            _sheet = sheet;
            _data = data;
        }

        internal static SortWriteRegion? Authorize(WorkbookDocument workbook, SortRows sort, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sheet = workbook.Sheets.FirstOrDefault(sheet => sheet.Id == sort.SheetId);
            if (sheet?.IsChartSheet == true)
                throw new WorksheetSortConstraintException("SORT_CHART_SHEET", "图表工作表没有可编辑的单元格。");
            if (sheet is null || sheet.Protection is not { } protection) return null;
            if (!protection.AllowSort)
                throw new SpreadsheetProtectionException("工作表已保护，当前操作需要先取消保护。", sheet.Id);
            if (!WorksheetAdvancedFilters.ValidRange(sort.Range) || sort.Range.Count > SortRows.MaximumCells)
                throw new InvalidDataException("排序区域超出保护检查预算。");
            if (sort.DataRange() is not { } data) return null;

            CheckData(sheet, data, cancellationToken);
            return new(sheet, data);
        }

        internal bool Contains(Worksheet sheet, CellAddress address) => ReferenceEquals(sheet, _sheet) && _data.Contains(address);

        private static void CheckData(Worksheet sheet, CellRange data, CancellationToken cancellationToken)
        {
            int width = data.Right - data.Left + 1, height = data.Bottom - data.Top + 1;
            int stride = width + 1;
            int[]? coverage = null;
            foreach (var grant in sheet.EditableRanges)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!GrantsIndependentWrite(grant)) continue;
                foreach (var area in grant.Areas)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int left = Math.Max(area.Left, data.Left) - data.Left;
                    int top = Math.Max(area.Top, data.Top) - data.Top;
                    int right = Math.Min(area.Right, data.Right) - data.Left + 1;
                    int bottom = Math.Min(area.Bottom, data.Bottom) - data.Top + 1;
                    if (left >= right || top >= bottom) continue;
                    if (left == 0 && top == 0 && right == width && bottom == height) return;

                    // Four corners mark a clipped rectangle. The extra row and column hold its exclusive boundaries.
                    coverage ??= new int[checked((height + 1) * stride)];
                    coverage[top * stride + left]++;
                    coverage[top * stride + right]--;
                    coverage[bottom * stride + left]--;
                    coverage[bottom * stride + right]++;
                }
            }

            for (int row = 0; row < height; row++)
            {
                int across = 0, start = row * stride;
                for (int column = 0; column < width; column++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (coverage is not null)
                    {
                        int index = start + column;
                        across += coverage[index];
                        coverage[index] = across + (row == 0 ? 0 : coverage[index - stride]);
                        if (coverage[index] > 0) continue;
                    }

                    var address = new CellAddress(data.Top + row, data.Left + column);
                    if (!HasUnlockedStyle(sheet, address)) throw Locked(sheet, address);
                }
            }
        }
    }

    private static SpreadsheetProtectionException Locked(Worksheet sheet, CellAddress address) =>
        new($"{address} 已锁定，不能修改内容。", sheet.Id, address);

    internal static void RequireNoPassword(SpreadsheetProtectionKey? key, Guid? sheetId = null)
    {
        if (key is not null) throw new SpreadsheetProtectionException("需要验证密码才能取消或修改保护。", sheetId);
    }

    internal static void Validate(WorkbookProtection? protection)
    {
        if (protection is not null) Validate(protection.Key);
    }

    internal static void Validate(WorksheetProtection? protection)
    {
        if (protection is null) return;
        Validate(protection.Key);
        if (protection.OtherRestrictions is null ||
            protection.OtherRestrictions.Keys.Any(key => !AdditionalAttributes.Contains(key, StringComparer.Ordinal)))
            throw new InvalidDataException("工作表保护选项无效。");
    }

    internal static void Validate(SpreadsheetProtectionKey? key)
    {
        if (key is not null && !key.IsValid()) throw new InvalidDataException("电子表格保护校验信息无效。");
    }

    internal static void ValidateRanges(ImmutableArray<WorksheetEditableRange> ranges)
    {
        if (ranges.IsDefault || ranges.Length > 256) throw new InvalidDataException("工作表可编辑区域超出预算。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var range in ranges)
        {
            if (range?.Name is not { Length: > 0 and <= 255 } || range.Name.Any(char.IsControl) || !names.Add(range.Name) ||
                range.Areas.IsDefaultOrEmpty || range.Areas.Length > 64 ||
                range.Areas.Any(area => !area.Start.IsValid || !area.End.IsValid) ||
                range.SecurityDescriptor is { Length: > 16_384 })
                throw new InvalidDataException("工作表可编辑区域无效。");
            Validate(range.Key);
            if (range.Key?.Algorithm is not null)
                throw new InvalidDataException("经典 XLSX 可编辑区域使用兼容校验，现代区域安全约束仅随原文件保留。");
        }
    }
}
