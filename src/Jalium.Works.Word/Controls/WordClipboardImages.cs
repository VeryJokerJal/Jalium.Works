using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private bool _pastingImages, _reviewingRichClipboard;
    private bool CanPasteBody => CanEdit && !_pastingImages && !_reviewingRichClipboard;

    private bool TryPasteClipboardContent()
    {
        if (!CanEdit) return false;
        if (!CanPasteBody) return true;
        try
        {
            if (Clipboard.GetDataObject() is not { } data) return false;
            if (WorksClipboardHost.ReadChart(data) is { } chart)
                _ = PasteChartAsync(chart);
            else if (WorksClipboardHost.ReadShape(data) is { } shape)
                _ = PasteShapeAsync(shape);
            else if (WorksClipboardHost.ReadRichText(data, nativeClipboard: true) is { } rich)
                _ = PasteRichClipboardAsync(rich);
            else if (WorksClipboardHost.ReadImages(data, preferPlainText: true) is { } images)
                _ = PasteImagesAsync(images);
            else return false;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { PictureTransferError(error); }
        return true;
    }

    private void PictureDragOver(object sender, DragEventArgs e)
    {
        if (!CanPasteBody) return;
        if (WorksClipboardHost.RichDropAvailable(e)) WorksClipboardHost.AcceptPasteDrop(e, "粘贴富文本");
        else if (WorksClipboardHost.ImageDropAvailable(e)) WorksClipboardHost.AcceptPasteDrop(e, "插入图片");
    }

    private async void PictureDrop(object sender, DragEventArgs e)
    {
        if (!CanPasteBody || _editor is not { } editor) return;
        bool rich = WorksClipboardHost.RichDropAvailable(e);
        if (!rich && !WorksClipboardHost.ImageDropAvailable(e)) return;
        WorksClipboardHost.AcceptPasteDrop(e, rich ? "粘贴富文本" : "插入图片");
        try
        {
            var point = WorksClipboardHost.DropPoint(e, editor);
            if (rich && WorksClipboardHost.ReadRichText(e.Data) is { } content)
                await PasteRichClipboardAsync(content, point);
            else if (WorksClipboardHost.ReadImages(e.Data) is { } input)
                await PasteImagesAsync(input, point);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { PictureTransferError(error); }
    }

    private async Task PasteImagesAsync(WorksImageInput input, Point? drop = null)
    {
        if (!CanPasteBody || Session is not { } session || _editor is not { } editor) return;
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

    private async Task PasteRichClipboardAsync(WorksRichClipboard source, Point? drop = null)
    {
        if (!CanPasteBody || Session is not { } session || _editor is not { } editor) return;
        _reviewingRichClipboard = true;
        try
        {
            CommitPendingInput();
            var snapshot = session.Snapshot;
            if (snapshot.Document is not TextDocument document) return;
            var range = drop is { } point
                ? DropTextPosition(editor, document, point) is { } cursor ? (cursor, cursor) : ((TextRangePoint, TextRangePoint)?)null
                : RichPasteSelection(editor, document);
            if (range is not { } selection)
                throw new InvalidOperationException("请选择正文粘贴位置。");
            var preview = WordSdk.PreviewPasteRich(snapshot, selection.Item1, selection.Item2, source);
            string summary = WorksClipboardHost.RichSummary(source);
            if (preview.ReplacesSelection) summary += " 将替换当前选区。";
            var choice = await WorksClipboardHost.ConfirmAsync("粘贴到正文", summary, preview.Notices);
            if (choice is null) return;
            if (!ReferenceEquals(Session, session) || !ReferenceEquals(_editor, editor) || !CanEdit ||
                drop is null && RichPasteSelection(editor, document) != range)
                throw new InvalidOperationException("正文粘贴位置已更改。请选择位置后重试。");
            var (edit, caret) = preview.Prepare(choice.Value, acceptChanges: true, CurrentRevisionAuthor);
            if (session.Execute(EditCommand.Create(snapshot, edit, "Desktop")).Changed)
            {
                NavigateTo(caret.ParagraphId, caret.Offset, 0);
                SetStatus("已将富文本粘贴到正文");
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { PictureTransferError(error); }
        finally { _reviewingRichClipboard = false; }
    }

    private (TextRangePoint Start, TextRangePoint End)? RichPasteSelection(RichTextBox editor, TextDocument document)
    {
        var start = editor.Selection.Start;
        var end = editor.Selection.End;
        if (start.Paragraph is null && editor.Selection.IsEmpty)
            start = end = editor.CaretPosition ?? start;
        if (start.Paragraph is null && editor.Selection.IsEmpty && start.DocumentOffset == 0 &&
            editor.Document.Blocks.OfType<Paragraph>().FirstOrDefault() is { } paragraph)
            start = end = paragraph.ContentStart;
        // Undoing the last insertion may leave a flow boundary instead of a paragraph pointer.
        if (editor.Selection.IsEmpty && document.Paragraphs is [{ Text.Length: 0 } empty] &&
            editor.Document.Blocks.OfType<Paragraph>().FirstOrDefault() is { } only &&
            _paragraphMap.TryGetValue(only, out var mapped) && mapped.Id == empty.Id)
        {
            var caret = new TextRangePoint(empty.Id, 0);
            return (caret, caret);
        }
        return BodyTextPosition(document, start) is { } from && BodyTextPosition(document, end) is { } to ? (from, to) : null;
    }

    private TextRangePoint? DropTextPosition(RichTextBox editor, TextDocument document, Point point) =>
        BodyTextPosition(document, editor.GetPositionFromPoint(point, true));

    private TextRangePoint? BodyTextPosition(TextDocument document, TextPointer? pointer)
    {
        if (pointer?.Paragraph is not { } paragraph || !_paragraphMap.TryGetValue(paragraph, out var identity) ||
            document.Paragraphs.FirstOrDefault(item => item.Id == identity.Id) is not { } model) return null;
        int offset = TextOffset(model.Runs, Math.Max(0, paragraph.ContentStart.GetOffsetToPosition(pointer) - ListPrefixLength(paragraph)));
        return offset < 0 ? null : new(model.Id, offset);
    }

    private void CopyPicture(TextPicture picture)
    {
        if (Session?.Snapshot.Document is not TextDocument document) return;
        try
        {
            var asset = document.Assets.GetValueOrDefault(picture.AssetId);
            if (asset is null && picture.Svg is { } svg) asset = DocumentOutput.CreateSvgPreview(svg.Drawing);
            if (asset is null)
            {
                SetStatus("图片当前没有可复制的预览。");
                return;
            }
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
