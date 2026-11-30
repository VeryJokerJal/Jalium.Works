using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed record SetWorksheetRowHeight(Guid SheetId, int Row, double? HeightPoints) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document) =>
        new SetWorksheetAxisSizes(SheetId, WorksheetAxis.Row, ImmutableDictionary<int, double?>.Empty.Add(Row, HeightPoints)).Apply(document);
}

/// <summary>Clears explicit heights for all rows intersecting the given areas.</summary>
public sealed record RestoreWorksheetAutomaticRowHeight(Guid SheetId, ImmutableArray<CellRange> Areas) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (Areas.IsDefaultOrEmpty) throw new ArgumentException("请选择要恢复自动行高的行。", nameof(Areas));
        var selection = WorksheetSelection.Create(Areas);
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var heights = sheet.RowHeights.RemoveRange(sheet.RowHeights.Keys.Where(selection.HasSelectedRow));
        var automatic = sheet.AutomaticRowHeights?.RemoveRange(sheet.AutomaticRowHeights.Keys.Where(selection.HasSelectedRow));
        if (ReferenceEquals(heights, sheet.RowHeights) && ReferenceEquals(automatic, sheet.AutomaticRowHeights)) return workbook;
        var updated = sheet with { RowHeights = heights, AutomaticRowHeights = automatic is { Count: > 0 } ? automatic : null };
        updated = WorksheetDrawings.Rebase(sheet, WorkbookCharts.PreserveAnchorGeometry(sheet, updated));
        return workbook with { Sheets = workbook.Sheets.SetItem(index, updated) };
    }
}

/// <summary>Sets the width of a column in XLSX character units. Null restores the default width.</summary>
public sealed record SetWorksheetColumnWidth(Guid SheetId, int Column, double? Width) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document) =>
        new SetWorksheetAxisSizes(SheetId, WorksheetAxis.Column, ImmutableDictionary<int, double?>.Empty.Add(Column, Width)).Apply(document);
}

