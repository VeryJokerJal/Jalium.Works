using System.Globalization;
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
        private bool _workbookRange;
        private string _workbookSheet = "", _workbookCells = "";
        private CancellationTokenSource? _workbookRead;

        public bool HasWorkbookLink => _source?.WorkbookLink is not null;
        public bool CanEditData => CanEdit && !HasWorkbookLink;
        public bool DataReadOnly => !CanEditData;
        public Visibility DataEditVisibility => UiState.Visible(!HasWorkbookLink);
        public Visibility WorkbookLinkVisibility => UiState.Visible(HasWorkbookLink);
        public Visibility WorkbookRangeVisibility => UiState.Visible(_workbookRange);
        public Visibility WorkbookReadVisibility => UiState.Visible(_workbookRead is not null);
        public Visibility WorkbookRefreshVisibility => UiState.Visible(_source?.WorkbookLink?.CanRefresh == true && !_workbookRange);
        public string WorkbookLinkAction => _workbookRange ? "取消选择范围" : HasWorkbookLink ? "更改引用范围" : "链接工作簿";
        public string WorkbookTarget => _source?.WorkbookLink?.Target ?? "";
        public string WorkbookName => Uri.UnescapeDataString(WorkbookTarget[(WorkbookTarget.LastIndexOf('/') + 1)..]);
        public string WorkbookCache => _source?.WorkbookLink?.RefreshedAt is { } refreshed
            ? $"缓存于 {refreshed.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}"
            : "文件内缓存 · 更新时间未知";

        public string WorkbookSheet { get => _workbookSheet; set => Set(ref _workbookSheet, value); }
        public string WorkbookCells { get => _workbookCells; set => Set(ref _workbookCells, value); }
        public WorksCommand ChooseWorkbookRange { get; }
        public WorksCommand LinkWorkbook { get; }
        public WorksCommand RefreshWorkbook { get; }
        public WorksCommand EmbedWorkbook { get; }
        public WorksCommand CancelWorkbookRead { get; }

        private void ToggleWorkbookRange()
        {
            if (!_workbookRange)
            {
                var reference = _source?.WorkbookLink?.Series.FirstOrDefault()?.Values;
                WorkbookSheet = SlideChartWorkbookRange.TryRead(reference, out var range) ? range.Sheet : "";
                WorkbookCells = "";
            }
            ShowWorkbookRange(!_workbookRange);
        }

        private void ShowWorkbookRange(bool open)
        {
            if (!Set(ref _workbookRange, open, nameof(WorkbookRangeVisibility))) return;
            Notify(nameof(WorkbookLinkAction));
            Notify(nameof(WorkbookRefreshVisibility));
        }

        private void RefreshWorkbookFields()
        {
            Notify(nameof(HasWorkbookLink));
            Notify(nameof(DataReadOnly));
            Notify(nameof(DataEditVisibility));
            Notify(nameof(WorkbookLinkVisibility));
            Notify(nameof(WorkbookRefreshVisibility));
            Notify(nameof(WorkbookLinkAction));
            Notify(nameof(WorkbookTarget));
            Notify(nameof(WorkbookName));
            Notify(nameof(WorkbookCache));
        }

        private void RequeryWorkbookActions()
        {
            ChooseWorkbookRange.Requery();
            LinkWorkbook.Requery();
            RefreshWorkbook.Requery();
            EmbedWorkbook.Requery();
            CancelWorkbookRead.Requery();
        }

        private async Task ChooseWorkbookAsync(bool bind)
        {
            if (!CanEdit || !_owner.TryCommitPendingInput() || _owner.Session is not { } session ||
                _owner.CurrentSlide is not { } slide || _shape is not { } shape || Window.GetWindow(_owner) is not { } window)
                return;
            string sheet = WorkbookSheet.Trim();
            CellRange range = default;
            if (bind && (!SlideChartWorkbookRange.ValidSheet(sheet) || !SlideChartWorkbookRange.TryReadCells(WorkbookCells, out range) ||
                range.Left == range.Right || range.Top == range.Bottom))
            {
                Message = "请填写工作表名称，并用 A1:C6 这样的范围选中标题、类别和数值。";
                return;
            }

            long revision = session.Snapshot.Revision;
            object? binding = _owner.CaptureSessionBinding();
            var picker = new OpenFileDialog
            {
                Title = bind ? "选择要链接的 Excel 工作簿" : "选择要读取的 Excel 工作簿",
                Filter = "Excel 工作簿 (*.xlsx;*.xlsm;*.xlsb;*.xls)|*.xlsx;*.xlsm;*.xlsb;*.xls"
            };
            if (picker.ShowDialog(window) != true || !IsCurrentChart() || session.Snapshot.Revision != revision) return;

            using var read = CancellationTokenSource.CreateLinkedTokenSource(_owner.SessionLifetime);
            _workbookRead = read;
            Message = "";
            NotifyWorkbookRead();
            try
            {
                await using var document = new WorksSession(session, ownsSession: false);
                if (bind)
                    await PowerPointSdk.LinkChartWorkbookAsync(document, slide.Id, shape, picker.FileName, sheet, range, revision, read.Token);
                else
                    await PowerPointSdk.RefreshChartWorkbookAsync(document, slide.Id, shape, picker.FileName, revision, read.Token);

                if (IsCurrentChart())
                {
                    ShowWorkbookRange(false);
                    Message = bind ? "已链接工作簿。" : "已刷新图表缓存。";
                }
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
            Notify(nameof(WorkbookReadVisibility));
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
                ShowWorkbookRange(false);
                Message = "已嵌入缓存数据。可以撤销以恢复工作簿链接。";
            }
        }
    }
}
