using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

internal sealed class WorksheetClipboardMap(WorksheetCellClipboard source, ImmutableArray<int> rows, ImmutableArray<int> columns,
    bool transpose)
{
    internal bool Transpose => transpose;
    internal CellRange Bounds => new(new(rows[0], columns[0]), new(rows[^1], columns[^1]));
    internal bool HasGaps => rows[^1] - rows[0] + 1 != rows.Length || columns[^1] - columns[0] + 1 != columns.Length;
    private ImmutableArray<int> Rows => rows;
    private ImmutableArray<int> Columns => columns;

    internal bool SameDestination(WorksheetClipboardMap other) => rows.SequenceEqual(other.Rows) && columns.SequenceEqual(other.Columns);

    internal static WorksheetClipboardMap Create(WorkbookDocument workbook, Guid sheetId, CellAddress destination,
        WorksheetCellClipboard source, WorksheetCellPasteOptions options)
    {
        var sheetRows = WorksheetRowVisibility.All;
        var sheetColumns = WorksheetColumnVisibility.All;
        if (options.VisibleDestinationOnly)
        {
            var calculation = new WorkbookCalculation(workbook);
            sheetRows = calculation.GetRowVisibility(sheetId);
            sheetColumns = calculation.GetColumnVisibility(sheetId);
            if (!sheetRows.IsComplete) throw new InvalidOperationException("无法计算筛选后的目标行。");
        }
        int height = options.Transpose ? source.Columns.Length : source.Rows.Length;
        int width = options.Transpose ? source.Rows.Length : source.Columns.Length;
        int row = sheetRows.CountBefore(destination.Row), column = sheetColumns.CountBefore(destination.Column);
        if (height > sheetRows.CountBefore(CellAddress.RowCount) - row || width > sheetColumns.CountBefore(CellAddress.ColumnCount) - column)
            throw new ArgumentOutOfRangeException(nameof(destination), "粘贴范围超出目标工作表可写入的行列。");
        return new(source, [.. Enumerable.Range(row, height).Select(sheetRows.RowAt)],
            [.. Enumerable.Range(column, width).Select(sheetColumns.ColumnAt)], options.Transpose);
    }

    internal CellAddress DestinationAt(int row, int column) => transpose ? new(rows[column], columns[row]) : new(rows[row], columns[column]);

    internal CellAddress OriginAt(CellAddress destination)
    {
        int row = rows.BinarySearch(destination.Row), column = columns.BinarySearch(destination.Column);
        return transpose ? new(source.Rows[column], source.Columns[row]) : new(source.Rows[row], source.Columns[column]);
    }

    internal string Relocate(string formula, CellAddress origin, CellAddress destination)
    {
        if (HasGaps) return WorkbookReferences.RelocateProjected(formula, origin, destination, transpose, ProjectAddress);
        return transpose ? WorkbookReferences.Transpose(formula, origin, destination) :
            WorkbookReferences.Relocate(formula, destination.Row - origin.Row, destination.Column - origin.Column);
    }

    private CellAddress? ProjectAddress(CellAddress address)
    {
        int row = source.Rows.BinarySearch(address.Row), column = source.Columns.BinarySearch(address.Column);
        return row >= 0 && column >= 0 ? DestinationAt(row, column) : null;
    }

    internal bool Overlaps(CellRange range) => LowerBound(rows, range.Top) < LowerBound(rows, range.Bottom + 1) &&
        LowerBound(columns, range.Left) < LowerBound(columns, range.Right + 1);

    internal bool Contains(CellRange range) => WorksheetCellClipboard.ContainsWhole(range, rows, columns);

    internal IEnumerable<CellRange> CoveredAreas(CellRange range) => Rectangles(rows, columns,
        LowerBound(rows, range.Top), LowerBound(rows, range.Bottom + 1),
        LowerBound(columns, range.Left), LowerBound(columns, range.Right + 1));

    internal ImmutableArray<CellRange> Project(CellRange range) => [.. ProjectAreas(range)];

    private IEnumerable<CellRange> ProjectAreas(CellRange range)
    {
        int top = LowerBound(source.Rows, range.Top), bottom = LowerBound(source.Rows, range.Bottom + 1);
        int left = LowerBound(source.Columns, range.Left), right = LowerBound(source.Columns, range.Right + 1);
        return transpose ? Rectangles(rows, columns, left, right, top, bottom) : Rectangles(rows, columns, top, bottom, left, right);
    }

    internal ImmutableArray<CellRange> ProjectRule(ImmutableArray<CellRange> areas)
    {
        var result = ImmutableArray.CreateBuilder<CellRange>();
        foreach (var area in areas)
        foreach (var target in ProjectAreas(area))
        {
            if (result.Count == WorksheetConditionalFormats.MaximumAreas)
                throw new InvalidDataException("粘贴后的条件格式超出区域数量。请选择连续目标或仅粘贴内容。");
            result.Add(target);
        }
        return result.ToImmutable();
    }

    private static IEnumerable<CellRange> Rectangles(ImmutableArray<int> rows, ImmutableArray<int> columns,
        int top, int endRow, int left, int endColumn)
    {
        if (top == endRow || left == endColumn) yield break;
        foreach (var (firstRow, lastRow) in Runs(rows, top, endRow))
        foreach (var (firstColumn, lastColumn) in Runs(columns, left, endColumn))
            yield return new(new(firstRow, firstColumn), new(lastRow, lastColumn));
    }

    private static IEnumerable<(int First, int Last)> Runs(ImmutableArray<int> axis, int first, int end)
    {
        if (first == end) yield break;
        int start = axis[first];
        for (int index = first + 1; index < end; index++)
        {
            if (axis[index] == axis[index - 1] + 1) continue;
            yield return (start, axis[index - 1]);
            start = axis[index];
        }
        yield return (start, axis[end - 1]);
    }

    private static int LowerBound(ImmutableArray<int> axis, int position)
    {
        int index = axis.BinarySearch(position);
        return index >= 0 ? index : ~index;
    }
}
