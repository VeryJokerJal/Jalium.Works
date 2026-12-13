using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Microsoft.Win32;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed partial class ChartTools
    {
        private CancellationTokenSource? _workbookRead;

        public SlideChart? CurrentChart => _source;
        public Guid? ChartId => _shape;
        public bool IsReadingWorkbook => _workbookRead is not null;
        public bool HasWorkbookLink => _source?.WorkbookLink is not null;
        public bool CanEditData => CanEdit && !HasWorkbookLink;
        public bool DataReadOnly => !CanEditData;
        public Visibility DataEditVisibility => UiState.Visible(!HasWorkbookLink);
        public WorksCommand ReadWorkbook { get; }
        public WorksCommand EmbedWorkbook { get; }
        public WorksCommand CancelWorkbookRead { get; }

        private void RefreshWorkbookFields()
        {
            Notify(nameof(CurrentChart));
            Notify(nameof(ChartId));
            Notify(nameof(DataReadOnly));
            Notify(nameof(DataEditVisibility));
        }

        private void RequeryWorkbookActions()
        {
            ReadWorkbook.Requery();
            EmbedWorkbook.Requery();
            CancelWorkbookRead.Requery();
        }

        private async Task ChooseWorkbookAsync(ChartWorkbookRangeRequest? range)
        {
            if (!CanEdit || !_owner.TryCommitPendingInput() || _owner.Session is not { } session ||
                _owner.CurrentSlide is not { } slide || _shape is not { } shape || Window.GetWindow(_owner) is not { } window)
                return;
            long revision = session.Snapshot.Revision;
            object? binding = _owner.CaptureSessionBinding();
            var picker = new OpenFileDialog
            {
                Title = range is null ? "选择要读取的 Excel 工作簿" : "选择要链接的 Excel 工作簿",
                Filter = ChartWorkbookSourceCard.WorkbookFilter
            };
            if (picker.ShowDialog(window) != true || !IsCurrentChart() || session.Snapshot.Revision != revision) return;

            using var read = CancellationTokenSource.CreateLinkedTokenSource(_owner.SessionLifetime);
            _workbookRead = read;
            Message = "";
            NotifyWorkbookRead();
            try
            {
                await using var document = new WorksSession(session, ownsSession: false);
                if (range is { } requested)
                    await PowerPointSdk.LinkChartWorkbookAsync(document, slide.Id, shape, picker.FileName,
                        requested.Worksheet, requested.Range, revision, read.Token);
                else
                    await PowerPointSdk.RefreshChartWorkbookAsync(document, slide.Id, shape, picker.FileName, revision, read.Token);

                if (IsCurrentChart()) Message = range is null ? "已刷新图表缓存。" : "已链接工作簿。";
            }
            catch (OperationCanceledException)
            {
                if (IsCurrentChart()) Message = "已停止读取工作簿。已保留当前图表。";
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (IsCurrentChart())
                    Message = error is IOException && error is not InvalidDataException
                        ? "无法打开工作簿。请选择可读取的文件，图表仍使用已有数据。"
                        : error.Message;
            }
            finally
            {
                _workbookRead = null;
                NotifyWorkbookRead();
            }

            bool IsCurrentChart() => IsOpen && _shape == shape && _owner.CurrentSlide?.Id == slide.Id &&
                _owner.IsCurrentSessionBinding(binding);
        }

        private void NotifyWorkbookRead()
        {
            Notify(nameof(IsReadingWorkbook));
            Notify(nameof(CanEdit));
            Notify(nameof(IsReadOnly));
            Notify(nameof(DataReadOnly));
            RebuildRows();
            Requery();
        }

        private void EmbedWorkbookCache()
        {
            if (CanEdit && _source is { WorkbookLink: not null } chart && _owner.CurrentSlide is { } slide &&
                _owner.SelectedObject is { Chart: { } selected } item && item.Id == _shape && ReferenceEquals(chart, selected) &&
                _owner.Execute(new SetSlideChart(slide.Id, item.Id, chart with { WorkbookLink = null })))
            {
                Message = "已嵌入缓存数据。可以撤销以恢复工作簿链接。";
            }
        }
    }
}
