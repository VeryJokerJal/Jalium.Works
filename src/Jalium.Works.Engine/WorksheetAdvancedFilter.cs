using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>A contiguous range on a worksheet in the same workbook.</summary>
public readonly record struct WorksheetRangeAddress(Guid SheetId, CellRange Range)
{
    /// <summary>Parses a local or sheet-qualified A1 reference, including quoted sheet names and absolute references.</summary>
    public static bool TryParse(WorkbookDocument workbook, Guid defaultSheetId, string? text, out WorksheetRangeAddress result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string expression = text.Trim().TrimStart('=');
        int separator = expression.LastIndexOf('!');
        Guid sheetId = defaultSheetId;
        if (separator >= 0)
        {
            string name = expression[..separator];
            if (name.Length >= 2 && name[0] == '\'' && name[^1] == '\'')
                name = name[1..^1].Replace("''", "'", StringComparison.Ordinal);
            var sheet = workbook.Sheets.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (sheet is null) return false;
            sheetId = sheet.Id;
            expression = expression[(separator + 1)..];
        }
        else if (!workbook.Sheets.Any(item => item.Id == sheetId)) return false;
        if (!WorksheetPrintSettings.TryParseArea(expression, out var range)) return false;
        result = new(sheetId, range);
        return true;
    }
}

/// <summary>The last advanced filter setup and the rows hidden by its latest in-place application.</summary>
public sealed record WorksheetAdvancedFilter(CellRange Source, WorksheetRangeAddress? Criteria = null, bool UniqueOnly = false)
{
    public bool IsActive { get; init; }
    public ImmutableArray<int> FilteredRows { get; init; } = [];
    public WorksheetRangeAddress? ExtractHeaders { get; init; }
    public CellRange? LastExtract { get; init; }
}

public sealed record WorksheetAdvancedFilterPreview(long Revision, int DataRows, ImmutableArray<int> MatchingRows,
    WorksheetRangeAddress? Output, int OccupiedCells);

public sealed class WorksheetAdvancedFilterOverwriteException(WorksheetRangeAddress output, int occupiedCells)
    : InvalidOperationException($"提取会替换或清除 {occupiedCells:N0} 个已有单元格。请先确认覆盖。")
{
    public WorksheetRangeAddress Output { get; } = output;
    public int OccupiedCells { get; } = occupiedCells;
}

/// <summary>Applies a sheet's criteria region to a list. CopyTo identifies the extract header row or an empty start cell.</summary>
public sealed record ApplyWorksheetAdvancedFilter(Guid SheetId, CellRange Source, WorksheetRangeAddress? Criteria = null,
    WorksheetRangeAddress? CopyTo = null, bool UniqueOnly = false, bool AllowOverwrite = false) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => CopyTo is { } target && target.SheetId != SheetId ? [SheetId, target.SheetId] : [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var source = workbook.Sheets[index];
        var previous = source.AdvancedFilter;
        var plan = new WorkbookCalculation(workbook).PlanAdvancedFilter(this, default);
        if (plan.Output is { } affected && plan.OccupiedCells > 0 && !AllowOverwrite)
            throw new WorksheetAdvancedFilterOverwriteException(affected, plan.OccupiedCells);

        WorksheetAdvancedFilter next;
        ImmutableArray<WorkbookTable> tables = source.Tables;
        if (plan.Output is { } extract)
        {
            workbook = new SetCells(extract.SheetId, plan.Writes).ApplyTo(workbook);
            source = workbook.Sheets[index];
            tables = source.Tables;
            next = (previous is { IsActive: true } ? previous : new WorksheetAdvancedFilter(Source, Criteria, UniqueOnly)) with
            {
                ExtractHeaders = new(extract.SheetId, new(extract.Range.Start, new(extract.Range.Top, extract.Range.Right))),
                LastExtract = extract.Range
            };
        }
        else
        {
            var hidden = plan.FilteredRows;
            next = new(Source, Criteria, UniqueOnly)
            {
                IsActive = true,
                FilteredRows = previous is not null && previous.FilteredRows.SequenceEqual(hidden) ? previous.FilteredRows : hidden,
                ExtractHeaders = previous?.ExtractHeaders, LastExtract = previous?.LastExtract
            };
            if (tables.Any(table => table.ShowFilterButtons && table.FilterRange.Intersects(Source)))
                tables = [.. tables.Select(table => table.ShowFilterButtons && table.FilterRange.Intersects(Source)
                    ? table with { ShowFilterButtons = false, FilterColumns = [] } : table)];
        }

        var autoFilter = CopyTo is null ? null : source.AutoFilter;
        if (source.AdvancedFilter == next && source.AutoFilter == autoFilter && source.Tables == tables) return workbook;
        return workbook with { Sheets = workbook.Sheets.SetItem(index, source with
            { AdvancedFilter = next, AutoFilter = autoFilter, Tables = tables }) };
    }
}

