using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private bool _reviewingClipboard;

    private async void PasteChartRequested(object? sender, EventArgs e) => await PasteChartAsync(quiet: true);

    private async Task PasteChartAsync(bool quiet = false)
    {
        if (_reviewingClipboard || Session is not { IsReadOnly: false } session || CurrentSlide is not { } slide) return;
        try
        {
            if (WorksClipboardHost.ReadChart() is not { } source)
            {
                if (!quiet) SetStatus("请先从工作表复制图表。");
                return;
            }
            if (!TryCommitInput()) return;
            var preview = PowerPointSdk.PreviewPasteChart(session.Snapshot, slide.Id, source);
            var chart = preview.Chart;
            string name = string.IsNullOrWhiteSpace(chart.Title) ? "图表" : $"「{chart.Title}」";
            _reviewingClipboard = true;
            var formatting = await WorksClipboardHost.ConfirmAsync("粘贴可编辑图表",
                $"将 {name} 添加到当前幻灯片。包含 {chart.Series.Length} 个系列和 {chart.Categories.Length} 个类别。", preview.Notices);
            if (formatting is not { } choice) return;
            if (!ReferenceEquals(Session, session) || CurrentSlide?.Id != preview.SlideId)
                throw new InvalidOperationException("目标幻灯片已更改。请重新选择粘贴位置。");

            Guid? previous = _picked;
            _picked = preview.ObjectId;
            try
            {
                session.Execute(EditCommand.Create(preview.Snapshot, preview.ToEdit(choice, acceptChanges: true), "Desktop"));
            }
            catch
            {
                _picked = previous;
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
