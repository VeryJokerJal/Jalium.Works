using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using AdvancedKind = Jalium.Works.Engine.WorksheetAdvancedChartKind;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    protected override Size MeasureOverride(Size availableSize)
    {
        _tools.Charts.MeasureWidth(availableSize.Width);
        _tools.Embedded.Adapt(availableSize);
        _tools.Filters.MeasureWidth(availableSize.Width);
        return base.MeasureOverride(availableSize);
    }

    private sealed partial class ChartTools
    {
        private static readonly WorksheetAdvancedChartProfile[] Templates = WorksheetAdvancedCharts.Profiles
            .Where(profile => profile.CanCreateSnapshot).ToArray();
        private bool _advanced, _advancedHeader = true, _inclusive, _advancedPrint = true;
        private int _advancedKind;
        private string _advancedTitle = "", _bins = "", _totals = "", _advancedStatus = "", _advancedDescription = "";
        private ImmutableArray<WorksheetAdvancedChart> _existing = [];
        private Guid? _advancedId;
        private WorksheetAdvancedChart? _advancedPreview;
        private WorkbookCalculation? _advancedCalculation;

        public WorksCommand OpenAdvanced { get; }
        public WorksCommand OpenStandard { get; }
        public WorksCommand CloseAdvanced { get; }
        public WorksCommand ApplyAdvanced { get; }
        public WorksCommand RemoveAdvanced { get; }
        public WorksCommand LocateAdvanced { get; }
        public WorksCommand UseAdvancedSelection { get; }
        public WorksCommand PickAdvanced { get; }
        public WorksCommand SwitchAdvanced { get; }
        public WorksCommand ToggleAdvancedOption { get; }
        public string AdvancedCurrent => _advancedId is null ? $"已插入 {_existing.Length} 张" :
            $"{AdvancedIndex} / {_existing.Length}   {AdvancedPreview?.Title}";
        public string HeaderChoice => AdvancedHeader ? "✓  首行标题" : "首行标题";
        public string PrintChoice => AdvancedPrint ? "✓  随表打印" : "随表打印";
        public string InclusiveChoice => Inclusive ? "✓  包含中位数" : "排除中位数";
        public bool IsWaterfallSnapshot => AdvancedType == 0;
        public bool IsHistogramSnapshot => AdvancedType == 1;
        public bool IsParetoSnapshot => AdvancedType == 2;
        public bool IsBoxSnapshot => AdvancedType == 3;
        public bool IsTreemapSnapshot => AdvancedType == 4;
        public bool IsSunburstSnapshot => AdvancedType == 5;
        public bool IsFunnelSnapshot => AdvancedType == 6;
        public bool IsStockSnapshot => AdvancedType == 7;
        public bool AdvancedOpen => IsOpen && _advanced;
        public Visibility AdvancedVisibility => UiState.Visible(AdvancedOpen);
        public Visibility AdvancedNewVisibility => UiState.Visible(_advancedId is null);
        public Visibility AdvancedPlacement => UiState.Visible(_advancedId is not null);
        public Visibility AdvancedPicker => UiState.Visible(!_existing.IsEmpty);
        public Visibility AdvancedImage => UiState.Visible(AdvancedPreview is not null);
        public Visibility AdvancedError => UiState.Visible(AdvancedStatus.Length != 0);
        private double _width = 388;
        public double PaneWidth => _width;
        public Visibility AdvancedButtonVisibility => UiState.Visible(_owner.ActiveSheet is not null);
        public string AdvancedAction => _advancedId is null ? "插入图表快照" : "移到当前单元格";
        public int AdvancedIndex
        {
            get => _advancedId is null ? 0 : _existing.TakeWhile(item => item.Id != _advancedId).Count() + 1;
            set
            {
                if (value < 0 || value > _existing.Length || value == AdvancedIndex) return;
                ShowAdvanced(value == 0 ? null : _existing[value - 1].Id);
            }
        }
        public int AdvancedType
        {
            get => _advancedKind;
            set
            {
                if ((uint)value >= Templates.Length || !Set(ref _advancedKind, value)) return;
                Notify(nameof(AdvancedHint));
                Notify(nameof(IsWaterfallSnapshot));
                Notify(nameof(IsHistogramSnapshot));
                Notify(nameof(IsParetoSnapshot));
                Notify(nameof(IsBoxSnapshot));
                Notify(nameof(IsTreemapSnapshot));
                Notify(nameof(IsSunburstSnapshot));
                Notify(nameof(IsFunnelSnapshot));
                Notify(nameof(IsStockSnapshot));
                Notify(nameof(ShowBins));
                Notify(nameof(ShowTotals));
                Notify(nameof(ShowQuartiles));
                RefreshSnapshot();
            }
        }
        public Visibility ShowBins => UiState.Visible(Templates[AdvancedType].Kind == AdvancedKind.Histogram);
        public Visibility ShowTotals => UiState.Visible(Templates[AdvancedType].Kind == AdvancedKind.Waterfall);
        public Visibility ShowQuartiles => UiState.Visible(Templates[AdvancedType].Kind == AdvancedKind.BoxAndWhisker);
        public string AdvancedHint => Templates[AdvancedType].DataHint;
        public string AdvancedTitle { get => _advancedTitle; set { if (Set(ref _advancedTitle, value)) RefreshSnapshot(); } }
        public string AdvancedDescription { get => _advancedDescription; set => Set(ref _advancedDescription, value); }
        public string Bins { get => _bins; set { if (Set(ref _bins, value)) RefreshSnapshot(); } }
        public string Totals { get => _totals; set { if (Set(ref _totals, value)) RefreshSnapshot(); } }
        public bool Inclusive { get => _inclusive; set { if (Set(ref _inclusive, value)) { Notify(nameof(InclusiveChoice)); RefreshSnapshot(); } } }
        public bool AdvancedHeader { get => _advancedHeader; set { if (Set(ref _advancedHeader, value)) { Notify(nameof(HeaderChoice)); RefreshSnapshot(); } } }
        public bool AdvancedPrint { get => _advancedPrint; set { if (Set(ref _advancedPrint, value)) Notify(nameof(PrintChoice)); } }
        public string AdvancedStatus
        {
            get => _advancedStatus;
            private set { if (Set(ref _advancedStatus, value)) Notify(nameof(AdvancedError)); }
        }
        public string AdvancedInfo => _advancedId is null ? "快照包含选区的当前值，源数据改变后不会自动更新。" :
            AdvancedPreview?.PreviewDescription ?? "";
        public WorksheetAdvancedChart? AdvancedPreview
        {
            get => _advancedPreview;
            private set
            {
                if (!Set(ref _advancedPreview, value)) return;
                Notify(nameof(AdvancedImage));
                Notify(nameof(AdvancedInfo));
            }
        }

        private void SwitchSnapshot(object? step)
        {
            if (_existing.IsEmpty) return;
            AdvancedIndex = step switch
            {
                "New" => 0,
                "Previous" => AdvancedIndex <= 1 ? _existing.Length : AdvancedIndex - 1,
                _ => AdvancedIndex >= _existing.Length ? 1 : AdvancedIndex + 1
            };
        }

        private void ToggleSnapshotOption(object? option)
        {
            if (option is "Header") AdvancedHeader = !AdvancedHeader;
            else if (option is "Print") AdvancedPrint = !AdvancedPrint;
            else if (option is "Inclusive") Inclusive = !Inclusive;
        }

        internal void MeasureWidth(double available) =>
            Set(ref _width, Math.Clamp(available, 0, 388), nameof(PaneWidth));

        internal void ToggleAdvanced()
        {
            if (AdvancedOpen) { DismissAdvanced(); return; }
            if (_owner.ActiveSheet is null || !_owner.TryCommitPendingInput()) return;
            _owner._tools.DataCards.Close();
            if (!IsOpen) TogglePanel();
            _advanced = true;
            Notify(nameof(Visibility));
            Notify(nameof(AdvancedVisibility));
            LoadRange();
            RefreshAdvanced();
            ShowAdvanced(_advancedId);
            FocusPart(_advancedId is null ? "AdvancedType" + AdvancedType : "AdvancedNext");
        }

        private void FocusPart(string name)
        {
            if (_owner.GetTemplateChild("PART_" + name) is Control element) element.Focus();
        }

        private void DismissAdvanced()
        {
            Close();
            _owner.FocusCurrentSheet();
        }

        private void BackToStandard()
        {
            _advanced = false;
            AdvancedPreview = null;
            Notify(nameof(Visibility));
            Notify(nameof(AdvancedVisibility));
            _owner.RefreshChartOverlay();
            FocusPart("OpenAdvanced");
        }

        private void RefreshAdvanced()
        {
            Notify(nameof(AdvancedButtonVisibility));
            if (!AdvancedOpen || _owner.ActiveSheet is not { } sheet) return;
            var charts = WorksheetAdvancedCharts.Get(sheet);
            if (!_existing.SequenceEqual(charts))
            {
                _existing = charts;
                Notify(nameof(AdvancedCurrent));
                Notify(nameof(AdvancedPicker));
                ShowAdvanced(_advancedId);
            }
            else if (_advancedCalculation != _owner._calculation) RefreshSnapshot();
            UpdateAdvancedCommands();
        }

        private void UpdateAdvancedCommands()
        {
            ApplyAdvanced.Requery();
            RemoveAdvanced.Requery();
            LocateAdvanced.Requery();
            UseAdvancedSelection.Requery();
        }

        private void ShowAdvanced(Guid? id)
        {
            var chosen = _existing.FirstOrDefault(chart => chart.Id == id);
            _advancedId = chosen?.Id;
            AdvancedStatus = "";
            Notify(nameof(AdvancedIndex));
            Notify(nameof(AdvancedNewVisibility));
            Notify(nameof(AdvancedPlacement));
            Notify(nameof(AdvancedAction));
            Notify(nameof(AdvancedInfo));
            if (chosen is null) RefreshSnapshot();
            else AdvancedPreview = chosen;
            Notify(nameof(AdvancedCurrent));
            UpdateAdvancedCommands();
            _owner.RefreshChartOverlay();
        }

        private WorksheetAdvancedChartOptions SnapshotOptions()
        {
            var kind = Templates[AdvancedType].Kind;
            int? bins = null;
            if (kind == AdvancedKind.Histogram && Bins.Trim().Length > 0)
            {
                if (!int.TryParse(Bins.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int count))
                    throw new ArgumentException("请输入 1–128 的组数，或留空自动计算。");
                bins = count;
            }
            List<int> totals = [];
            if (kind == AdvancedKind.Waterfall)
            {
                foreach (var token in Totals.Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index < 1)
                        throw new ArgumentException("请从 1 开始填写合计项序号，用逗号分隔。");
                    totals.Add(index - 1);
                }
            }
            return new()
            {
                FirstRowIsHeader = AdvancedHeader, PrintWithSheet = AdvancedPrint, BinCount = bins,
                Subtotals = [.. totals], InclusiveMedian = kind == AdvancedKind.BoxAndWhisker && Inclusive,
                Description = AdvancedDescription.Trim()
            };
        }

        private void RefreshSnapshot()
        {
            if (!AdvancedOpen || _advancedId is not null || _owner._workbook is not { } book || _owner.ActiveSheet is not { } sheet) return;
            _advancedCalculation = _owner._calculation;
            try
            {
                AdvancedPreview = WorksheetAdvancedCharts.FromSelection(book, sheet.Id, ParsedRange(), Templates[AdvancedType].Kind,
                    AdvancedTitle, SnapshotOptions(), _advancedCalculation);
                AdvancedStatus = "";
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                AdvancedPreview = null;
                AdvancedStatus = error.Message;
            }
            ApplyAdvanced.Requery();
        }

        private void ApplySnapshot()
        {
            if (!CanWrite || !_owner.TryCommitPendingInput() || _owner.ActiveSheet is not { } sheet || _owner._grid is not { } grid) return;
            try
            {
                if (_advancedId is { } current && AdvancedPreview is { } chart)
                {
                    var layout = new WorksheetGridLayout(sheet);
                    var previous = layout.ChartBounds(chart.Anchor);
                    var next = WorkbookCharts.WithMeasuredExtent(new(new(grid.Anchor)), layout, previous.Width, previous.Height);
                    if (_owner.Execute(new PlaceWorksheetAdvancedChart(sheet.Id, current, next))) AdvancedStatus = $"已移至 {grid.Anchor}。";
                    return;
                }
                var id = Guid.NewGuid();
                if (!_owner.Execute(new InsertWorksheetAdvancedChart(sheet.Id, id, ParsedRange(), Templates[AdvancedType].Kind,
                    AdvancedTitle, SnapshotOptions()))) return;
                RefreshAdvanced();
                ShowAdvanced(id);
                LocateSnapshot();
                FocusPart("AdvancedNext");
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                AdvancedStatus = error.Message;
            }
        }

        private void LocateSnapshot()
        {
            if (_owner.ActiveSheet is not { } sheet || AdvancedPreview is not { } chart) return;
            var anchor = new WorksheetGridLayout(sheet).ConvertAnchor(chart.Anchor, WorksheetChartAnchorKind.OneCell);
            _owner._grid?.Select(anchor.From.Cell, anchor.From.Cell, scroll: true);
        }

        private void DeleteSnapshot()
        {
            if (CanWrite && _advancedId is { } id && _owner.ActiveSheet is { } sheet &&
                _owner.Execute(new PlaceWorksheetAdvancedChart(sheet.Id, id, null)))
            {
                RefreshAdvanced();
                ShowAdvanced(null);
                AdvancedStatus = "图表已删除，可撤销。";
                FocusPart("AdvancedType" + AdvancedType);
            }
        }
    }
}
