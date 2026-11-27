using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed record SetWorksheetRowHeight(Guid SheetId, int Row, double? HeightPoints) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (Row is < 0 or >= CellAddress.RowCount || !WorksheetGridLayout.ValidHeight(HeightPoints))
            throw new ArgumentException("行号或行高无效，行高需为 1–409 磅。", nameof(HeightPoints));
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var heights = HeightPoints is { } value ? sheet.RowHeights.SetItem(Row, value) : sheet.RowHeights.Remove(Row);
        if (ReferenceEquals(heights, sheet.RowHeights)) return workbook;
        if (heights.Count > WorksheetGridLayout.MaximumRowHeights) throw new InvalidDataException("自定义行高数量超出预算。");
        var revised = WorksheetDrawings.Rebase(sheet, WorkbookCharts.PreserveAnchorGeometry(sheet, sheet with { RowHeights = heights }));
        return workbook with { Sheets = workbook.Sheets.SetItem(index, revised) };
    }
}

public enum WorksheetChartAnchorKind { Absolute, OneCell, TwoCell }
public enum WorksheetChartAnchorBehavior { MoveAndResize, MoveOnly, Fixed }
public readonly record struct WorksheetChartPosition(long X, long Y);

/// <summary>Maps sheet cells and chart anchors to logical pixels at 96 DPI before viewport or page transforms.</summary>
public sealed class WorksheetGridLayout
{
    public const double PointsPerPixel = .75;
    public const double EmusPerPixel = 9_525;
    public const double DefaultRowHeightPoints = 21;
    public const double ColumnWidth = 111;
    internal const int MaximumRowHeights = 100_000;
    private readonly WorksheetRowVisibility _visibility;
    private readonly WorksheetColumnVisibility _columns;
    private readonly double _base;
    private readonly int[] _heights;
    private readonly double[] _adjustment;

    public WorksheetGridLayout(Worksheet worksheet, WorksheetRowVisibility? visibility = null, WorksheetColumnVisibility? columns = null)
    {
        ArgumentNullException.ThrowIfNull(worksheet);
        _visibility = visibility ?? WorksheetRowVisibility.All;
        _columns = columns ?? WorksheetColumnVisibility.All;
        _base = (worksheet.DefaultRowHeight ?? DefaultRowHeightPoints) / PointsPerPixel;
        var overrides = worksheet.RowHeights.Where(item => _visibility.IsVisible(item.Key)).OrderBy(item => item.Key).ToArray();
        _heights = new int[overrides.Length];
        _adjustment = new double[overrides.Length + 1];
        for (int index = 0; index < overrides.Length; index++)
        {
            _heights[index] = _visibility.CountBefore(overrides[index].Key);
            _adjustment[index + 1] = _adjustment[index] + overrides[index].Value / PointsPerPixel - _base;
        }
        VisibleRows = _visibility.CountBefore(CellAddress.RowCount);
    }

    public int VisibleRows { get; }
    public int VisibleColumns => _columns.CountBefore(CellAddress.ColumnCount);
    public int ColumnRank(int column) => _columns.CountBefore(column);
    public int RowRank(int row) => _visibility.CountBefore(row);
    public double RowPosition(int row) => VisibleRowPosition(RowRank(row));
    public double VisibleRowPosition(int rank)
    {
        int index = Array.BinarySearch(_heights, rank);
        return rank * _base + _adjustment[index >= 0 ? index : ~index];
    }

    /// <summary>Returns the visible row containing the coordinate, or the terminal boundary at the end.</summary>
    public int VisibleRowAt(double y)
    {
        if (y <= 0) return 0;
        if (y >= VisibleRowPosition(VisibleRows)) return VisibleRows;
        int left = 0, right = VisibleRows;
        while (right - left > 1)
        {
            int middle = (left + right) / 2;
            if (VisibleRowPosition(middle) <= y) left = middle;
            else right = middle;
        }
        return left;
    }

    public LogicalBounds ChartBounds(WorksheetChartAnchor anchor)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        var (x, y) = anchor.Absolute is { } position ? (position.X / EmusPerPixel, position.Y / EmusPerPixel)
            : MarkerPosition(anchor.From);
        if (anchor.To is not { } to) return new(x, y, anchor.Width / EmusPerPixel, anchor.Height / EmusPerPixel);
        var (right, bottom) = MarkerPosition(to);
        return new(x, y, Math.Max(0, right - x), Math.Max(0, bottom - y));
    }

    public CellAddress CellAt(double x, double y)
    {
        int rank = Math.Clamp(VisibleRowAt(y), 0, Math.Max(0, VisibleRows - 1));
        int col = (int)Math.Clamp(Math.Floor(x / ColumnWidth), 0, Math.Max(0, VisibleColumns - 1));
        return new(VisibleRows == 0 ? 0 : _visibility.RowAt(rank), VisibleColumns == 0 ? 0 : _columns.ColumnAt(col));
    }

    public WorksheetChartAnchor ConvertAnchor(WorksheetChartAnchor anchor, WorksheetChartAnchorKind kind)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (anchor.Kind == kind) return anchor;
        var bounds = ChartBounds(anchor);
        if (bounds.Width <= 0 || bounds.Height <= 0) throw new InvalidOperationException("收起的图表需要可见的锚点。");
        return kind switch
        {
            WorksheetChartAnchorKind.Absolute => new(default, Width: Emus(bounds.Width), Height: Emus(bounds.Height),
                Absolute: new WorksheetChartPosition(Emus(bounds.X), Emus(bounds.Y))),
            WorksheetChartAnchorKind.OneCell => new(MarkerAt(bounds.X, bounds.Y), Width: Emus(bounds.Width), Height: Emus(bounds.Height)),
            _ => new(MarkerAt(bounds.X, bounds.Y), MarkerAt(bounds.X + bounds.Width, bounds.Y + bounds.Height))
        };
    }

    internal WorksheetChartMarker MarkerAt(double x, double y)
    {
        var cell = CellAt(x, y);
        return new(cell, Emus(x - ColumnRank(cell.Column) * ColumnWidth), Emus(y - RowPosition(cell.Row)));
    }

    internal (double X, double Y) MarkerPosition(WorksheetChartMarker marker) =>
        (ColumnRank(marker.Cell.Column) * ColumnWidth + marker.ColumnOffset / EmusPerPixel,
            RowPosition(marker.Cell.Row) + marker.RowOffset / EmusPerPixel);

    internal static long Emus(double value) => (long)Math.Round(Math.Max(0, value) * EmusPerPixel);
    internal static bool ValidHeight(double? height) => height is null or (>= 1 and <= 409);

    internal static void Validate(Worksheet sheet)
    {
        if (!ValidHeight(sheet.DefaultRowHeight) || sheet.RowHeights is null || sheet.RowHeights.Count > MaximumRowHeights ||
            sheet.RowHeights.Any(item => item.Key is < 0 or >= CellAddress.RowCount || !ValidHeight(item.Value)))
            throw new InvalidDataException("工作表默认行高或自定义行高无效。");
    }
}
