using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>Review of a table paste bound to the destination workbook's revision.</summary>
public sealed class WorksheetTablePastePreview
{
    internal WorksheetTablePastePreview(DocumentSnapshot snapshot, Worksheet sheet, CellRange range, int overwrittenCells,
        ImmutableArray<WorksPasteNotice> notices, ImmutableDictionary<CellAddress, WorksTableClipboardCell?> cells,
        ImmutableArray<DocumentEdit> layoutEdits)
    {
        Snapshot = snapshot;
        Sheet = sheet;
        Range = range;
        OverwrittenCells = overwrittenCells;
        Notices = notices;
        _cells = cells;
        _layoutEdits = layoutEdits;
    }

    private readonly ImmutableDictionary<CellAddress, WorksTableClipboardCell?> _cells;
    private readonly ImmutableArray<DocumentEdit> _layoutEdits;
    internal DocumentSnapshot Snapshot { get; }
    internal Worksheet Sheet { get; }
    public Guid DocumentId => Snapshot.Document.Id;
    public Guid SheetId => Sheet.Id;
    public long Revision => Snapshot.Revision;
    public CellRange Range { get; }
    public int OverwrittenCells { get; }
    public ImmutableArray<WorksPasteNotice> Notices { get; }
    public bool RequiresConfirmation => OverwrittenCells != 0 || !Notices.IsEmpty;

    internal EditBatch ToEdit(WorksPasteFormatting formatting, bool acceptChanges)
    {
        if (!Enum.IsDefined(formatting)) throw new ArgumentOutOfRangeException(nameof(formatting));
        if (RequiresConfirmation && !acceptChanges)
            throw new InvalidOperationException("请确认粘贴预览中的格式转换和内容覆盖。");
        var edits = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        foreach (var (address, item) in _cells)
        {
            var previous = Sheet.Cells.GetValueOrDefault(address);
            CellStyle? style = previous?.Style;
            if (formatting == WorksPasteFormatting.KeepSource && item?.Style is { } source)
                style = source with { Locked = style?.Locked, HiddenFormula = style?.HiddenFormula ?? false };
            string literal = item?.Text ?? "";
            edits[address] = literal.Length == 0 && (style is null || style == new CellStyle())
                ? null : new Cell(literal, CellValueKind.Text, style)
                {
                    RichText = formatting == WorksPasteFormatting.KeepSource ? item?.RichText : null
                };
        }
        return new([new SetCells(SheetId, edits.ToImmutable()), .. _layoutEdits]);
    }
}

public static partial class ExcelSdk
{
    /// <summary>Captures a rectangular selection as an editable table of displayed values for other applications.</summary>
    public static WorksTableClipboard CopyTable(WorksSession session, Guid sheetId, CellRange selection,
        bool visibleOnly = true, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var workbook = GetDocument(session, revision);
        var sheet = SheetForOutline(workbook, sheetId);
        var calculation = new WorkbookCalculation(workbook);
        return CopyTable(CopyCells(sheet, selection, calculation, visibleOnly), sheet, calculation);
    }

