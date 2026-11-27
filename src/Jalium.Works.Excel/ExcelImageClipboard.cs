using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Inserts editable worksheet pictures anchored at a cell in one undoable change.</summary>
    public static EditResult PasteImages(WorksSession session, Guid sheetId, CellAddress anchor,
        ImmutableArray<WorksClipboardImage> images, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not WorkbookDocument book) throw new ArgumentException("粘贴目标需要是工作簿。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.images",
            [ImagePasteEdit(book, sheetId, anchor, images)]));
    }

    internal static EditBatch ImagePasteEdit(WorkbookDocument book, Guid sheetId, CellAddress anchor,
        ImmutableArray<WorksClipboardImage> images)
    {
        WorksClipboard.ValidateImages(images);
        var sheet = SheetForOutline(book, sheetId);
        if (sheet.Protection is not null) throw new InvalidOperationException("受保护的工作表不能插入图片。");
        if (!anchor.IsValid) throw new ArgumentOutOfRangeException(nameof(anchor));
        if (sheet.Drawings.Length + sheet.DrawingPassthrough.Length + images.Length > 64)
            throw new InvalidDataException("粘贴后的绘图数量超出工作表预算。");
        var visible = ProjectVisibleSelection(new WorkbookCalculation(book), sheetId, new(anchor, anchor));
        if (visible.Rows.IsEmpty || visible.Columns.IsEmpty) throw new InvalidOperationException("请选择可见单元格作为图片锚点。");
        int order = sheet.Drawings.Select(item => item.DrawingOrder).Concat(sheet.Charts.Select(item => item.DrawingOrder))
            .Concat(sheet.DrawingPassthrough.Select(item => item.DrawingOrder)).DefaultIfEmpty(0).Max();
        if (order > 1_000_000 - images.Length) throw new InvalidDataException("绘图层级超出工作表预算。");
        var edits = ImmutableArray.CreateBuilder<DocumentEdit>(images.Length);
        for (int index = 0; index < images.Length; index++)
        {
            var source = images[index];
            var size = WorksClipboard.FitImage(source, 1, 260, 150);
            double inset = 12 * index;
            var point = new WorksheetChartMarker(anchor, Emu(inset + (size.RotatedWidth - size.Width) / 2),
                Emu(inset + (size.RotatedHeight - size.Height) / 2));
            var placement = new WorksheetChartAnchor(point, Width: Math.Max(1, Emu(size.Width)), Height: Math.Max(1, Emu(size.Height)),
                Behavior: WorksheetChartAnchorBehavior.MoveOnly);
            var drawing = new WorksheetDrawing(Guid.NewGuid(), $"图片 {sheet.Drawings.Length + index + 1}", WorksheetDrawingKind.Picture, placement)
            {
                Picture = source.Asset, Crop = source.Crop, Rotation = source.Rotation,
                AlternateText = source.AlternateText, DrawingOrder = ++order
            };
            edits.Add(new SetWorksheetDrawing(sheetId, drawing.Id, drawing));
        }
        return new(edits.MoveToImmutable());

        static long Emu(double pixels) => (long)Math.Round(Math.Max(0, pixels) * WorksheetGridLayout.EmusPerPixel);
    }
}
