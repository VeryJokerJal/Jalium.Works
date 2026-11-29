using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private bool _pastingImages;
    private bool CanPasteCells => !_pastingImages && !_reviewingClipboard && CanEdit && ActiveSheet is not null;
    private bool CanPastePictures => !HasSheetGroup && CanPasteCells && ActiveSheet is { Protection: null };

    private void PictureDragOver(object sender, DragEventArgs e)
    {
        if (HasSheetGroup || !CanPasteCells || sender is not CellGrid grid || grid.CellAtDrop(e) is null) return;
        if (WorksClipboardHost.RichDropAvailable(e)) WorksClipboardHost.AcceptPasteDrop(e, "粘贴富文本");
        else if (CanPastePictures && WorksClipboardHost.ImageDropAvailable(e)) WorksClipboardHost.AcceptPasteDrop(e, "插入图片");
    }

    private async void PictureDrop(object sender, DragEventArgs e)
    {
        if (HasSheetGroup || !CanPasteCells || sender is not CellGrid grid || grid.CellAtDrop(e) is not { } address ||
            Session is not { } session) return;
        bool rich = WorksClipboardHost.RichDropAvailable(e);
        if (!rich && !(CanPastePictures && WorksClipboardHost.ImageDropAvailable(e))) return;
        if (!ActivatePane(grid)) return;
        WorksClipboardHost.AcceptPasteDrop(e, rich ? "粘贴富文本" : "插入图片");
        try
        {
            if (rich && WorksClipboardHost.ReadRichHtml(e.Data) is { } source)
            {
                CommitPendingInput();
                if (ActiveSheet is not { } sheet) return;
                var preview = ExcelSdk.PreviewPasteRich(session.Snapshot, sheet.Id, address, source);
                await ReviewWorksheetPasteAsync(preview, session, grid, "粘贴到工作表", drop: true);
            }
            else if (CanPastePictures && WorksClipboardHost.ReadImages(e.Data) is { } input)
                await PasteImagesAsync(input, address, drop: true);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
    }

    private async Task PasteImagesAsync(WorksImageInput input, CellAddress anchor, bool drop = false)
    {
        if (!CanPastePictures || Session is not { } session || ActiveSheet is not { } sheet || _grid is not { } grid) return;
        _pastingImages = true;
        try
        {
            CommitPendingInput();
            var snapshot = session.Snapshot;
            if (snapshot.Document is not WorkbookDocument book || ActiveSheet?.Id != sheet.Id) return;
            var images = await input.ReadAsync();
            if (!RequireSingleWorksheet()) return;
            if (!ReferenceEquals(Session, session) || !ReferenceEquals(_grid, grid) || ActiveSheet?.Id != sheet.Id || !drop && grid.Anchor != anchor)
                throw new InvalidOperationException("图片的工作表锚点已更改。请选择位置后重试。");
            var edit = ExcelSdk.ImagePasteEdit(book, sheet.Id, anchor, images);
            var result = session.Execute(EditCommand.Create(snapshot, edit, "Desktop"));
            if (result.Changed)
                SetStatus($"已插入 {images.Length} 张工作表图片 · {anchor}");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
        finally { _pastingImages = false; }
    }

    private void ImagePasteError(Exception error)
    {
        SetStatus(error.Message);
        Report?.Invoke(error.Message);
    }
}
