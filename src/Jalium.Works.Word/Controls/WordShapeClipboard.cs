using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    internal bool TryPasteFixedPageShape(WordPageView page)
    {
        if (!ReferenceEquals(_pageView, page) || Clipboard.GetDataObject() is not { } data ||
            WorksClipboardHost.ReadShape(data) is not { } shape) return false;
        _ = PasteShapeAsync(shape, page);
        return true;
    }

    private async Task PasteShapeAsync(WorksShapeClipboard source, WordPageView? page = null)
    {
        if (_pastingImages || _reviewingRichClipboard || Session is not { IsReadOnly: false } session ||
            page is null && !CanEdit || page is not null && !CanEditFixedPage(session.Snapshot)) return;
        _reviewingRichClipboard = true;
        try
        {
            if (!TryCommitPendingInput()) return;
            var snapshot = session.Snapshot;
            var binding = CaptureSessionBinding();
            if (snapshot.Document is not TextDocument document || Position(document) is not { } point)
                throw new InvalidOperationException("请在正文中选择图形位置。");
            var preview = WordSdk.PreviewPasteShape(snapshot, point.ParagraphId, source);
            var choice = await WorksClipboardHost.ConfirmAsync("粘贴图形", "图形将锚定到当前正文段落。",
                preview.Notices, shapePreview: preview.Shape);
            if (choice is null) return;
            if (!IsCurrentSessionBinding(binding) || !ReferenceEquals(session.Snapshot, snapshot) ||
                (page is null ? !CanEdit : !ReferenceEquals(_pageView, page) || !CanEditFixedPage(snapshot)) || Position(document) != point)
                throw new EditConflictException("图形的粘贴位置已更改，请重新选择正文段落。");
            if (session.Execute(EditCommand.Create(snapshot, preview.ToEdit(choice.Value, acceptChanges: true), "Desktop")).Changed)
            {
                _tools.Figures.Reveal(preview.Shape.Id);
                SetStatus("已粘贴可编辑图形。");
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { PictureTransferError(error); }
        finally { _reviewingRichClipboard = false; }

        TextRangePoint? Position(TextDocument document) => page is not null ? page.ChartPastePosition :
            _editor is { } editor ? RichPasteSelection(editor, document)?.Start : null;
    }

    private sealed partial class FigureTools
    {
        private void CopySelectedShape()
        {
            if (_document is not { } document || Selected?.Figure.Root is not { Chart: null } shape) return;
            try
            {
                WorksClipboardHost.CopyShape(WordSdk.CopyShape(document, shape.Id));
                Status = "已复制可编辑图形。";
            }
            catch (Exception error) when (error is not OutOfMemoryException) { _owner.PictureTransferError(error); }
        }
    }
}
