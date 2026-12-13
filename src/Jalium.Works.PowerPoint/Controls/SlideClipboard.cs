using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private bool _reviewingClipboard;
    private SlideObject? ChartForCopy => SelectedGroupMember?.Source is { Chart: not null } member ? member :
        SelectedObject is { Chart: not null } root ? root : null;

    private bool TryCopyChart()
    {
        if (Session?.Snapshot.Document is not PresentationDocument document || CurrentSlide is not { } slide ||
            ChartForCopy is not { } item) return false;
        try
        {
            WorksClipboardHost.CopyChart(PowerPointSdk.CopyChart(document, slide.Id, item.Id));
            SetStatus("已复制可编辑图表。");
        }
        catch (Exception error) when (error is not OutOfMemoryException) { ImagePasteError(error); }
        return true;
    }

    private async Task PasteChartAsync(IDataObject? data = null)
    {
        if (_reviewingClipboard || _pastingImages || Session is not { IsReadOnly: false } session || CurrentSlide is not { } slide) return;
        try
        {
            data ??= Clipboard.GetDataObject();
            if (data is null || WorksClipboardHost.ReadChart(data) is not { } source)
            {
                SetStatus("请先复制一张可编辑的图表。");
                return;
            }
            if (!TryCommitInput()) return;
            var preview = PowerPointSdk.PreviewPasteChart(session.Snapshot, slide.Id, source);
            var chart = preview.Chart;
            string name = string.IsNullOrWhiteSpace(chart.Title) ? "图表" : $"「{chart.Title}」";
            _reviewingClipboard = true;
            var formatting = await WorksClipboardHost.ConfirmAsync("粘贴可编辑图表",
                $"将 {name} 添加到当前幻灯片。包含 {chart.Series.Length} 个系列和 {chart.Categories.Length} 个类别。", preview.Notices, chart);
            if (formatting is not { } choice) return;
            if (!ReferenceEquals(Session, session) || CurrentSlide?.Id != preview.SlideId || !CanEdit)
                throw new InvalidOperationException("目标幻灯片已更改。请重新选择粘贴位置。");

            var previous = (_picked, _selection);
            _picked = preview.ObjectId;
            _selection = ImmutableHashSet.Create(preview.ObjectId);
            try
            {
                session.Execute(EditCommand.Create(preview.Snapshot, preview.ToEdit(choice, acceptChanges: true), "Desktop"));
            }
            catch
            {
                (_picked, _selection) = previous;
                throw;
            }
            if (SelectedObject?.Id == preview.ObjectId) OpenChartPane();
            SetStatus("已粘贴可编辑图表。");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetStatus(error.Message);
            Report?.Invoke(error.Message);
        }
        finally
        {
            _reviewingClipboard = false;
        }
    }
}
