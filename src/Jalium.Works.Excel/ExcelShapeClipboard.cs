using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>Editable worksheet drawings positioned at a cell in a specific workbook revision.</summary>
public sealed class WorksheetShapePastePreview
{
    private readonly ImmutableArray<(TextFigureNode Source, WorksheetDrawing Drawing)> _drawings;
    private readonly string _accent;
    private readonly string _ink;

    internal WorksheetShapePastePreview(DocumentSnapshot snapshot, Worksheet sheet, CellAddress destination,
        TextFigureNode shape, ImmutableArray<(TextFigureNode Source, WorksheetDrawing Drawing)> drawings,
        string accent, string ink, ImmutableArray<WorksPasteNotice> notices)
    {
        Snapshot = snapshot;
        Sheet = sheet;
        Destination = destination;
        Shape = shape;
        _drawings = drawings;
        _accent = accent;
        _ink = ink;
        Notices = notices;
    }

    internal DocumentSnapshot Snapshot { get; }
    internal Worksheet Sheet { get; }
    public Guid DocumentId => Snapshot.Document.Id;
    public long Revision => Snapshot.Revision;
    public Guid SheetId => Sheet.Id;
    public CellAddress Destination { get; }
    public TextFigureNode Shape { get; }
    public ImmutableArray<Guid> DrawingIds => _drawings.Select(item => item.Drawing.Id).ToImmutableArray();
    public ImmutableArray<WorksPasteNotice> Notices { get; }
    public bool RequiresConfirmation => !Notices.IsEmpty;

    internal EditBatch ToEdit(WorksPasteFormatting formatting, bool acceptChanges)
    {
        if (RequiresConfirmation && !acceptChanges)
            throw new InvalidOperationException("请确认粘贴预览中的图形转换。");
        return new([.. _drawings.Select(item =>
        {
            var shape = WorksClipboard.FormatPastedShape(item.Source, formatting, _accent, _ink);
            return new SetWorksheetDrawing(SheetId, item.Drawing.Id, item.Drawing with
            {
                Fill = Color(shape.Fill),
                Stroke = Color(shape.Stroke),
                TextColor = Color(shape.TextColor)!.Value
            });
        })]);
    }

    private static uint? Color(string? rgb) => rgb is null ? null :
        0xFF000000U | uint.Parse(rgb.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
}

public static partial class ExcelSdk
{
    public static WorksShapeClipboard CopyShape(WorksSession session, Guid sheetId, Guid drawingId, long? revision = null) =>
        CopyShape(ReadCalculation(session, revision), sheetId, drawingId);

    internal static WorksShapeClipboard CopyShape(WorkbookCalculation calculation, Guid sheetId, Guid drawingId)
    {
        var sheet = SheetForOutline(calculation.SourceWorkbook, sheetId);
        var drawing = sheet.Drawings.FirstOrDefault(item => item.Id == drawingId)
            ?? throw new ArgumentException("找不到所选工作表图形。", nameof(drawingId));
        var kind = drawing.Kind switch
        {
            WorksheetDrawingKind.Rectangle => TextFigureKind.Rectangle,
            WorksheetDrawingKind.Ellipse => TextFigureKind.Ellipse,
            WorksheetDrawingKind.TextBox => TextFigureKind.TextBox,
            WorksheetDrawingKind.Line => TextFigureKind.Connector,
            _ => throw new InvalidOperationException("请使用复制图片命令。")
        };
        var layout = new WorksheetGridLayout(sheet, calculation.GetRowVisibility(sheetId), calculation.GetColumnVisibility(sheetId));
        var bounds = layout.ChartBounds(drawing.Anchor);
        var notices = ImmutableArray.CreateBuilder<WorksPasteNotice>();
        if (drawing.Hyperlink is not null)
            notices.Add(new("SHAPE-LINK", "请在目标图形重新添加源超链接。"));
        if (HasOpacity(drawing.Fill) || HasOpacity(drawing.Stroke) || HasOpacity(drawing.TextColor))
            notices.Add(new("SHAPE-OPACITY", "图形颜色会转换为通用纯色。"));
        if (kind == TextFigureKind.Connector && (drawing.Stroke is null || drawing.StrokeWidth == 0))
            notices.Add(new("SHAPE-STROKE", "无线宽或无描边的线条将采用可见的默认描边。"));
        const double points = WorksheetGridLayout.PointsPerPixel;
        var shape = new TextFigureNode(drawing.Id, kind, new(0, 0, Math.Max(.01, bounds.Width * points), Math.Max(.01, bounds.Height * points)),
            drawing.Name, drawing.Rotation, drawing.FlipHorizontal, drawing.FlipVertical,
            Fill: kind == TextFigureKind.Connector ? null : Rgb(drawing.Fill),
            Stroke: (drawing.StrokeWidth > 0 ? Rgb(drawing.Stroke) : null) ?? (kind == TextFigureKind.Connector ? Rgb(drawing.TextColor) : null),
            StrokeWidth: drawing.StrokeWidth > 0 ? drawing.StrokeWidth * points : .75, Text: drawing.Text,
            TextColor: Rgb(drawing.TextColor)!, TextSize: drawing.FontSize * points)
        {
            AlternateText = drawing.AlternateText
        };
        return WorksClipboard.ShapeSnapshot(shape, notices.ToImmutable());

        static bool HasOpacity(uint? argb) => argb is { } value && (value >> 24) != 255;
        static string? Rgb(uint? argb) => argb is { } value ? $"#{value & 0xFFFFFFU:X6}" : null;
    }