/// <summary>Sets sparse row sizes in points or column sizes in XLSX character units as one edit. Null restores the default.</summary>
public sealed record SetWorksheetAxisSizes(Guid SheetId, WorksheetAxis Axis, ImmutableDictionary<int, double?> Sizes) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (!Enum.IsDefined(Axis)) throw new ArgumentOutOfRangeException(nameof(Axis));
        ArgumentNullException.ThrowIfNull(Sizes);
        bool rows = Axis == WorksheetAxis.Row;
        if (rows && Sizes.Any(size => size.Key is < 0 or >= CellAddress.RowCount || !WorksheetGridLayout.ValidHeight(size.Value)))
            throw new ArgumentException("行号或行高无效，行高需为 1–409 磅。", nameof(Sizes));
        if (!rows && Sizes.Any(size => size.Key is < 0 or >= CellAddress.ColumnCount || size.Value is not null and not (>= 1 and <= 256)))
            throw new ArgumentException("列号或列宽无效，列宽需为 1–256 个数字字符宽。", nameof(Sizes));
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        var current = rows ? sheet.RowHeights : sheet.ColumnWidths;
        var updated = current.ToBuilder();
        foreach (var (position, size) in Sizes)
        {
            if (size is { } value) updated[position] = value;
            else updated.Remove(position);
        }

        var dimensions = updated.ToImmutable();
        var automatic = rows ? sheet.AutomaticRowHeights?.RemoveRange(Sizes.Keys) :
            ReferenceEquals(dimensions, current) ? sheet.AutomaticRowHeights : null;
        if (ReferenceEquals(dimensions, current) && ReferenceEquals(automatic, sheet.AutomaticRowHeights)) return workbook;
        if (rows && dimensions.Count + (automatic?.Count ?? 0) > WorksheetGridLayout.MaximumRowHeights)
            throw new InvalidDataException("自定义行高数量超出预算。");
        if (automatic is { Count: 0 }) automatic = null;
        var sized = rows ? sheet with { RowHeights = dimensions, AutomaticRowHeights = automatic }
            : sheet with { ColumnWidths = dimensions, AutomaticRowHeights = automatic };
        sized = WorksheetDrawings.Rebase(sheet, WorkbookCharts.PreserveAnchorGeometry(sheet, sized));
        return workbook with { Sheets = workbook.Sheets.SetItem(index, sized) };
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
    private readonly double _defaultColumnWidth;
    private readonly int[] _heights;
    private readonly double[] _adjustment;
    private readonly int[] _widths;
    private readonly double[] _columnAdjustment;

    public WorksheetGridLayout(Worksheet worksheet, WorksheetRowVisibility? visibility = null, WorksheetColumnVisibility? columns = null)
        : this(worksheet, visibility, columns, null) { }

    internal WorksheetGridLayout(Worksheet worksheet, WorksheetRowVisibility? visibility, WorksheetColumnVisibility? columns,
        IReadOnlyDictionary<int, double>? calculatedRowHeights, int digitWidth = 7, double defaultColumnWidth = ColumnWidth)
    {
        ArgumentNullException.ThrowIfNull(worksheet);
        _visibility = visibility ?? WorksheetRowVisibility.All;
        _columns = columns ?? WorksheetColumnVisibility.All;
        _base = (worksheet.DefaultRowHeight ?? DefaultRowHeightPoints) / PointsPerPixel;
        _defaultColumnWidth = defaultColumnWidth;
        var heights = worksheet.AutomaticRowHeights ?? ImmutableDictionary<int, double>.Empty;
        if (calculatedRowHeights is { Count: > 0 }) heights = heights.SetItems(calculatedRowHeights);
        if (!worksheet.RowHeights.IsEmpty) heights = heights.SetItems(worksheet.RowHeights);
        var overrides = heights.Where(item => _visibility.IsVisible(item.Key)).OrderBy(item => item.Key).ToArray();
        _heights = new int[overrides.Length];
        _adjustment = new double[overrides.Length + 1];
        for (int index = 0; index < overrides.Length; index++)
        {
            _heights[index] = _visibility.CountBefore(overrides[index].Key);
            _adjustment[index + 1] = _adjustment[index] + overrides[index].Value / PointsPerPixel - _base;
        }
        var widthOverrides = worksheet.ColumnWidths.Where(item => _columns.IsVisible(item.Key)).OrderBy(item => item.Key).ToArray();
        _widths = new int[widthOverrides.Length];
        _columnAdjustment = new double[widthOverrides.Length + 1];
        for (int index = 0; index < widthOverrides.Length; index++)
        {
            _widths[index] = _columns.CountBefore(widthOverrides[index].Key);
            _columnAdjustment[index + 1] = _columnAdjustment[index] + WidthInPixels(widthOverrides[index].Value, digitWidth) - _defaultColumnWidth;
        }
        VisibleRows = _visibility.CountBefore(CellAddress.RowCount);
    }

    public int VisibleRows { get; }
    public int VisibleColumns => _columns.CountBefore(CellAddress.ColumnCount);
    public bool HasVariableColumnWidths => _widths.Length != 0;
    public int ColumnRank(int column) => _columns.CountBefore(column);
    public double ColumnPosition(int column) => VisibleColumnPosition(ColumnRank(column));
    public double VisibleColumnPosition(int rank)
    {
        int index = Array.BinarySearch(_widths, rank);
        return rank * _defaultColumnWidth + _columnAdjustment[index >= 0 ? index : ~index];
    }

    /// <summary>Finds a visible column or the terminal boundary after the last column.</summary>
    public int VisibleColumnAt(double x)
    {
        if (x <= 0) return 0;
        if (!HasVariableColumnWidths) return (int)Math.Min(VisibleColumns, Math.Floor(x / _defaultColumnWidth));
        if (x >= VisibleColumnPosition(VisibleColumns)) return VisibleColumns;
        int left = 0, right = VisibleColumns;
        while (right - left > 1)
        {
            int middle = (left + right) / 2;
            if (VisibleColumnPosition(middle) <= x) left = middle;
            else right = middle;
        }
        return left;
    }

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
        int col = Math.Clamp(VisibleColumnAt(x), 0, Math.Max(0, VisibleColumns - 1));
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
        return new(cell, Emus(x - ColumnPosition(cell.Column)), Emus(y - RowPosition(cell.Row)));
    }

    internal (double X, double Y) MarkerPosition(WorksheetChartMarker marker) =>
        (ColumnPosition(marker.Cell.Column) + marker.ColumnOffset / EmusPerPixel,
            RowPosition(marker.Cell.Row) + marker.RowOffset / EmusPerPixel);

    internal static long Emus(double value) => (long)Math.Round(Math.Max(0, value) * EmusPerPixel);
    internal static bool ValidHeight(double? height) => height is null or (>= 1 and <= 409);
    internal static bool ValidWidth(double? width) => width is null or (>= 0 and <= 256);

    // The XLSX width uses the Normal style font's widest digit at 96 DPI.
    internal static double WidthInPixels(double width, int digitWidth)
        => Math.Max(1, Math.Floor((width + Math.Floor(128d / digitWidth) / 256) * digitWidth));

    internal static double WidthFromPixels(double pixels, int digitWidth) =>
        Math.Clamp(Math.Ceiling(Math.Ceiling(pixels) * 256 / digitWidth - Math.Floor(128d / digitWidth)) / 256, 1, 256);

    internal static void Validate(Worksheet sheet)
    {
        if (!ValidHeight(sheet.DefaultRowHeight) || sheet.RowHeights is null || sheet.RowHeights.Count > MaximumRowHeights ||
            sheet.RowHeights.Any(item => item.Key is < 0 or >= CellAddress.RowCount || !ValidHeight(item.Value)) ||
            sheet.AutomaticRowHeights is { } automatic && (sheet.RowHeights.Count + automatic.Count > MaximumRowHeights ||
                automatic.Any(item => item.Key is < 0 or >= CellAddress.RowCount || !ValidHeight(item.Value))))
            throw new InvalidDataException("工作表默认行高或自定义行高无效。");
        if (sheet.ColumnWidths.Any(item => item.Key is < 0 or >= CellAddress.ColumnCount || !ValidWidth(item.Value)))
            throw new InvalidDataException("工作表自定义列宽无效。");
    }
}
