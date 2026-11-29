using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal static partial class WorkbookTables
{
    internal static WorkbookDocument OnStructureChange(WorkbookDocument workbook, Worksheet edited, WorksheetStructureChange change)
    {
        var sheets = workbook.Sheets;
        var inserted = new Dictionary<CellAddress, Cell?>();
        int targetIndex = DocumentValidation.IndexOf(sheets, sheet => sheet.Id == edited.Id);
        for (int index = 0; index < sheets.Length; index++)
        {
            var sheet = sheets[index];
            if (sheet.Tables.IsEmpty) continue;
            bool move = sheet.Id == edited.Id;
            var tables = sheet.Tables.Select(table =>
            {
                var range = move ? MoveRange(table) : table.Range;
                var updated = table with
                {
                    Range = range,
                    Columns = table.Columns.Select(column => column with
                    {
                        CalculatedFormula = column.CalculatedFormula is { } calculated ? AdjustCalculated(table, range, calculated, move) : null,
                        TotalsFormula = column.TotalsFormula is { } totals ? Rewrite(totals) : null
                    }).ToImmutableArray()
                };
                if (move && change.Reorder is { } reorder && change.Axis == WorksheetAxis.Column &&
                    !reorder.IsTranslation(table.Range.Left, table.Range.Right))
                {
                    var columns = new WorkbookTableColumn[table.Columns.Length];
                    int Destination(int offset) => reorder.Map(table.Range.Left + offset) - range.Left;
                    for (int col = 0; col < columns.Length; col++)
                        columns[Destination(col)] = updated.Columns[col];
                    updated = updated with
                    {
                        Columns = columns.ToImmutableArray(),
                        FilterColumns = [.. table.FilterColumns.Select(filter => filter with { Column = Destination(filter.Column) })]
                    };
                }
                if (move && change is { Axis: WorksheetAxis.Row, Insert: true } &&
                    change.Index >= table.FirstDataRow && change.Index <= table.Range.Bottom)
                {
                    int last = Math.Min(change.Index + change.Count - 1, updated.LastDataRow);
                    if (last >= change.Index && updated.Range.Count > DocumentValidation.MaximumCells)
                        throw new InvalidDataException("插入后的结构化表格超出单元格预算。");
                    for (int col = 0; col < updated.Columns.Length; col++)
                        if (updated.Columns[col].CalculatedFormula is { } formula)
                            for (int row = change.Index; row <= last; row++)
                            {
                                var address = new CellAddress(row, range.Left + col);
                                var style = sheet.Cells.GetValueOrDefault(address)?.Style;
                                inserted.Add(address, new Cell(WorkbookReferences.Relocate(formula, row - updated.FirstDataRow, 0), Style: style));
                            }
                }
                if (move && (range != table.Range || change.Reorder is not null) && table.SortState is not null)
                    updated = updated with { SortState = WorksheetSorting.ForTable(WorksheetSorting.Rebase(table.SortState, change), updated) };
                return range == table.Range && updated.Columns.SequenceEqual(table.Columns) &&
                    updated.FilterColumns.SequenceEqual(table.FilterColumns) && updated.SortState == table.SortState ? table : updated;

                string Rewrite(string formula) => WorkbookReferences.RewriteStructure(formula, sheet.Name, edited.Name, change);

                string AdjustCalculated(WorkbookTable old, CellRange next, string formula, bool moveRows)
                {
                    if (!moveRows || change.Axis != WorksheetAxis.Row) return Rewrite(formula);
                    int inputRow = old.FirstDataRow;
                    if (change.Reorder is { } reorder)
                        return inputRow <= old.LastDataRow
                            ? Rewrite(WorkbookReferences.Relocate(formula, reorder.Unmap(next.Top + 1) - inputRow, 0)) : Rewrite(formula);
                    if (!change.Insert && inputRow >= change.Index && inputRow < change.Index + change.Count)
                        inputRow = change.Index + change.Count;
                    if (inputRow > old.LastDataRow && !change.Insert) return formula;
                    if (change.MoveCoordinate(inputRow) is not { } outputRow) return Rewrite(formula);
                    return WorkbookReferences.Relocate(
                        Rewrite(WorkbookReferences.Relocate(formula, inputRow - old.FirstDataRow, 0)),
                        next.Top + 1 - outputRow, 0);
                }
            }).ToImmutableArray();
            if (!tables.SequenceEqual(sheet.Tables)) sheets = sheets.SetItem(index, sheet with { Tables = tables });
        }
        if (sheets == workbook.Sheets && inserted.Count == 0) return workbook;
        Validate(sheets);
        return ApplyGenerated(workbook with { Sheets = sheets }, targetIndex, inserted, checkValidation: true);

        CellRange MoveRange(WorkbookTable table)
        {
            int start = change.Coordinate(table.Range.Start), end = change.Coordinate(table.Range.End);
            if (change.Reorder is { } reorder)
            {
                var moved = change.MoveRange(start, end)!.Value;
                if (change.Axis == WorksheetAxis.Row &&
                    (reorder.Map(start) != moved.First || table.HasTotalsRow && reorder.Map(end) != moved.Last))
                    throw new InvalidOperationException("移动会将表格标题或汇总行移入数据区域。请移动整个表格。");
                return new(change.At(table.Range.Start, moved.First), change.At(table.Range.End, moved.Last));
            }
            if (change.Axis == WorksheetAxis.Column &&
                (change.Insert ? change.Index > start && change.Index <= end :
                    change.Index <= end && change.Index + change.Count > start))
                throw new InvalidOperationException("结构编辑会改变表格列。请先将表格转换为区域。");
            if (change.MoveCoordinate(start) is null || table.HasTotalsRow && change.Axis == WorksheetAxis.Row &&
                change.MoveCoordinate(end) is null || change.Insert && change.MoveCoordinate(end) is null)
                throw new InvalidOperationException("结构编辑会移除表格标题、汇总行或超出工作表边界。");
            var range = change.MoveRange(start, end) ?? throw new InvalidOperationException("结构编辑会移除表格。");
            return new CellRange(change.At(table.Range.Start, range.First), change.At(table.Range.End, range.Last));
        }
    }
}
