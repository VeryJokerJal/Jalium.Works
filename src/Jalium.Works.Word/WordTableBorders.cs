using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static Jalium.Works.Engine.TextTableBorderEdges;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Sets direct table border overrides. Null restores the table style's boundaries.</summary>
    public static EditResult SetTableBorders(WorksSession session, Guid tableId, TextTableBorders? borders, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableBorderEditing.SetTable(table, borders));

    /// <summary>Sets table border exceptions for the inclusive interval of rows.</summary>
    public static EditResult SetTableRowBorders(WorksSession session, Guid tableId, int firstRow, int lastRow,
        TextTableBorders? borders, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableBorderEditing.SetRows(table, firstRow, lastRow, borders));

    /// <summary>Sets the selected perimeter, interior or diagonal edges. Null clears the direct override.</summary>
    public static EditResult SetTableCellBorders(WorksSession session, Guid tableId, CellRange selection, TextTableBorderEdges edges,
        TextTableBorder? border, long? revision = null) =>
        EditTable(session, tableId, revision, (_, table) => WordTableBorderEditing.SetCells(table, selection, edges, border));

    /// <summary>Returns the visible edge segments of a cell or its containing merged rectangle.</summary>
    public static ImmutableArray<TextTableBorderSegment> InspectTableCellBorders(WorksSession session, Guid tableId, CellAddress cell,
        long? revision = null)
    {
        var document = StyleDocument(session, revision);
        var table = FindTable(document, tableId);
        var grid = new TextTableGrid(table);
        var style = new TextTableStyleResolver(document.TableStyles).ForTable(table);
        return [.. new TextTableBorderGrid(table, grid, style).Segments(grid.Resolve(cell).Range)];
    }
}

internal static class WordTableBorderEditing
{
    internal static TextTable SetTable(TextTable table, TextTableBorders? borders)
    {
        borders = CheckTableBorders(borders);
        return WordTableStyling.ChangeDesign(table, design => design with { Borders = borders });
    }

    internal static TextTable SetRows(TextTable table, int firstRow, int lastRow, TextTableBorders? borders)
    {
        if (firstRow < 0 || lastRow < firstRow || lastRow >= table.Rows.Length)
            throw new ArgumentOutOfRangeException(nameof(firstRow), "请选择表格内的行。");
        borders = CheckTableBorders(borders);
        return WordTablePagination.UpdateRows(table, firstRow, lastRow, (_, row) => row with { Borders = borders });
    }

    internal static TextTable SetCells(TextTable table, CellRange selection, TextTableBorderEdges edges, TextTableBorder? border)
    {
        if (selection.Top < 0 || selection.Left < 0 || selection.Bottom >= table.Rows.Length || selection.Right >= table.ColumnWidths.Length)
            throw new ArgumentOutOfRangeException(nameof(selection), "请选择表格内的单元格。");
        if ((edges & ~All) != 0) throw new ArgumentOutOfRangeException(nameof(edges));
        if (border?.IsValid == false) throw new ArgumentException("边框需要有效的线型、线宽和 RGB 颜色。", nameof(border));
        if (edges == None) return table;

        var grid = new TextTableGrid(table);
        var area = IncludeMergedCells(grid, selection);
        return WordTablePagination.UpdateRows(table, area.Top, area.Bottom, Update);

        TextTableRow Update(int row, TextTableRow original)
        {
            var cells = original.Cells;
            foreach (var slot in grid.Row(row))
            {
                if (!slot.Range.Intersects(area)) continue;
                var target = CellEdges(slot);
                if (target == None) continue;
                var next = (slot.Cell.Borders ?? new()).With(target, border);
                TextTableBorders? applied = next.IsEmpty ? null : next;
                if (applied != slot.Cell.Borders)
                    cells = cells.SetItem(slot.Index, slot.Cell with { Borders = applied });
            }
            return cells == original.Cells ? original : original with { Cells = cells };
        }

        TextTableBorderEdges CellEdges(TextTableSlot slot)
        {
            var range = slot.Range;
            TextTableBorderEdges target = None;
            if (slot.IsOwner && Applies(Top, range.Top == area.Top, InsideHorizontal)) target |= Top;
            // For a vertical merge the last physical cell carries the bottom edge in Word.
            if ((slot.IsOwner || slot.Row == range.Bottom) && Applies(Bottom, range.Bottom == area.Bottom, InsideHorizontal)) target |= Bottom;
            if (Applies(Left, range.Left == area.Left, InsideVertical)) target |= Left;
            if (Applies(Right, range.Right == area.Right, InsideVertical)) target |= Right;
            if (slot.IsOwner) target |= edges & (DiagonalDown | DiagonalUp);
            return target;
        }

        bool Applies(TextTableBorderEdges exterior, bool atBoundary, TextTableBorderEdges interior) =>
            (edges & (atBoundary ? exterior : interior)) != 0;
    }