    internal static WorksTableClipboard CopyTable(WorksheetCellClipboard source, Worksheet sheet, WorkbookCalculation calculation)
    {
        // Column indexes in the packet already reflect filtering. Use unhidden widths when explicitly copying hidden columns.
        var layout = new WorksheetGridLayout(sheet, null, null, null, DocumentOutput.WorksheetDigitWidth(calculation));
        var widths = source.Columns.Select(column => Math.Max(1,
            (layout.ColumnPosition(column + 1) - layout.ColumnPosition(column)) * WorksheetGridLayout.PointsPerPixel)).ToImmutableArray();
        var palette = source.SourceCellPalette ?? WorkbookCellPalette.Default;
        bool formulas = false, adjusted = false;
        var merged = source.Merges.Select(merge => new CellRange(
            new(source.Rows.BinarySearch(merge.Range.Top), source.Columns.BinarySearch(merge.Range.Left)),
            new(source.Rows.BinarySearch(merge.Range.Bottom), source.Columns.BinarySearch(merge.Range.Right)))).ToImmutableArray();
        var vertical = merged.Where(range => range.Bottom != range.Top).ToImmutableArray();
        var horizontal = merged.Where(range => range.Bottom == range.Top).ToDictionary(range => range.Start);
        var mergeMap = new TableMergeMap(vertical, source.Rows.Length, source.Columns.Length);
        var rows = ImmutableArray.CreateBuilder<WorksTableClipboardRow>(source.Rows.Length);
        for (int row = 0; row < source.Rows.Length; row++)
        {
            var cells = ImmutableArray.CreateBuilder<WorksTableClipboardCell>();
            for (int column = 0; column < source.Columns.Length;)
            {
                var merge = mergeMap.At(row, column);
                if (merge is null && horizontal.TryGetValue(new(row, column), out var sameRow)) merge = sameRow;
                int span = merge is { } area ? area.Right - area.Left + 1 : 1;
                var item = source.At(row, column);
                var style = item.Source?.Style;
                bool continued = merge is { } covered && row != covered.Top;
                string text = continued ? "" : item.Calculated.Display(style, CultureInfo.InvariantCulture, source.DateSystem);
                formulas |= item.Source?.IsFormula == true;
                var rich = !continued && item.Source?.RichText is { } runs && runs.PlainText == text
                    ? CopyForeignCharacters(runs, source) : null;
                cells.Add(new(text, span, continued || style is null ? null : PortableStyle(style), []) { RichText = rich });
                column += span;
            }
            rows.Add(new(cells.ToImmutable(), Header: false));
        }
        var notices = ImmutableArray.CreateBuilder<WorksPasteNotice>();
        if (formulas) notices.Add(new("SHEET-TABLE-VALUES", "公式将粘贴为当前显示的计算结果。"));
        if (adjusted) notices.Add(new("SHEET-TABLE-ALIGNMENT", "跨列居中、填充或分散对齐将转换为通用表格对齐方式。"));
        var table = new WorksTableClipboard(widths, rows.MoveToImmutable(), ImmutableDictionary<Guid, RasterAsset>.Empty,
            notices.ToImmutable()) { VerticalMerges = vertical };
        WorksClipboard.Validate(table);
        return table;

        CellStyle PortableStyle(CellStyle style)
        {
            var direct = CopyForeignFont(style, source);
            var alignment = direct.HorizontalAlignment switch
            {
                CellHorizontalAlignment.CenterAcross => CellHorizontalAlignment.Center,
                CellHorizontalAlignment.Distributed => CellHorizontalAlignment.Justify,
                CellHorizontalAlignment.Fill => CellHorizontalAlignment.Left,
                _ => direct.HorizontalAlignment
            };
            adjusted |= alignment != direct.HorizontalAlignment;
            var fill = direct.PatternFill;
            var borders = direct.Borders;
            return direct with
            {
                NumberFormat = CellNumberFormat.General, NumberFormatCode = null, BuiltInNumberFormatId = null,
                HorizontalAlignment = alignment, Color = WorksClipboard.ValidColor(direct.Color) ? direct.Color : null,
                Fill = fill?.BaseColor(palette) ?? (WorksClipboard.ValidColor(direct.Fill) ? direct.Fill : null),
                PatternFill = fill is null ? null : fill with { Foreground = Color(fill.Foreground), Background = Color(fill.Background) },
                Borders = borders is null ? null : borders with
                {
                    Left = Edge(borders.Left), Right = Edge(borders.Right), Top = Edge(borders.Top),
                    Bottom = Edge(borders.Bottom), Diagonal = Edge(borders.Diagonal)
                }
            };
        }

        WorksheetCellColor? Color(WorksheetCellColor? color) => color is null or { Source: WorksheetColorSource.Automatic }
            ? color : new(WorksheetColorSource.Rgb, palette.Resolve(color));
        WorksheetCellBorder? Edge(WorksheetCellBorder? edge) => edge is null ? null : edge with { Color = Color(edge.Color) };
    }

    public static WorksheetTablePastePreview PreviewPasteTable(WorksSession session, Guid sheetId, CellAddress destination,
        WorksTableClipboard table, long? revision = null) => PreviewPasteTable(session.GetSnapshot(revision), sheetId, destination, table);