public sealed record ClearWorksheetAdvancedFilter(Guid SheetId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        return sheet.AdvancedFilter is not { IsActive: true } state ? workbook : workbook with
        {
            Sheets = workbook.Sheets.SetItem(index, sheet with { AdvancedFilter = WorksheetAdvancedFilters.Clear(state) })
        };
    }
}

internal static class WorksheetAdvancedFilters
{
    internal static bool ValidRange(CellRange range) => range.Start.IsValid && range.End.IsValid &&
        range.Start.Row == range.Top && range.Start.Column == range.Left;

    internal static bool Valid(CellRange source, Guid sheetId, WorksheetRangeAddress? criteria, WorksheetRangeAddress? headers)
        => ValidRange(source) && source.Top < source.Bottom &&
            (criteria is not { } tests || tests.SheetId != Guid.Empty && ValidRange(tests.Range) && tests.Range.Top < tests.Range.Bottom &&
                (tests.SheetId != sheetId || !tests.Range.Intersects(source))) &&
            (headers is not { } extract || extract.SheetId != Guid.Empty && ValidRange(extract.Range) && extract.Range.Top == extract.Range.Bottom &&
                (extract.SheetId != sheetId || !extract.Range.Intersects(source)));

    internal static bool Valid(Worksheet sheet, WorksheetAdvancedFilter state, IReadOnlySet<Guid> sheets)
    {
        if (!Valid(state.Source, sheet.Id, state.Criteria, null) ||
            state.Criteria is { } criteria && !sheets.Contains(criteria.SheetId) ||
            state.ExtractHeaders is { } headers && (!sheets.Contains(headers.SheetId) || !ValidRange(headers.Range) || headers.Range.Top != headers.Range.Bottom) ||
            state.IsActive && sheet.AutoFilter is not null ||
            state.FilteredRows.IsDefault || !state.IsActive && !state.FilteredRows.IsEmpty)
            return false;
        if (state.LastExtract is { } output &&
            (!ValidRange(output) || state.ExtractHeaders is not { Range: var top } || output.Start != top.Start || output.Right != top.Right))
            return false;
        int last = state.Source.Top;
        foreach (int row in state.FilteredRows)
        {
            if (row <= last || row > state.Source.Bottom) return false;
            last = row;
        }
        return true;
    }

    internal static WorksheetAdvancedFilter Clear(WorksheetAdvancedFilter state) => state.IsActive
        ? state with { IsActive = false, FilteredRows = [] } : state;

    internal static bool CanReapply(WorksheetAdvancedFilter state)
        => state.Criteria is not null || state.UniqueOnly || state.FilteredRows.IsEmpty;

    internal static Worksheet WithoutSheet(Worksheet worksheet, Guid removed)
    {
        if (worksheet.AdvancedFilter is not { } prior) return worksheet;
        var updated = prior.Criteria?.SheetId == removed ? Clear(prior) with { Criteria = null } : prior;
        if (updated.ExtractHeaders?.SheetId == removed)
            updated = updated with { ExtractHeaders = null, LastExtract = null };
        return updated == prior ? worksheet : worksheet with { AdvancedFilter = updated };
    }
}