    internal static TextTable PreservePerimeter(TextTableGrid source, TextTable rebuilt, CellRange area)
    {
        var target = new TextTableGrid(rebuilt);
        var first = source.Resolve(area.Start).Cell.Borders;
        return WordTablePagination.UpdateRows(rebuilt, area.Top, area.Bottom, (row, model) =>
        {
            var prior = source.Row(row).Where(slot => slot.Range.Intersects(area)).ToArray();
            var cells = model.Cells;
            foreach (var slot in target.Row(row))
            {
                var range = slot.Range;
                if (!range.Intersects(area)) continue;
                var left = At(range.Left);
                var right = range.Left == range.Right ? left : At(range.Right);
                bool firstCell = row == area.Top && range.Left == area.Left;
                bool continuation = !slot.IsOwner;
                var borders = new TextTableBorders(
                    Top: row == area.Top ? left?.Top : null,
                    Left: range.Left == area.Left ? left?.Left ?? (continuation && first?.Left is not null ? TextTableBorder.None : null) : null,
                    Bottom: row == area.Bottom ? left?.Bottom : null,
                    Right: range.Right == area.Right ? right?.Right ?? (continuation && first?.Right is not null ? TextTableBorder.None : null) : null,
                    DiagonalDown: firstCell ? first?.DiagonalDown : null,
                    DiagonalUp: firstCell ? first?.DiagonalUp : null);
                TextTableBorders? applied = borders.IsEmpty ? null : borders;
                if (applied != slot.Cell.Borders) cells = cells.SetItem(slot.Index, slot.Cell with { Borders = applied });
            }
            return cells == model.Cells ? model : model with { Cells = cells };

            TextTableBorders? At(int column)
            {
                var cell = prior.First(slot => slot.Range.Left <= column && slot.Range.Right >= column);
                return cell.IsOwner ? cell.Cell.Borders : TextTableBorders.Cascade(source.Resolve(cell.Range.Start).Cell.Borders, cell.Cell.Borders);
            }
        });
    }

    private static CellRange IncludeMergedCells(TextTableGrid grid, CellRange selection)
    {
        CellRange previous;
        do
        {
            previous = selection;
            for (int row = selection.Top; row <= selection.Bottom; row++)
                foreach (var cell in grid.Row(row))
                    if (cell.Range.Intersects(selection))
                        selection = new(new(Math.Min(selection.Top, cell.Range.Top), Math.Min(selection.Left, cell.Range.Left)),
                            new(Math.Max(selection.Bottom, cell.Range.Bottom), Math.Max(selection.Right, cell.Range.Right)));
        } while (selection != previous);
        return selection;
    }

    private static TextTableBorders? CheckTableBorders(TextTableBorders? borders)
    {
        if (borders?.IsValid(cell: false) == false)
            throw new ArgumentException("表格边框需要有效的线型、线宽和 RGB 颜色，对角线应用于单元格。", nameof(borders));
        return borders is { IsEmpty: false } ? borders : null;
    }
}
