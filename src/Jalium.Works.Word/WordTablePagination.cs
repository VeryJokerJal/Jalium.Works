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

    /// <summary>Reads the pagination of the first paragraph in the row's first cell.</summary>
    public static TextParagraphPagination GetTableRowPagination(WorksSession session, Guid tableId, int row, long? revision = null)
    {
        var document = GetDocument(session, revision);
        var table = FindTable(document, tableId);
        WordTablePagination.ValidateRows(table, row, row);
        var appearance = new TextTableStyleResolver(document.TableStyles).ForTable(table);
        return TextParagraphPagination.ForTableRow(new TextStyleResolver(document.Styles), appearance, new TextTableGrid(table).Row(row).First());
    }

    /// <summary>Sets the keep-with-next property for the first paragraph of each selected row. Null restores its inherited setting.</summary>
    public static EditResult SetTableRowKeepWithNext(WorksSession session, Guid tableId, int firstRow, int lastRow,
        bool? keepWithNext, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTablePagination.SetRowParagraphPagination(table, firstRow, lastRow,
            rules => rules with { KeepWithNext = keepWithNext }));

    /// <summary>Sets the page-break-before property for the first paragraph of each selected row. Null restores its inherited setting.</summary>
    public static EditResult SetTableRowPageBreakBefore(WorksSession session, Guid tableId, int firstRow, int lastRow,
        bool? pageBreakBefore, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTablePagination.SetRowParagraphPagination(table, firstRow, lastRow,
            rules => rules with { PageBreakBefore = pageBreakBefore }));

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
        ValidateRows(table, firstRow, lastRow);
        return UpdateRows(table, firstRow, lastRow, (_, row) => row with { KeepTogether = keepTogether });
    }

    internal static void ValidateRows(TextTable table, int firstRow, int lastRow)
    {
        if (firstRow < 0 || lastRow < firstRow || lastRow >= table.Rows.Length)
            throw new ArgumentOutOfRangeException(nameof(firstRow), "请选择表格内的行。");
    }

    internal static TextTable SetRowParagraphPagination(TextTable table, int firstRow, int lastRow,
        Func<TextParagraphPagination, TextParagraphPagination> change)
    {
        ValidateRows(table, firstRow, lastRow);
        var grid = new TextTableGrid(table);
        return UpdateRows(table, firstRow, lastRow, (index, row) =>
        {
            var first = grid.Row(index).First();
            if (!first.IsOwner || first.Cell.Paragraphs.IsEmpty) return row;
            var paragraph = first.Cell.Paragraphs[0];
            var rules = change(paragraph.Pagination ?? TextParagraphPagination.Empty);
            var next = rules == TextParagraphPagination.Empty ? null : rules;
            if (paragraph.Pagination == next) return row;
            var cell = first.Cell with { Paragraphs = first.Cell.Paragraphs.SetItem(0, paragraph with { Pagination = next }) };
            return row with { Cells = row.Cells.SetItem(first.Index, cell) };
        });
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
