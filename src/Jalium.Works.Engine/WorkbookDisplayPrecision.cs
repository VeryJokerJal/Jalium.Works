using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

/// <summary>Changes the workbook's calculation precision and applies that precision to stored numbers.</summary>
public sealed record SetWorkbookDisplayPrecision(bool Enabled) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        if (workbook.PrecisionAsDisplayed == Enabled) return workbook;
        return WorkbookDisplayPrecision.RoundSavedResults(workbook) with { PrecisionAsDisplayed = Enabled };
    }
}

internal static class WorkbookDisplayPrecision
{
    internal static Cell? RoundConstant(Worksheet sheet, CellAddress address, Cell? cell)
    {
        if (cell is not { IsFormula: false, Style: { } style } || !WorksheetProtectionPolicy.CanWriteCell(sheet, address))
            return cell;
        var value = FormulaValue.FromCell(cell);
        var rounded = WorksheetNumberFormatting.ApplyDisplayedPrecision(value, style);
        return rounded == value ? cell : cell with { Input = rounded.Number.ToString("R", CultureInfo.InvariantCulture) };
    }

    internal static WorkbookDocument RoundChangedConstants(WorkbookDocument before, WorkbookDocument after)
    {
        if (!after.PrecisionAsDisplayed || ReferenceEquals(before, after)) return after;
        var oldSheets = before.PrecisionAsDisplayed ? before.Sheets.ToDictionary(sheet => sheet.Id) : null;
        ImmutableArray<Worksheet>.Builder? worksheets = null;
        foreach (var (sheet, index) in after.Sheets.Select((sheet, index) => (sheet, index)))
        {
            var previous = oldSheets?.GetValueOrDefault(sheet.Id)?.Cells;
            if (sheet.IsChartSheet || ReferenceEquals(previous, sheet.Cells)) continue;
            ImmutableDictionary<CellAddress, Cell>.Builder? cells = null;
            foreach (var (address, cell) in sheet.Cells)
            {
                if (previous?.GetValueOrDefault(address) == cell) continue;
                var rounded = RoundConstant(sheet, address, cell)!;
                if (!ReferenceEquals(rounded, cell))
                {
                    cells ??= sheet.Cells.ToBuilder();
                    cells[address] = rounded;
                }
            }
            if (cells is null) continue;
            worksheets ??= after.Sheets.ToBuilder();
            worksheets[index] = sheet with { Cells = cells.ToImmutable() };
        }
        if (worksheets is null) return after;
        var roundedWorkbook = after with { Sheets = worksheets.MoveToImmutable() };
        WorkbookCellEdits.CarryForward(after, roundedWorkbook);
        WorkbookStructureEdits.CarryForward(after, roundedWorkbook);
        WorkbookWorksheetChanges.CarryForward(after, roundedWorkbook);
        return roundedWorkbook;
    }

