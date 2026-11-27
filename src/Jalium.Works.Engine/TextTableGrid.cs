using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Maps the left edge of each continuing cell to its vertical merge.</summary>
internal sealed class TableMergeMap
{
    private readonly List<CellRange>?[] _rows;
    private static readonly IComparer<CellRange> ColumnOrder = Comparer<CellRange>.Create((a, b) => a.Left.CompareTo(b.Left));

    internal TableMergeMap(ImmutableArray<CellRange> merges, int rows, int columns)
    {
        if (merges.IsDefault || merges.Length > (long)rows * columns / 2) throw Invalid();
        _rows = merges.IsEmpty ? [] : new List<CellRange>?[rows];
        foreach (var range in merges)
        {
            if (range.Top < 0 || range.Bottom >= rows || range.Left < 0 || range.Right >= columns || range.Top == range.Bottom)
                throw Invalid();
            var normalized = new CellRange(new(range.Top, range.Left), new(range.Bottom, range.Right));
            for (int row = range.Top; row <= range.Bottom; row++)
                (_rows[row] ??= []).Add(normalized);
            Count += range.Bottom - range.Top + 1;
            if (Count > (long)rows * columns) throw Invalid();
        }
        foreach (var ranges in _rows)
        {
            if (ranges is not { Count: > 1 }) continue;
            ranges.Sort(ColumnOrder);
            for (int index = 1; index < ranges.Count; index++)
                if (ranges[index - 1].Right >= ranges[index].Left) throw Invalid();
        }
    }

    internal int Count { get; }

    internal CellRange? At(int row, int column)
    {
        if (_rows.Length == 0 || _rows[row] is not { } ranges) return null;
        var key = new CellRange(new(row, column), new(row, column));
        int index = ranges.BinarySearch(key, ColumnOrder);
        return index < 0 ? null : ranges[index];
    }

    internal static InvalidDataException Invalid() => new("表格的纵向合并必须覆盖相同的列，且各合并区域不能重叠。");
}

internal readonly record struct TextTableSlot(int Row, int Index, TextTableCell Cell, CellRange Range)
{
    internal bool IsOwner => Row == Range.Top;
}

internal sealed class TextTableGrid(TextTable table)
{
    private readonly TableMergeMap _merges = new(table.VerticalMerges, table.Rows.Length, table.ColumnWidths.Length);

    internal IEnumerable<TextTableSlot> Row(int row)
    {
        int column = 0;
        var cells = table.Rows[row].Cells;
        for (int index = 0; index < cells.Length; index++)
        {
            var cell = cells[index];
            yield return new(row, index, cell, _merges.At(row, column) ??
                new CellRange(new(row, column), new(row, column + cell.ColumnSpan - 1)));
            column += cell.ColumnSpan;
        }
    }

    internal IEnumerable<TextTableSlot> Owners() =>
        Enumerable.Range(0, table.Rows.Length).SelectMany(Row).Where(slot => slot.IsOwner);

    internal TextTableSlot Resolve(CellAddress address)
    {
        if (address.Row < 0 || address.Row >= table.Rows.Length || address.Column < 0 || address.Column >= table.ColumnWidths.Length)
            throw new ArgumentOutOfRangeException(nameof(address), "请选择表格内的单元格。");
        var match = Row(address.Row).First(slot => slot.Range.Contains(address));
        return match.IsOwner ? match : Row(match.Range.Top).First(slot => slot.Range.Left == match.Range.Left);
    }

    internal void Validate()
    {
        if (_merges.Count == 0) return;
        int found = 0;
        for (int row = 0; row < table.Rows.Length; row++)
        {
            foreach (var slot in Row(row))
            {
                if (slot.Range.Top == slot.Range.Bottom) continue;
                if (slot.Cell.ColumnSpan != slot.Range.Right - slot.Range.Left + 1 ||
                    !slot.IsOwner && HasContent(slot.Cell))
                    throw TableMergeMap.Invalid();
                found++;
            }
        }
        if (found != _merges.Count) throw TableMergeMap.Invalid();
    }

    internal static bool HasContent(TextTableCell cell) => cell.Paragraphs.Length != 1 ||
        cell.Paragraphs.Any(paragraph => paragraph.Role != ParagraphRole.Body || paragraph.StyleId is not null ||
            paragraph.OutlineLevel is not null || paragraph.Numbering is not null || !paragraph.Links.IsEmpty ||
            !paragraph.Fields.IsEmpty || !paragraph.Bookmarks.IsEmpty || paragraph.Typography is not null ||
            paragraph.ExplicitAlignment || paragraph.SuppressLineNumbering || paragraph.Proofing is not null ||
            paragraph.Runs.Any(run => run.Text.Length != 0 || run.Picture is not null || run.Equation is not null || run.ContentControl is not null));
}