    public static WorksheetShapePastePreview PreviewPasteShape(WorksSession session, Guid sheetId, CellAddress destination,
        WorksShapeClipboard source, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewPasteShape(session.GetSnapshot(revision), sheetId, destination, source);
    }

    public static EditResult PasteShape(WorksSession session, WorksheetShapePastePreview preview,
        WorksPasteFormatting formatting, bool acceptChanges = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, Guid.NewGuid(), "excel.clipboard",
            [preview.ToEdit(formatting, acceptChanges)]));
    }

    internal static WorksheetShapePastePreview PreviewPasteShape(DocumentSnapshot snapshot, Guid sheetId, CellAddress destination,
        WorksShapeClipboard source)
    {
        WorksClipboard.Validate(source);
        if (!destination.IsValid) throw new ArgumentOutOfRangeException(nameof(destination));
        var workbook = WorksheetManagement.Workbook(snapshot.Document);
        var sheet = SheetForOutline(workbook, sheetId);
        if (!sheet.IsVisible || sheet.IsChartSheet) throw new InvalidOperationException("请选择可见的数据工作表。");
        if (sheet.Protection is not null) throw new SpreadsheetProtectionException("请先取消目标工作表保护。", sheetId);
        var calculation = new WorkbookCalculation(workbook);
        var visible = ProjectVisibleSelection(calculation, sheetId, new(destination, destination));
        if (visible.Rows.IsEmpty || visible.Columns.IsEmpty)
            throw new InvalidOperationException("请选择可见的单元格作为图形锚点。");

        var fitted = WorksClipboard.FitShape(source.Root, 540, 360);
        var root = WorksClipboard.NewShapeIdentities(fitted);
        var leaves = TextFigureGeometry.Flatten(root).Select(ProjectShape).ToArray();
        var notices = source.Notices.ToBuilder();
        if (fitted != source.Root) notices.Add(new("SHAPE-FIT", "图形已按工作表可用区域等比缩放。"));
        if (root.Kind == TextFigureKind.Group) notices.Add(new("SHAPE-GROUP", "组合将拆为可分别编辑的工作表图形。"));
        if (leaves.Any(node => node.Kind == TextFigureKind.WordArt || node.Text.Length != 0 &&
                (node.TextAlignment is not (ParagraphAlignment.Left or ParagraphAlignment.Start) ||
                 node.TextSize / WorksheetGridLayout.PointsPerPixel is < 4 or > 192)))
            notices.Add(new("SHAPE-TEXT", "艺术字、文字对齐或字号会按工作表图形支持的样式调整。"));
        if (leaves.Any(node => node.Stroke is not null && node.StrokeWidth / WorksheetGridLayout.PointsPerPixel > 96))
            notices.Add(new("SHAPE-STROKE", "过宽描边将缩至工作表图形支持的最大线宽。"));
        if (sheet.Drawings.Length + sheet.DrawingPassthrough.Length + leaves.Length > WorksheetDrawings.MaximumObjectsPerSheet ||
            workbook.Sheets.Sum(item => item.Drawings.Length + item.DrawingPassthrough.Length) + leaves.Length > WorksheetDrawings.MaximumObjects)
            throw new InvalidDataException("粘贴后的绘图数量超出工作簿预算。");
        var layout = new WorksheetGridLayout(sheet, calculation.GetRowVisibility(sheetId), calculation.GetColumnVisibility(sheetId));
        double left = leaves.Min(node => node.Frame.X);
        double top = leaves.Min(node => node.Frame.Y);
        double column = layout.ColumnPosition(destination.Column), row = layout.RowPosition(destination.Row);
        int order = sheet.Drawings.Select(item => item.DrawingOrder).Concat(sheet.DrawingPassthrough.Select(item => item.DrawingOrder))
            .Concat(sheet.Charts.Select(item => item.DrawingOrder)).DefaultIfEmpty(-1).Max();
        if (order > 1_000_000 - leaves.Length) throw new InvalidDataException("绘图层级超出工作表预算。");
        var drawings = leaves.Select(node =>
        {
            var frame = node.Frame;
            var marker = layout.MarkerAt(column + Pixels(frame.X - left), row + Pixels(frame.Y - top));
            var anchor = new WorksheetChartAnchor(marker, Width: Math.Max(1, WorksheetGridLayout.Emus(Pixels(frame.Width))),
                Height: Math.Max(1, WorksheetGridLayout.Emus(Pixels(frame.Height))), Behavior: WorksheetChartAnchorBehavior.MoveOnly);
            var kind = node.Kind switch
            {
                TextFigureKind.Rectangle => WorksheetDrawingKind.Rectangle,
                TextFigureKind.Ellipse => WorksheetDrawingKind.Ellipse,
                TextFigureKind.Connector => WorksheetDrawingKind.Line,
                _ => WorksheetDrawingKind.TextBox
            };
            var drawing = new WorksheetDrawing(node.Id, string.IsNullOrWhiteSpace(node.Name) ? "图形" : node.Name, kind, anchor)
            {
                Text = node.Text,
                AlternateText = node.AlternateText,
                FontSize = Math.Clamp(Pixels(node.TextSize), 4, 192),
                StrokeWidth = Math.Min(Pixels(node.StrokeWidth), 96),
                Rotation = node.Rotation, FlipHorizontal = node.FlipX, FlipVertical = node.FlipY,
                DrawingOrder = ++order
            };
            if (!WorksheetDrawings.Valid(drawing)) throw new InvalidDataException("图形超出工作表的坐标或尺寸范围。");
            return (node, drawing);
        }).ToImmutableArray();
        var palette = workbook.CellPalette ?? WorkbookCellPalette.Default;
        return new(snapshot, sheet, destination, root, drawings,
            palette.Resolve(new(WorksheetColorSource.Theme, Index: 4)), palette.Resolve(new(WorksheetColorSource.Theme, Index: 1)),
            notices.ToImmutable());

        static double Pixels(double points) => points / WorksheetGridLayout.PointsPerPixel;
    }

    private static TextFigureNode ProjectShape(TextFigureGeometry.Leaf leaf)
    {
        var node = leaf.Node;
        var world = leaf.Transform;
        var xAxis = new Vector2(world.M11, world.M12);
        var yAxis = new Vector2(world.M21, world.M22);
        double xScale = xAxis.Length(), yScale = yAxis.Length();
        if (Math.Abs(Vector2.Dot(xAxis, yAxis)) > xScale * yScale * .0001 ||
            (node.Text.Length != 0 || node.Stroke is not null) && Math.Abs(xScale - yScale) > Math.Max(xScale, yScale) * .0001)
            throw new InvalidOperationException("组合中的斜切或非等比文字变换需要保留在 Word 或 PowerPoint 中。");
        var frame = new LogicalBounds(0, 0, node.Frame.Width * xScale, node.Frame.Height * yScale);
        var projected = node with
        {
            Frame = frame, Rotation = Math.Atan2(xAxis.Y, xAxis.X) * 180 / Math.PI,
            FlipX = false, FlipY = world.GetDeterminant() < 0,
            StrokeWidth = node.StrokeWidth * xScale, TextSize = node.TextSize * xScale
        };
        var origin = TextFigureGeometry.NodeTransform(projected, Matrix3x2.Identity);
        return projected with { Frame = frame with { X = world.M31 - origin.M31, Y = world.M32 - origin.M32 } };
    }
}
