using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private async Task ReviewShapePasteAsync(WorksheetShapePastePreview preview, DocumentSession session, CellGrid grid)
    {
        _reviewingClipboard = true;
        try
        {
            var choice = await WorksClipboardHost.ConfirmAsync("粘贴图形",
                $"将图形放在「{preview.Sheet.Name}」的 {preview.Destination}。", preview.Notices, shapePreview: preview.Shape);
            if (choice is null) return;
            if (!CanEdit || !ReferenceEquals(Session, session) || !ReferenceEquals(_grid, grid) ||
                ActiveSheet?.Id != preview.SheetId || grid.Anchor != preview.Destination)
                throw new EditConflictException("粘贴位置已更改。请选择目标单元格后重试。");
            if (session.Execute(EditCommand.Create(preview.Snapshot, preview.ToEdit(choice.Value, acceptChanges: true), "Desktop")).Changed)
            {
                _tools.Drawings.Select(preview.DrawingIds[0]);
                SetStatus($"已粘贴 {preview.DrawingIds.Length} 个可编辑图形。");
            }
        }
        finally { _reviewingClipboard = false; }
    }
}
