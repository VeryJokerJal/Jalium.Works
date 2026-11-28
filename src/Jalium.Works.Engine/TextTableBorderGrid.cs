using static Jalium.Works.Engine.TextTableBorderEdges;

namespace Jalium.Works.Engine;

/// <summary>Resolves the two declarations for each physical grid boundary.</summary>
internal sealed class TextTableBorderGrid(TextTable table, TextTableGrid grid, TextTableStyleResolver.TableAppearance appearance)
{
    private readonly BorderCell[]?[] _rows = new BorderCell[table.Rows.Length][];
    private readonly TextTableBorders? _tableBorders = appearance.DirectTableBorders;
    private readonly int _columns = table.ColumnWidths.Length;

    internal static TextTableBorderGrid? ForDrawing(TextTable table, TextTableGrid grid, TextTableStyleResolver.TableAppearance appearance) =>
        appearance.IsDefaultGrid && table.Rows.All(row => row.Borders is null && row.Cells.All(cell => cell.Borders is null))
            ? null : new(table, grid, appearance);

    internal IEnumerable<TextTableBorderSegment> Segments(CellRange cell)
    {
        foreach (var edge in new[] { Top, Bottom })
            foreach (var segment in Horizontal(cell, edge))
                yield return segment;
        foreach (var edge in new[] { Left, Right })
            foreach (var segment in Vertical(cell, cell.Top, cell.Bottom + 1, edge))
                yield return segment;
        foreach (var edge in new[] { DiagonalDown, DiagonalUp })
            if (Diagonal(cell, edge) is { } border) yield return new(edge, 0, 1, border);
    }

    internal IEnumerable<TextTableBorderSegment> Horizontal(CellRange cell, TextTableBorderEdges edge, int? repeatedHeaderRows = null)
    {
        bool firstSide = edge == Top;
        int row = firstSide ? repeatedHeaderRows ?? cell.Top : cell.Bottom;
        int oppositeRow = firstSide ? row - 1 : row + 1;
        if (oppositeRow < 0 || oppositeRow >= table.Rows.Length)
        {
            if (Collapse(Resolve(At(row, cell.Left), null, edge, edge), default) is { } border)
                yield return new(edge, cell.Left, cell.Right + 1, border);
            yield break;
        }

        var adjacentSide = firstSide ? Bottom : Top;
        foreach (var segment in Combine(cell.Left, cell.Right + 1, edge, column =>
        {
            var own = At(row, column);
            var adjacent = At(oppositeRow, column);
            var a = Resolve(own, adjacent, edge, InsideHorizontal);
            var b = Resolve(adjacent, own, adjacentSide, InsideHorizontal);
            return firstSide ? Collapse(b, a) : Collapse(a, b);
        }))
            yield return segment;
    }

    internal IEnumerable<TextTableBorderSegment> Vertical(CellRange cell, int first, int end, TextTableBorderEdges edge) =>
        Combine(first, end, edge, row => VerticalAt(cell, row, edge));

    internal bool IsInside(CellRange cell, TextTableBorderEdges edge) => edge switch
    {
        Top => cell.Top > 0,
        Bottom => cell.Bottom + 1 < table.Rows.Length,
        Left => cell.Left > 0,
        Right => cell.Right + 1 < _columns,
        _ => false
    };

    private TextTableBorder? VerticalAt(CellRange cell, int row, TextTableBorderEdges edge)
    {
        bool firstSide = edge == Left;
        int column = firstSide ? cell.Left : cell.Right;
        int oppositeColumn = firstSide ? column - 1 : column + 1;
        var own = At(row, column);
        if (oppositeColumn < 0 || oppositeColumn >= _columns) return Collapse(Resolve(own, null, edge, edge), default);
        var adjacent = At(row, oppositeColumn);
        var a = Resolve(own, adjacent, edge, InsideVertical);
        var b = Resolve(adjacent, own, firstSide ? Right : Left, InsideVertical);
        return firstSide ? Collapse(b, a) : Collapse(a, b);
    }

