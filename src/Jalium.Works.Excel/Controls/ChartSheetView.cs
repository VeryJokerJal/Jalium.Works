using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private WorksheetChartView? _chartSheetView;
    private ScrollViewer? _chartSheetViewport;
    private WorksheetPivotChartFieldBar? _chartSheetFields;
    private WorkbookCalculation? _chartSheetCalculation;
    private bool _chartSheetActive;

    private void BindChartSheetParts()
    {
        UnbindChartSheetParts();
        _chartSheetView = GetTemplateChild("PART_ChartSheetView") as WorksheetChartView;
        _chartSheetFields = GetTemplateChild("PART_ChartSheetFieldBar") as WorksheetPivotChartFieldBar;
        _chartSheetViewport = GetTemplateChild("PART_ChartSheetViewport") as ScrollViewer;
        if (_chartSheetViewport is not null) _chartSheetViewport.SizeChanged += ChartSheetViewportChanged;
    }

    private void UnbindChartSheetParts()
    {
        if (_chartSheetViewport is not null) _chartSheetViewport.SizeChanged -= ChartSheetViewportChanged;
        if (_chartSheetView is not null) _chartSheetView.Projection = null;
        _chartSheetViewport = null;
        _chartSheetView = null;
        _chartSheetFields = null;
        _chartSheetCalculation = null;
    }

    private void FocusCurrentSheet()
    {
        if (ActiveTab?.IsChartSheet == true) _chartSheetViewport?.Focus();
        else _grid?.Focus();
    }

    private void RefreshChartSheet()
    {
        bool current = ActiveTab?.IsChartSheet == true;
        if (current && !_chartSheetActive) _tools.CloseGridPanels();
        _chartSheetActive = current;
        _tools.RefreshChartSheet();
        _tools.PivotCharts.Refresh();
        _tools.Pivots.SyncChartContext();
        if (_chartSheetView is not { } view) return;
        if (ActiveTab is { IsChartSheet: true } sheet && sheet.Charts.FirstOrDefault() is { } chart && _calculation is { } calculation)
        {
            view.AdvancedChart = null;
            if (view.Projection?.Chart != chart || _chartSheetCalculation != calculation)
                view.Projection = calculation.CalculateChart(sheet.Id, chart);
            _chartSheetCalculation = calculation;
            if (_chartSheetFields is { } bar) RefreshPivotChartBar(bar, chart);
            AutomationProperties.SetName(view, string.IsNullOrWhiteSpace(chart.Title) ? sheet.Name : chart.Title);
            AutomationProperties.SetHelpText(view, chart.Formatting?.Description ?? "");
            SizeChartSheet();
        }
        else
        {
            _chartSheetCalculation = null;
            view.Projection = null;
            if (_chartSheetFields is { } bar) bar.Visibility = Visibility.Collapsed;
            view.AdvancedChart = ActiveTab is { IsChartSheet: true } currentSheet ? WorksheetAdvancedCharts.Get(currentSheet).FirstOrDefault() : null;
            if (view.AdvancedChart is { } advanced)
            {
                AutomationProperties.SetName(view, advanced.Title);
                AutomationProperties.SetHelpText(view, advanced.Description + " " + advanced.PreviewDescription);
                SizeChartSheet();
            }
        }
    }

    private void ChartSheetViewportChanged(object sender, SizeChangedEventArgs args) => SizeChartSheet();

    private void SizeChartSheet()
    {
        if (_chartSheetView is not { } view || _chartSheetViewport is not { } viewport || ActiveTab is not { } sheet ||
            (view.AdvancedChart?.Anchor ?? view.Projection?.Chart.Anchor) is not { } anchor) return;
        var extent = new WorksheetGridLayout(sheet).ChartBounds(anchor);
        double ratio = extent.Height > 0 ? Math.Clamp(extent.Width / extent.Height, .5, 3.0) : 1.6;
        double width = Math.Min(Math.Max(280, viewport.ActualWidth - view.Margin.Left - view.Margin.Right - 16),
            Math.Max(210, viewport.ActualHeight - view.Margin.Top - view.Margin.Bottom - 16) * ratio);
        view.Width = width * Zoom;
        view.Height = width / ratio * Zoom;
        view.LayoutScale = Zoom;
    }

    private sealed partial class SheetTools
    {
        public Visibility GridVisibility => UiState.Visible(_owner.ActiveTab?.IsChartSheet != true);
        public Visibility ChartSheetVisibility => UiState.Visible(_owner.ActiveTab?.IsChartSheet == true);
        private bool HasChart => _owner.ActiveTab is { IsChartSheet: true } sheet &&
            (!sheet.Charts.IsEmpty || !WorksheetAdvancedCharts.Get(sheet).IsEmpty);
        public Visibility ChartContentVisibility => UiState.Visible(HasChart);
        public Visibility ChartEmptyVisibility => UiState.Visible(_owner.ActiveTab is { IsChartSheet: true } && !HasChart);
        public string ChartEmptyTitle => _owner.ActiveTab is { DrawingPassthrough.IsEmpty: false } ? "原生图表已保留" : "空白图表工作表";
        public string ChartEmptyHelp => _owner.ActiveTab is { DrawingPassthrough.IsEmpty: false }
            ? "请在 Excel 中查看此图表。" : "在数据工作表选中数据后，可从「插入 → 图表」新建图表工作表。";

        internal void RefreshChartSheet()
        {
            Notify(nameof(GridVisibility));
            Notify(nameof(ChartSheetVisibility));
            Notify(nameof(ChartContentVisibility));
            Notify(nameof(ChartEmptyVisibility));
            Notify(nameof(ChartEmptyTitle));
            Notify(nameof(ChartEmptyHelp));
        }

        internal void CloseGridPanels()
        {
            Search.Close(restoreFocus: false);
            SortOpen = FreezeOpen = StructureOpen = MergeToolsOpen = FormatToolsOpen = false;
            Names.Close();
            Validation.Close();
            Conditions.Close();
            Filters.Close();
            Tables.Close();
            Pivots.Close();
            PivotCharts.Close();
            Protection.Close();
            Cleanup.Close();
            Outline.Close();
            GoalSeek.Close();
            ArrayFormulas.Close();
            Sparklines.Close();
            Audit.Close();
            ExternalLinks.Close();
            DataConnections.Close();
            PasteSpecial.Close();
            RangeFill.Close();
            CloseAnnotations();
        }
    }

    private sealed partial class ChartTools
    {
        private ImmutableArray<Worksheet> _embedTargets = [];
        private ImmutableArray<string> _embedNames = [];
        private int _embedIndex;
        public WorksCommand NewChartSheet { get; }
        public WorksCommand EmbedChart { get; }
        public Visibility ChartPickerVisibility => UiState.Visible(_owner.ActiveSheet is not null);
        public Visibility PlacementVisibility => UiState.Visible(_owner.ActiveSheet is not null && _loaded is not null);
        public Visibility NewSheetVisibility => UiState.Visible(_owner.ActiveSheet is not null);
        public Visibility EmbedVisibility => UiState.Visible(_owner.ActiveTab?.IsChartSheet == true && _loaded is not null && !_embedTargets.IsEmpty);
        public string NewSheetLabel => _loaded is null ? "新建图表工作表" : "移至图表工作表";
        public ImmutableArray<string> EmbedNames => _embedNames;
        public int EmbedIndex
        {
            get => _embedIndex;
            set
            {
                if (value < 0 || value >= _embedTargets.Length || !Set(ref _embedIndex, value)) return;
                EmbedChart.Requery();
            }
        }

        private void RefreshChartSheetCommands()
        {
            var targets = _owner.ActiveTab?.IsChartSheet == true && _owner._workbook is { } workbook
                ? workbook.Sheets.Where(sheet => !sheet.IsChartSheet && sheet.IsVisible).ToImmutableArray() : [];
            if (!targets.SequenceEqual(_embedTargets))
            {
                Guid previous = _embedTargets.IsEmpty ? Guid.Empty : _embedTargets[_embedIndex].Id;
                _embedTargets = targets;
                _embedNames = [.. targets.Select(sheet => sheet.Name)];
                _embedIndex = Math.Max(0, Array.FindIndex(targets.ToArray(), sheet => sheet.Id == previous));
                Notify(nameof(EmbedNames));
                Notify(nameof(EmbedIndex));
            }
            Notify(nameof(ChartPickerVisibility));
            Notify(nameof(PlacementVisibility));
            Notify(nameof(NewSheetVisibility));
            Notify(nameof(EmbedVisibility));
            Notify(nameof(NewSheetLabel));
            NewChartSheet.Requery();
            EmbedChart.Requery();
        }

        private void PromoteChart()
        {
            if (!NewChartSheet.CanExecute(null) || _owner.ActiveSheet is not { } source || !_owner.TryCommitPendingInput() ||
                _owner._workbook is not { } workbook) return;
            try
            {
                var draft = ReadChart(workbook, source);
                Guid id = Guid.NewGuid();
                string name = WorksheetManagement.UnusedSheetName(workbook.Sheets, "Chart");
                DocumentEdit command = _loaded is null ? new AddWorksheet(WorksheetChartSheets.Create(id, name, draft)) :
                    new EditBatch([new SetWorksheetChart(source.Id, draft.Id, draft), new MoveWorksheetChart(source.Id, draft.Id, id, name)]);
                if (_owner.Execute(command))
                {
                    _owner.SelectSheet(id);
                    _owner.SetStatus($"已打开图表工作表 {name}");
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                Status = error.Message;
            }
        }

        private void EmbedSelectedChart()
        {
            if (!EmbedChart.CanExecute(null) || _owner.ActiveTab is not { } source || _owner._workbook is not { } workbook) return;
            try
            {
                var destination = _embedTargets[_embedIndex];
                var chart = ReadChart(workbook, source);
                var edit = new EditBatch([new SetWorksheetChart(source.Id, chart.Id, chart), new MoveWorksheetChart(source.Id, chart.Id, destination.Id)]);
                if (_owner.Execute(edit))
                {
                    _owner.SelectSheet(destination.Id);
                    _owner.SetStatus($"已将图表移至 {destination.Name}");
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                Status = error.Message;
            }
        }
    }
}
