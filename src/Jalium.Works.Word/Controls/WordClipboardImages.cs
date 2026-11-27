using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private bool _pastingImages;

    private bool TryPasteClipboardImage()
    {
        if (!CanEdit) return false;
        if (_pastingImages) return true;
        try
        {
            if (WorksClipboardHost.ReadClipboardImages() is not { } input) return false;
            _ = PasteImagesAsync(input);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { PictureTransferError(error); }
        return true;
    }

    private void PictureDragOver(object sender, DragEventArgs e)
    {
        if (CanEdit && !_pastingImages && WorksClipboardHost.ImageDropAvailable(e))
            WorksClipboardHost.AcceptImageDrop(e);
    }

    private async void PictureDrop(object sender, DragEventArgs e)
    {
        if (!CanEdit || _pastingImages || _editor is not { } editor || !WorksClipboardHost.ImageDropAvailable(e)) return;
        WorksClipboardHost.AcceptImageDrop(e);
        try
        {
            if (WorksClipboardHost.ReadImages(e.Data) is { } input)
                await PasteImagesAsync(input, WorksClipboardHost.DropPoint(e, editor));
        }
        catch (Exception error) when (error is not OutOfMemoryException) { PictureTransferError(error); }
    }

    private async Task PasteImagesAsync(WorksImageInput input, Point? drop = null)
    {
        if (_pastingImages || !CanEdit || Session is not { } session || _editor is not { } editor) return;
        _pastingImages = true;
        try
        {
            CommitPendingInput();
            var snapshot = session.Snapshot;
            if (snapshot.Document is not TextDocument document) return;
            TextRangePoint? target = drop is { } point ? DropTextPosition(editor, document, point) :
                ReadNavigationRange(document) is { } selection ? new(selection.ParagraphId, selection.Start) : null;
            if (target is null)
                throw new InvalidOperationException("请在正文的同一段落内选择图片插入位置。");
            var images = await input.ReadAsync();
            if (!ReferenceEquals(Session, session) || !ReferenceEquals(_editor, editor) || !CanEdit ||
                drop is null && (ReadNavigationRange(document) is not { } current || current.ParagraphId != target.ParagraphId ||
                    current.Start != target.Offset))
                throw new InvalidOperationException("正文插入位置已更改。请选择位置后重试。");
            var batch = WordSdk.ImagePasteEdit(document, target, images);
            var applied = session.Execute(EditCommand.Create(snapshot, batch, "Desktop"));
            if (applied.Changed) SetStatus($"已插入 {images.Length} 张正文图片");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { PictureTransferError(error); }
        finally { _pastingImages = false; }
    }

    private TextRangePoint? DropTextPosition(RichTextBox editor, TextDocument document, Point point)
    {
        var pointer = editor.GetPositionFromPoint(point, true);
        if (pointer?.Paragraph is not { } paragraph || !_paragraphMap.TryGetValue(paragraph, out var identity) ||
            document.Paragraphs.FirstOrDefault(item => item.Id == identity.Id) is not { } model) return null;
        int offset = TextOffset(model.Runs, Math.Max(0, paragraph.ContentStart.GetOffsetToPosition(pointer) - ListPrefixLength(paragraph)));
        return offset < 0 ? null : new(model.Id, offset);
    }

    private void CopyPicture(TextPicture picture)
    {
        if (Session?.Snapshot.Document is not TextDocument document || !document.Assets.TryGetValue(picture.AssetId, out var asset)) return;
        try
        {
            WorksClipboardHost.CopyImage(new(asset, picture.AlternateText, picture.Crop, picture.Rotation % 360));
            SetStatus("已复制正文图片");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { PictureTransferError(error); }
    }

    private void PictureTransferError(Exception error)
    {
        SetStatus(error.Message);
        Report?.Invoke(error.Message);
    }
}
