using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class ChartTools
    {
        private string _sizes = "", _bubbleScale = "100", _previewHint = "";
        private int _radarStyle, _bubbleMeasure;
        private bool _negative, _labelSize, _previewQueued;
        private WorksheetChartProjection? _preview;
        private WorkbookCalculation? _previewCalculation;

        private bool IsBubble => (WorksheetChartKind)Kind == WorksheetChartKind.Bubble;
        private bool IsRadar => (WorksheetChartKind)Kind == WorksheetChartKind.Radar;
        private bool CanCopyChart => _loaded is { Kind: not (WorksheetChartKind.Bubble or WorksheetChartKind.Radar or WorksheetChartKind.Scatter or WorksheetChartKind.Combo) };
        public Visibility CopyVisibility => UiState.Visible(CanCopyChart);
        private bool CanUseDates => _loaded?.Pivot is null && !IsRadar && !IsPie && !((WorksheetChartKind)Kind).UsesNumericX();
        public Visibility BubbleVisibility => UiState.Visible(IsBubble);
        public Visibility RadarVisibility => UiState.Visible(IsRadar);
        public Visibility CategoriesVisibility => UiState.Visible(!((WorksheetChartKind)Kind).UsesNumericX());
        public Visibility DatesVisibility => UiState.Visible(CanUseDates && _loaded is not null);
        public Visibility PreviewVisibility => UiState.Visible(_preview is not null);
        public Visibility HintVisibility => UiState.Visible(_previewHint.Length > 0);
        public string PreviewHint => _previewHint;
        public WorksheetChartProjection? Preview => _preview;

        public string SizeValues { get => _sizes; set => Set(ref _sizes, value); }
        public string BubbleScale { get => _bubbleScale; set => Set(ref _bubbleScale, value); }
        public bool ShowNegative { get => _negative; set => Set(ref _negative, value); }
        public bool LabelSize { get => _labelSize; set => Set(ref _labelSize, value); }
        public int BubbleMeasure { get => _bubbleMeasure; set { if (value is 0 or 1) Set(ref _bubbleMeasure, value); } }
        public int RadarStyle { get => _radarStyle; set { if (value is >= 0 and <= 2) Set(ref _radarStyle, value); } }

        private void RefreshKindFields()
        {
            Notify(nameof(ComboVisibility));
            Notify(nameof(SourcePickerVisibility));
            RefreshGrouping();
            RefreshAxisChoices();
            RefreshDesignFields();
            UsePalette.Requery();
            Notify(nameof(BubbleVisibility));
            Notify(nameof(RadarVisibility));
            Notify(nameof(CategoriesVisibility));
            Notify(nameof(DatesVisibility));
        }

        private WorksheetBubbleOptions? ReadBubbleOptions()
        {
            if (!int.TryParse(BubbleScale.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int scale) || scale > 300)
                throw new ArgumentException("气泡缩放比例应为 0 到 300 之间的整数。");
            var options = new WorksheetBubbleOptions(scale, ShowNegative, BubbleMeasure == 1);
            return options == new WorksheetBubbleOptions() ? null : options;
        }

        private WorksheetChartSeriesFormatting? CompatibleFormatting(WorksheetChartSeriesFormatting? style)
        {
            if (style is null) return null;
            if (IsRadar || IsPie) return style.Color is { } color ? new(color) : null;
            if ((WorksheetChartKind)Kind == WorksheetChartKind.Area) return style with { LinearTrend = null };
            return style;
        }

        private static string ChartSummary(WorksheetChartProjection projection)
        {
            if (projection.Chart.Kind == WorksheetChartKind.Combo)
                return projection.Chart.HasSecondaryAxis
                    ? $"{projection.Series.Length} 个系列 · 双轴组合图" : $"{projection.Series.Length} 个系列 · 组合图";
            if (projection.Chart.Kind == WorksheetChartKind.Bubble)
                return $"{projection.Series.Length} 个系列 · {projection.CountBubbles()} 个气泡";
            int visible = projection.Series.Sum(series => series.Values.Points.Count(point =>
                point.Value.Kind == FormulaValueKind.Number && (projection.Chart.IncludeHiddenRows || !point.Hidden)));
            return $"{projection.Series.Length} 个系列 · {visible} 个数值";
        }

        // Coalesce the property updates from switching series, templates or workbook revisions.
        private void QueuePreview()
        {
            _draftVersion++;
            if (!IsOpen || _previewQueued) return;
            _previewQueued = true;
            _ = _owner.Dispatcher.BeginInvoke(() =>
            {
                _previewQueued = false;
                if (!IsOpen || _owner._workbook is not { } book ||
                    _owner.ActiveTab is not { } sheet || _owner._calculation is not { } calculation)
                {
                    SetPreview(null, "");
                    return;
                }
                _previewCalculation = calculation;
                try
                {
                    var chart = ReadChart(book, sheet, preview: true);
                    var projection = calculation.CalculateChart(sheet.Id, chart);
                    string hint = projection.HasWarnings ? "请检查系列引用、缓存和各列长度。" :
                        IsBubble && chart.Bubble?.ScalePercent == 0 ? "缩放为 0%，气泡已隐藏。" :
                        IsBubble && _loaded is null ? BubbleHint(sheet, calculation) : "";
                    SetPreview(projection, hint);
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
                {
                    SetPreview(null, error.Message);
                }
            });
        }

        private string BubbleHint(Worksheet sheet, WorkbookCalculation calculation)
        {
            var range = ParsedRange();
            if (Header && range.Right - range.Left == 2)
            {
                var names = Enumerable.Range(range.Left, 3)
                    .Select(column => calculation.Value(sheet.Id, new(range.Top, column))).ToArray();
                if (names.All(value => value is { Kind: FormulaValueKind.Text, Text.Length: > 0 and <= 8 } &&
                    !value.Text.Any(char.IsControl)))
                    return $"X  {names[0].Text}    ·    Y  {names[1].Text}    ·    大小  {names[2].Text}";
            }
            return "首列为 X 值，之后每两列为 Y 值和气泡大小。";
        }

        private void SetPreview(WorksheetChartProjection? chart, string hint)
        {
            if (chart is null) _previewCalculation = null;
            if (Set(ref _preview, chart, nameof(Preview)))
            {
                Notify(nameof(PreviewVisibility));
                Notify(nameof(OceanSelected));
                Notify(nameof(JadeSelected));
                Notify(nameof(OrchidSelected));
                Notify(nameof(EarthSelected));
            }
            if (Set(ref _previewHint, hint, nameof(PreviewHint))) Notify(nameof(HintVisibility));
        }
    }
}