    internal TextTableBorder? Diagonal(CellRange cell, TextTableBorderEdges edge)
    {
        var own = At(cell.Top, cell.Left);
        return Collapse(Resolve(own, null, edge, edge), default);
    }

    private BorderCandidate Resolve(BorderCell cell, BorderCell? adjacent, TextTableBorderEdges side, TextTableBorderEdges tableSide)
    {
        var border = cell.Direct?[side];
        if (border is null or { Style: TextTableBorderStyle.None })
            border = appearance.Border(cell.Regions, adjacent?.Regions ?? 0, side, tableSide, cell: true);
        if (border is not (null or { Style: TextTableBorderStyle.None })) return new(border, IsCell: true);

        var rowBorders = table.Rows[cell.Slot.Row].Borders;
        var adjacentRowBorders = adjacent is { } other ? table.Rows[other.Slot.Row].Borders : null;
        var rowSide = tableSide == InsideHorizontal && rowBorders != adjacentRowBorders ? side : tableSide;
        return new(rowBorders?[rowSide] ?? rowBorders?[tableSide] ?? _tableBorders?[tableSide] ??
            appearance.Border(cell.Regions, adjacent?.Regions ?? 0, side, tableSide, cell: false), IsCell: false);
    }

    private BorderCell At(int row, int column)
    {
        var cells = _rows[row] ??= grid.Row(row).Select(slot =>
        {
            var direct = slot.IsOwner ? slot.Cell.Borders : TextTableBorders.Cascade(grid.Resolve(slot.Range.Start).Cell.Borders, slot.Cell.Borders);
            return new BorderCell(slot, direct, appearance.Regions(slot, physicalRow: true));
        }).ToArray();
        int low = 0, high = cells.Length - 1;
        while (low <= high)
        {
            int index = (low + high) / 2;
            var cell = cells[index];
            if (column < cell.Slot.Range.Left) high = index - 1;
            else if (column > cell.Slot.Range.Right) low = index + 1;
            else return cell;
        }
        throw new InvalidDataException("表格边框的列范围不完整。");
    }

    private static TextTableBorder? Collapse(BorderCandidate first, BorderCandidate second)
    {
        var a = first.Border;
        var b = second.Border;
        if (a?.Style == TextTableBorderStyle.Nil || b?.Style == TextTableBorderStyle.Nil) return null;
        if (a is not { Visible: true }) return b is { Visible: true } ? b : null;
        if (b is not { Visible: true } || a == b) return a;
        if (first.IsCell != second.IsCell) return first.IsCell ? a : b;
        int comparison = Weight(a).CompareTo(Weight(b));
        if (comparison != 0) return comparison > 0 ? a : b;
        if (a.Style != b.Style) return a.Style < b.Style ? a : b;
        return Brightness(a).CompareTo(Brightness(b)) <= 0 ? a : b;
    }

    private static int Weight(TextTableBorder border) => border.Style is TextTableBorderStyle.Dotted or TextTableBorderStyle.Dashed
        ? 1 : (int)border.Style * border.Size;

    private static (int Total, int BlueGreen, int Green) Brightness(TextTableBorder border)
    {
        uint rgb = border.Rgb;
        int red = (byte)(rgb >> 16), green = (byte)(rgb >> 8), blue = (byte)rgb;
        return (red + blue + 2 * green, blue + 2 * green, green);
    }

    private static IEnumerable<TextTableBorderSegment> Combine(int start, int end, TextTableBorderEdges edge, Func<int, TextTableBorder?> find)
    {
        var border = find(start);
        for (int index = start + 1; index < end; index++)
        {
            var next = find(index);
            if (next == border) continue;
            if (border is not null) yield return new(edge, start, index, border);
            (start, border) = (index, next);
        }
        if (border is not null) yield return new(edge, start, end, border);
    }

    private readonly record struct BorderCandidate(TextTableBorder? Border, bool IsCell);
    private readonly record struct BorderCell(TextTableSlot Slot, TextTableBorders? Direct, int Regions);
}
