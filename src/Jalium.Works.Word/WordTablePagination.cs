using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Marks the first count rows as repeating table headers.</summary>
    public static EditResult SetTableHeaderRows(WorksSession session, Guid tableId, int count, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTablePagination.SetHeaderRows(table, count));

    /// <summary>Changes pagination for an inclusive, zero-based interval of rows.</summary>
    public static EditResult SetTableRowKeepTogether(WorksSession session, Guid tableId, int firstRow, int lastRow,
        bool? keepTogether, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTablePagination.SetRowKeepTogether(table, firstRow, lastRow, keepTogether));

    public static EditResult SetTableDefaultCellMargins(WorksSession session, Guid tableId, TextTableMargins? margins, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTablePagination.SetDefaultMargins(table, margins));

    public static EditResult SetTableCellMargins(WorksSession session, Guid tableId, CellRange selection, TextTableMargins? margins, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTablePagination.SetMargins(table, selection, margins));

    public static EditResult SetTableCellVerticalAlignment(WorksSession session, Guid tableId, CellRange selection,
        TextTableVerticalAlignment alignment, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTablePagination.SetVerticalAlignment(table, selection, alignment));
}

internal static class WordTablePagination
{
    internal static TextTable SetHeaderRows(TextTable table, int count)
    {
        if (count < 0 || count > table.Rows.Length)
            throw new ArgumentOutOfRangeException(nameof(count), "重复表头行数超出表格范围。");
        return UpdateRows(table, 0, table.Rows.Length - 1, (index, row) => row with { Header = index < count });
    }

    internal static TextTable SetRowKeepTogether(TextTable table, int firstRow, int lastRow, bool? keepTogether)
    {
        if (firstRow < 0 || lastRow < firstRow || lastRow >= table.Rows.Length)
            throw new ArgumentOutOfRangeException(nameof(firstRow), "请选择表格内的行。");
        return UpdateRows(table, firstRow, lastRow, (_, row) => row with { KeepTogether = keepTogether });
    }

    internal static TextTable SetDefaultMargins(TextTable table, TextTableMargins? margins)
    {
        margins = CheckedMargins(margins);
        return table.CellMargins == margins ? table : table with { CellMargins = margins };
    }

    internal static TextTable SetMargins(TextTable table, CellRange selection, TextTableMargins? margins)
    {
        margins = CheckedMargins(margins);
        return UpdateCells(table, selection, cell => cell with { Margins = margins });
    }

    internal static TextTable SetVerticalAlignment(TextTable table, CellRange selection, TextTableVerticalAlignment alignment)
    {
        if (!Enum.IsDefined(alignment)) throw new ArgumentOutOfRangeException(nameof(alignment));
        return UpdateCells(table, selection, cell => cell with { VerticalAlignment = alignment });
    }

    private static TextTableMargins? CheckedMargins(TextTableMargins? margins)
    {
        if (margins is { IsValid: false }) throw new ArgumentOutOfRangeException(nameof(margins), "内边距数值应为 0 到 14,400 磅。");
        return margins is { IsEmpty: true } ? null : margins;
    }

    internal static TextTable UpdateCells(TextTable table, CellRange selection, Func<TextTableCell, TextTableCell> change)
    {
        if (selection.Top < 0 || selection.Left < 0 || selection.Bottom >= table.Rows.Length || selection.Right >= table.ColumnWidths.Length)
            throw new ArgumentOutOfRangeException(nameof(selection), "请选择表格内的单元格。");
        var rows = table.Rows.ToBuilder();
        bool changed = false;
        foreach (var slot in new TextTableGrid(table).Owners())
        {
            if (!slot.Range.Intersects(selection)) continue;
            var updated = change(slot.Cell);
            if (updated == slot.Cell) continue;
            var row = rows[slot.Row];
            rows[slot.Row] = row with { Cells = row.Cells.SetItem(slot.Index, updated) };
            changed = true;
        }
        return changed ? table with { Rows = rows.MoveToImmutable() } : table;
    }

    internal static TextTable UpdateRows(TextTable table, int first, int last, Func<int, TextTableRow, TextTableRow> change)
    {
        var rows = table.Rows.ToBuilder();
        bool changed = false;
        for (int index = first; index <= last; index++)
        {
            var current = rows[index];
            var updated = change(index, current);
            if (updated == current) continue;
            rows[index] = updated;
            changed = true;
        }
        return changed ? table with { Rows = rows.MoveToImmutable() } : table;
    }
}
