using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;
using Microsoft.Win32;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private sealed partial class FigureTools
    {
        private CancellationTokenSource? _chartWorkbookRead;
        private WorksCommand ReadChartWorkbook { get; }
        private WorksCommand EmbedChartWorkbook { get; }
        private WorksCommand StopChartWorkbook { get; }

        private bool CanEditChart => _chartOpen && _chartWorkbookRead is null && Selected?.Figure.Root.Chart is not null &&
            (CanEdit || _owner.IsPageViewOpen && !_owner._showingMergePreview && _owner.Session is { IsReadOnly: false });

        internal void CancelChartWorkbookRead() => _chartWorkbookRead?.Cancel();

        private async Task ReadChartWorkbookAsync(ChartWorkbookRangeRequest? range)
        {
            if (!CanEditChart || !_owner.TryCommitPendingInput() || _owner.Session is not { } engine ||
                _owner._chartData is not { } pane || Selected?.Figure.Root.Id is not { } figureId ||
                Window.GetWindow(_owner) is not { } window)
                return;

            var snapshot = engine.Snapshot;
            var binding = _owner.CaptureSessionBinding();
            var picker = new OpenFileDialog
            {
                Title = range is null ? "选择要读取的 Excel 工作簿" : "选择要链接的 Excel 工作簿",
                Filter = ChartWorkbookSourceCard.WorkbookFilter
            };
            if (picker.ShowDialog(window) != true || !IsCurrentChart() || engine.Snapshot.Revision != snapshot.Revision) return;

            using var read = CancellationTokenSource.CreateLinkedTokenSource(_owner.SessionLifetime);
            _chartWorkbookRead = read;
            pane.Message = "";
            UpdateChartPane();
            try
            {
                await using var session = new WorksSession(engine, ownsSession: false);
                if (range is { } source)
                    await WordSdk.LinkChartWorkbookAsync(session, figureId, picker.FileName, source.Worksheet, source.Range,
                        snapshot.Revision, read.Token);
                else
                    await WordSdk.RefreshChartWorkbookAsync(session, figureId, picker.FileName, snapshot.Revision, read.Token);
                if (IsCurrentChart())
                {
                    Refresh(engine.Snapshot);
                    pane.Message = range is null ? "已刷新图表缓存。" : "已链接工作簿。";
                }
            }
            catch (OperationCanceledException)
            {
                if (IsCurrentChart()) pane.Message = "已停止读取。图表继续显示已有数据。";
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (IsCurrentChart())
                    pane.Message = error is IOException && error is not InvalidDataException
                        ? "无法打开工作簿。可选择其他文件刷新，图表继续显示已有数据。"
                        : error.Message;
            }
            finally
            {
                _chartWorkbookRead = null;
                UpdateChartPane();
            }

            bool IsCurrentChart() => _chartOpen && ReferenceEquals(_owner._chartData, pane) &&
                Selected?.Figure.Root.Id == figureId && _owner.IsCurrentSessionBinding(binding);
        }

        private void EmbedChartWorkbookCache()
        {
            if (!CanEditChart || _owner._chartData is not { } pane ||
                Selected?.Figure.Root is not { Chart: { WorkbookLink: not null } chart } figure) return;

            Execute(new SetTextChart(figure.Id, chart with { WorkbookLink = null }), figure.Id);
            pane.Message = Status.Length == 0 ? "已将缓存转为内嵌数据。可以撤销以恢复链接。" : Status;
        }
    }
}
