using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    internal bool TryPasteFixedPageChart(WordPageView page)
    {
        if (!ReferenceEquals(_pageView, page) || Clipboard.GetDataObject() is not { } data ||
            WorksClipboardHost.ReadChart(data) is not { } chart) return false;
        _ = PasteChartAsync(chart, page);
        return true;
    }

    private void PasteChartFromClipboard()
    {
        try
        {
            if (Clipboard.GetDataObject() is { } data && WorksClipboardHost.ReadChart(data) is { } chart)
                _ = PasteChartAsync(chart);
            else SetStatus("请先复制一张可编辑的图表。");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { PictureTransferError(error); }
    }

    private async Task PasteChartAsync(WorksChartClipboard source, WordPageView? page = null)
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
                throw new InvalidOperationException("请在正文中选择图表位置。");

            var preview = WordSdk.PreviewPasteChart(snapshot, point.ParagraphId, source);
            var chart = preview.Chart;
            var formatting = await WorksClipboardHost.ConfirmAsync("粘贴可编辑图表",
                $"将图表锚定在当前正文段落。包含 {chart.Series.Length} 个系列和 {chart.Categories.Length} 个类别。", preview.Notices, chart);
            if (formatting is not { } choice) return;
            if (!IsCurrentSessionBinding(binding) || !ReferenceEquals(session.Snapshot, snapshot) ||
                (page is null ? !CanEdit : !ReferenceEquals(_pageView, page) || !CanEditFixedPage(snapshot)) || Position(document) != point)
                throw new EditConflictException("图表的粘贴位置已更改，请重新选择正文段落。");

            if (session.Execute(EditCommand.Create(snapshot, preview.ToEdit(choice, acceptChanges: true), "Desktop")).Changed)
            {
                _tools.Figures.Reveal(preview.FigureId);
                SetStatus("已粘贴可编辑图表");
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException) { PictureTransferError(error); }
        finally { _reviewingRichClipboard = false; }

        TextRangePoint? Position(TextDocument document) => page is not null ? page.ChartPastePosition :
            _editor is { } editor ? RichPasteSelection(editor, document)?.Start : null;
    }

    private sealed partial class FigureTools
    {
        private void CopySelectedChart()
        {
            if (_document is not { } document || Selected?.Figure.Root is not { Chart: not null } figure) return;
            try
            {
                WorksClipboardHost.CopyChart(WordSdk.CopyChart(document, figure.Id));
                Status = "已复制可编辑图表";
            }
            catch (Exception error) when (error is not OutOfMemoryException) { _owner.PictureTransferError(error); }
        }
    }
}