    internal static WorkbookDocument RoundSavedResults(WorkbookDocument workbook)
    {
        if (workbook.CalculationMode == WorkbookCalculationMode.Automatic) return workbook;
        bool manual = workbook.CalculationMode == WorkbookCalculationMode.Manual;
        var sheets = workbook.Sheets.ToBuilder();
        for (int sheetIndex = 0; sheetIndex < sheets.Count; sheetIndex++)
        {
            var sheet = sheets[sheetIndex];
            if (sheet.IsChartSheet) continue;
            var cells = sheet.Cells;
            var legacyArrays = sheet.ArrayFormulas;
            if (manual)
            {
                foreach (var (address, cell) in sheet.Cells)
                    if (cell.IsFormula && RoundSavedCell(sheet, address, cell) is { } updated && !ReferenceEquals(updated, cell))
                        cells = cells.SetItem(address, updated);
                for (int index = 0; index < legacyArrays.Length; index++)
                {
                    var array = legacyArrays[index];
                    var imported = array.ImportedResults;
                    foreach (var (address, value) in array.ImportedResults)
                        imported = imported.SetItem(address, RoundValue(sheet, address, value));
                    if (imported != array.ImportedResults)
                        legacyArrays = legacyArrays.SetItem(index, array with { ImportedResults = imported });
                }
            }
            var tables = sheet.DataTables;
            for (int index = 0; index < tables.Length; index++)
            {
                var table = tables[index];
                var range = table.Output;
                int columns = range.Right - range.Left + 1;
                var stored = table.CalculatedResults;
                if (stored is not null)
                {
                    var rounded = RoundValues(sheet, range.Start, columns, stored.Values);
                    if (rounded != stored.Values) table = table with { CalculatedResults = stored with { Values = rounded } };
                }
                var originals = table.ImportedResults;
                if (!originals.IsDefaultOrEmpty)
                {
                    var rounded = originals.Select((value, offset) => value is { } number
                        ? (FormulaValue?)RoundValue(sheet, AddressAt(range.Start, columns, offset), number) : null).ToImmutableArray();
                    if (!rounded.AsSpan().SequenceEqual(originals.AsSpan())) table = table with { ImportedResults = rounded };
                }
                if (table != tables[index]) tables = tables.SetItem(index, table);
            }
            if (cells != sheet.Cells || legacyArrays != sheet.ArrayFormulas || tables != sheet.DataTables)
                sheets[sheetIndex] = sheet with { Cells = cells, ArrayFormulas = legacyArrays, DataTables = tables };
        }
        return workbook with { Sheets = sheets.MoveToImmutable() };
    }

    internal static Cell RoundSavedCell(Worksheet sheet, CellAddress address, Cell cell)
    {
        string? imported = cell.ImportedCache;
        if (imported is not null)
        {
            var value = FormulaValue.FromCell(new Cell(imported, cell.ImportedCacheKind ?? CellValueKind.Auto));
            var rounded = WorksheetNumberFormatting.ApplyDisplayedPrecision(value, cell.Style);
            if (rounded != value) imported = rounded.Number.ToString("R", CultureInfo.InvariantCulture);
        }
        var calculated = cell.CalculatedCache;
        if (calculated is not null)
            calculated = calculated with
            {
                Value = WorksheetNumberFormatting.ApplyDisplayedPrecision(calculated.Value, cell.Style),
                Array = RoundArray(calculated.Array)
            };
        var importedArray = RoundArray(cell.ImportedArrayCache);
        return imported == cell.ImportedCache && calculated == cell.CalculatedCache && importedArray == cell.ImportedArrayCache
            ? cell : cell with { ImportedCache = imported, CalculatedCache = calculated, ImportedArrayCache = importedArray };

        WorkbookArrayResult? RoundArray(WorkbookArrayResult? array)
        {
            if (array is null) return null;
            var values = RoundValues(sheet, address, array.Columns, array.Values, cell.Style);
            return values == array.Values ? array : array with { Values = values };
        }
    }

    private static ImmutableArray<FormulaValue> RoundValues(Worksheet sheet, CellAddress anchor, int columns,
        ImmutableArray<FormulaValue> values, CellStyle? anchorStyle = null)
    {
        ImmutableArray<FormulaValue>.Builder? rounded = null;
        for (int offset = 0; offset < values.Length; offset++)
        {
            var value = offset == 0 && anchorStyle is not null
                ? WorksheetNumberFormatting.ApplyDisplayedPrecision(values[offset], anchorStyle)
                : RoundValue(sheet, AddressAt(anchor, columns, offset), values[offset]);
            if (value == values[offset]) continue;
            rounded ??= values.ToBuilder();
            rounded[offset] = value;
        }
        return rounded?.MoveToImmutable() ?? values;
    }

    private static CellAddress AddressAt(CellAddress anchor, int columns, int offset) =>
        new(anchor.Row + offset / columns, anchor.Column + offset % columns);

    private static FormulaValue RoundValue(Worksheet sheet, CellAddress address, FormulaValue value) =>
        WorksheetNumberFormatting.ApplyDisplayedPrecision(value, sheet.Cells.GetValueOrDefault(address)?.Style);
}
