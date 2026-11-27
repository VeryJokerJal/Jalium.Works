using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private bool _pastingImages;

    private void PictureDragOver(object sender, DragEventArgs e)
    {
        if (CanPastePictures && _grid?.CellAtDrop(e) is not null && WorksClipboardHost.ImageDropAvailable(e))
            WorksClipboardHost.AcceptImageDrop(e);
    }

    private async void PictureDrop(object sender, DragEventArgs e)
    {
        if (!CanPastePictures || _grid?.CellAtDrop(e) is not { } address || !WorksClipboardHost.ImageDropAvailable(e)) return;
        WorksClipboardHost.AcceptImageDrop(e);
        try
        {
            if (WorksClipboardHost.ReadImages(e.Data) is { } input)
                await PasteImagesAsync(input, address, drop: true);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
    }

    private bool CanPastePictures => !_pastingImages && !_reviewingClipboard && CanEdit && ActiveSheet is { Protection: null };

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