    /// <summary>Commits the reviewed table, merges and pictures in one undoable edit.</summary>
    public static EditResult PasteTable(WorksSession session, WorksheetTablePastePreview preview,
        WorksPasteFormatting formatting, bool acceptChanges = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, Guid.NewGuid(), "excel.clipboard",
            [preview.ToEdit(formatting, acceptChanges)]));
    }

    internal static WorksheetTablePastePreview PreviewPasteTable(DocumentSnapshot snapshot, Guid sheetId, CellAddress destination,
        WorksTableClipboard table)
    {
        WorksClipboard.Validate(table);
        if (snapshot.Document is not WorkbookDocument workbook)
            throw new ArgumentException("粘贴目标需要是工作簿。", nameof(snapshot));
        if (!destination.IsValid || table.Rows.Length > CellAddress.RowCount - destination.Row ||
            table.ColumnWidths.Length > CellAddress.ColumnCount - destination.Column)
            throw new ArgumentOutOfRangeException(nameof(destination), "表格超出工作表边界。");

        var sheet = SheetForOutline(workbook, sheetId);
        var range = new CellRange(destination, new(destination.Row + table.Rows.Length - 1,
            destination.Column + table.ColumnWidths.Length - 1));
        var visible = ProjectVisibleSelection(new WorkbookCalculation(workbook), sheetId, range);
        if (visible.Rows.Length != table.Rows.Length || visible.Columns.Length != table.ColumnWidths.Length)
            throw new InvalidOperationException("请在不含隐藏行或列的连续区域粘贴表格。");

        var cells = ImmutableDictionary.CreateBuilder<CellAddress, WorksTableClipboardCell?>();
        var sourceMerges = new TableMergeMap(table.VerticalMerges, table.Rows.Length, table.ColumnWidths.Length);
        var merges = new HashSet<CellRange>();
        var drawings = new List<WorksheetDrawing>();
        var heights = new SortedDictionary<int, double>();
        int drawingOrder = sheet.Drawings.Select(item => item.DrawingOrder)
            .Concat(sheet.Charts.Select(item => item.DrawingOrder)).Concat(sheet.DrawingPassthrough.Select(item => item.DrawingOrder))
            .DefaultIfEmpty(-1).Max();
        for (int row = 0; row < table.Rows.Length; row++)
        {
            int targetRow = destination.Row + row, column = destination.Column;
            foreach (var cell in table.Rows[row].Cells)
            {
                var address = new CellAddress(targetRow, column);
                var vertical = sourceMerges.At(row, column - destination.Column);
                bool owner = vertical is null || row == vertical.Value.Top;
                cells.Add(address, owner ? cell : null);
                if (owner && (cell.ColumnSpan > 1 || vertical is not null))
                    merges.Add(new(address, new(destination.Row + (vertical?.Bottom ?? row), column + cell.ColumnSpan - 1)));
                if (cell.ColumnSpan > 1)
                {
                    for (int covered = 1; covered < cell.ColumnSpan; covered++)
                        cells.Add(new(targetRow, column + covered), null);
                }
                if (!cell.Pictures.IsEmpty) PlacePictures(address, cell);
                column += cell.ColumnSpan;
            }
        }

        foreach (var merge in sheet.Merges.Where(item => item.Range.Intersects(range)))
            if (!merges.Remove(merge.Range))
                throw new WorksheetMergeException(merge.Range, "目标区域已有不同的合并结构。请选择其他位置。");
        foreach (var merge in merges)
            if (sheet.Tables.Any(item => item.Range.Intersects(merge)))
                throw new WorksheetMergeException(merge, "结构化表格中的单元格不能合并。请选择其他位置。");
        if (sheet.Protection is not null && (merges.Count != 0 || drawings.Count != 0))
            throw new InvalidOperationException("受保护的工作表不能在粘贴时新增合并区域或图片。");
        if (sheet.Merges.Length + merges.Count > 2048 || sheet.Drawings.Length + sheet.DrawingPassthrough.Length + drawings.Count > 64)
            throw new InvalidDataException("粘贴后的合并区域或绘图对象超出工作表预算。");

        var notices = table.Notices.ToBuilder();
        if (table.ColumnWidths.Any(width => Math.Abs(width - WorksheetGridLayout.ColumnWidth * WorksheetGridLayout.PointsPerPixel) > 1))
            notices.Add(new("TABLE-COLUMN-WIDTH", "列宽会沿用目标工作表。"));
        if (drawings.Count != 0)
        {
            string resize = heights.Count == 0 ? "" : $" 将调整 {heights.Count} 行的行高以容纳图片。";
            notices.Add(new("TABLE-PICTURES", $"复制 {drawings.Count} 张可编辑图片并锚定到单元格。" + resize));
        }
        int overwritten = cells.Count(pair => sheet.Cells.GetValueOrDefault(pair.Key) is { Input.Length: > 0 } before &&
            (before.Input != (pair.Value?.Text ?? "") || before.ValueKind != CellValueKind.Text));
        var layout = ImmutableArray.CreateBuilder<DocumentEdit>();
        foreach (var merge in merges.OrderBy(item => item.Top).ThenBy(item => item.Left))
            layout.Add(new SetWorksheetMerge(sheetId, new WorksheetMerge(Guid.NewGuid(), merge)));
        foreach (var (row, points) in heights)
            layout.Add(new SetWorksheetRowHeight(sheetId, row, points));
        foreach (var drawing in drawings)
            layout.Add(new SetWorksheetDrawing(sheetId, drawing.Id, drawing));
        return new(snapshot, sheet, range, overwritten, notices.ToImmutable(), cells.ToImmutable(), layout.ToImmutable());

        void PlacePictures(CellAddress address, WorksTableClipboardCell cell)
        {
            const double padding = 3, gap = 3, maximumHeight = 409;
            double width = cell.ColumnSpan * WorksheetGridLayout.ColumnWidth * WorksheetGridLayout.PointsPerPixel - 2 * padding;
            double top = cell.Text.Length == 0 ? padding : Math.Min(105, 18 * (1 + cell.Text.Count(character => character == '\n'))) + padding;
            var frames = cell.Pictures.Select(picture => picture.Layout(width, double.PositiveInfinity)).ToArray();
            var widths = frames.Select(frame => Math.Min(1, width / frame.ImageWidth)).ToArray();
            double available = maximumHeight - top - padding - gap * (frames.Length - 1);
            double scale = Math.Min(1, available / frames.Select((frame, index) =>
                Math.Max(frame.Height, frame.ImageHeight) * widths[index]).Sum());
            for (int index = 0; index < frames.Length; index++)
            {
                var frame = frames[index];
                var picture = cell.Pictures[index];
                double factor = scale * widths[index];
                double imageWidth = frame.ImageWidth * factor, imageHeight = frame.ImageHeight * factor;
                double reservedHeight = Math.Max(frame.Height, frame.ImageHeight) * factor;
                var marker = new WorksheetChartMarker(address,
                    Emus(padding + (width - imageWidth) / 2), Emus(top + (reservedHeight - imageHeight) / 2));
                var anchor = new WorksheetChartAnchor(marker, Width: Emus(imageWidth), Height: Emus(imageHeight),
                    Behavior: WorksheetChartAnchorBehavior.MoveOnly);
                if (drawingOrder >= 1_000_000) throw new InvalidDataException("目标绘图顺序超出支持范围。");
                drawings.Add(new(Guid.NewGuid(), $"表格图片 {drawings.Count + 1}", WorksheetDrawingKind.Picture, anchor)
                {
                    Picture = table.Assets[picture.AssetId], Crop = picture.Crop, Rotation = picture.Rotation,
                    AlternateText = picture.AlternateText, DrawingOrder = ++drawingOrder
                });
                top += reservedHeight + gap;
            }
            double original = sheet.RowHeights.GetValueOrDefault(address.Row, sheet.DefaultRowHeight ?? WorksheetGridLayout.DefaultRowHeightPoints);
            double points = Math.Min(maximumHeight, Math.Ceiling(top - gap + padding));
            if (points > original)
                heights[address.Row] = Math.Max(points, heights.GetValueOrDefault(address.Row));
        }

        static long Emus(double points) => Math.Max(1, (long)Math.Round(points * 12_700));
    }
}
