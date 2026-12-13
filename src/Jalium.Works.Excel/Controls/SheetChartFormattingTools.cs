using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class ChartTools
    {
        private WorksheetChartAxis? _categoryAxis, _valueAxis, _rightAxis;
        private static readonly ImmutableArray<string> StandardAxes = ["数值轴", "类别或横坐标轴"];
        private static readonly ImmutableArray<string> DualAxes = ["主坐标轴 · 左", "类别轴", "次坐标轴 · 右"];
        public ImmutableArray<string> AxisChoices => HasRightAxis ? DualAxes : StandardAxes;
        private bool _formatting, _majorGrid, _minorGrid, _showTicks = true, _reverseAxis, _linkAxis = true;
        private bool _labelValues, _labelCategories, _labelPercent, _linkLabels = true, _trend, _errorCaps = true;
        private int _axisIndex, _legendPosition, _errorKind, _errorDirection;
        private string _axisTitle = "", _axisMin = "", _axisMax = "", _majorUnit = "", _minorUnit = "", _logBase = "",
            _axisFormat = "", _labelFormat = "", _description = "", _seriesColor = "", _errorAmount = "";

        public WorksCommand ToggleFormatting { get; }
        public bool FormattingOpen
        {
            get => _formatting;
            private set
            {
                if (!Set(ref _formatting, value)) return;
                Notify(nameof(FormattingVisibility));
                Notify(nameof(DataVisibility));
                Notify(nameof(FormattingToggleLabel));
                Notify(nameof(ChartInfoVisibility));
            }
        }
        public string FormattingToggleLabel => FormattingOpen ? "数据与位置" : "格式与分析";
        public Visibility FormattingVisibility => UiState.Visible(FormattingOpen);
        public Visibility DataVisibility => UiState.Visible(!FormattingOpen);
        private bool IsPie => (WorksheetChartKind)Kind is WorksheetChartKind.Pie or WorksheetChartKind.Doughnut;
        private bool AxisIsNumeric => AxisCanLog || CanUseDates && Dates;
        private bool AxisCanLog => AxisIndex != 1 || ((WorksheetChartKind)Kind).UsesNumericX();
        public Visibility AxesVisibility => UiState.Visible(!IsPie);
        public Visibility NumericAxisVisibility => UiState.Visible(AxisIsNumeric);
        public Visibility LogVisibility => UiState.Visible(AxisCanLog);
        public Visibility PercentLabelVisibility => UiState.Visible(IsPie);
        public Visibility SeriesAnalysisVisibility => UiState.Visible(!IsPie && _loaded is not null);
        public Visibility TrendVisibility => UiState.Visible(CanShowTrend);
        public Visibility ErrorVisibility => UiState.Visible(!IsRadar);
        public Visibility ErrorSettingsVisibility => UiState.Visible(!IsRadar && ErrorKind > 0);
        public Visibility AxisCodeVisibility => UiState.Visible(!LinkAxis);
        public Visibility LabelCodeVisibility => UiState.Visible(!LinkLabels);

        public int AxisIndex
        {
            get => _axisIndex;
            set
            {
                if (value < 0 || value >= AxisChoices.Length || value == _axisIndex) return;
                try { SaveAxisFields(); }
                catch (ArgumentException error) { Status = error.Message; Notify(nameof(AxisIndex)); return; }
                if (Set(ref _axisIndex, value))
                {
                    LoadAxisFields();
                    RefreshFormattingVisibility();
                }
            }
        }
        public int LegendPosition { get => _legendPosition; set { if (value is >= 0 and <= 3) Set(ref _legendPosition, value); } }
        public int ErrorKind
        {
            get => _errorKind;
            set { if (value is >= 0 and <= 3 && Set(ref _errorKind, value)) Notify(nameof(ErrorSettingsVisibility)); }
        }
        public int ErrorDirection { get => _errorDirection; set { if (value is >= 0 and <= 2) Set(ref _errorDirection, value); } }
        public bool MajorGrid { get => _majorGrid; set => Set(ref _majorGrid, value); }
        public bool MinorGrid { get => _minorGrid; set => Set(ref _minorGrid, value); }
        public bool ShowTicks { get => _showTicks; set => Set(ref _showTicks, value); }
        public bool ReverseAxis { get => _reverseAxis; set => Set(ref _reverseAxis, value); }
        public bool LinkAxis
        {
            get => _linkAxis;
            set { if (Set(ref _linkAxis, value)) Notify(nameof(AxisCodeVisibility)); }
        }
        public bool LabelValues { get => _labelValues; set => Set(ref _labelValues, value); }
        public bool LabelCategories { get => _labelCategories; set => Set(ref _labelCategories, value); }
        public bool LabelPercent { get => _labelPercent; set => Set(ref _labelPercent, value); }
        public bool LinkLabels
        {
            get => _linkLabels;
            set { if (Set(ref _linkLabels, value)) Notify(nameof(LabelCodeVisibility)); }
        }
        public bool Trend { get => _trend; set => Set(ref _trend, value); }
        public bool ErrorCaps { get => _errorCaps; set => Set(ref _errorCaps, value); }
        public string AxisTitle { get => _axisTitle; set => Set(ref _axisTitle, value); }
        public string AxisMinimum { get => _axisMin; set => Set(ref _axisMin, value); }
        public string AxisMaximum { get => _axisMax; set => Set(ref _axisMax, value); }
        public string MajorUnit { get => _majorUnit; set => Set(ref _majorUnit, value); }
        public string MinorUnit { get => _minorUnit; set => Set(ref _minorUnit, value); }
        public string LogBase { get => _logBase; set => Set(ref _logBase, value); }
        public string AxisFormat { get => _axisFormat; set => Set(ref _axisFormat, value); }
        public string LabelFormat { get => _labelFormat; set => Set(ref _labelFormat, value); }
        public string Description { get => _description; set => Set(ref _description, value); }
        public string SeriesColor { get => _seriesColor; set => Set(ref _seriesColor, value); }
        public string ErrorAmount { get => _errorAmount; set => Set(ref _errorAmount, value); }

        private void RefreshFormattingVisibility()
        {
            Notify(nameof(AxesVisibility));
            Notify(nameof(NumericAxisVisibility));
            Notify(nameof(LogVisibility));
            Notify(nameof(PercentLabelVisibility));
            Notify(nameof(SeriesAnalysisVisibility));
            Notify(nameof(TrendVisibility));
            Notify(nameof(ErrorVisibility));
            Notify(nameof(ErrorSettingsVisibility));
        }

        private void LoadFormatting(WorksheetChartFormatting? options)
        {
            LoadTable(options?.DataTable);
            _rightAxis = options?.SecondaryValueAxis;
            _valueAxis = options?.ValueAxis;
            _categoryAxis = options?.CategoryAxis;
            if (_axisIndex != 0) { _axisIndex = 0; Notify(nameof(AxisIndex)); }
            LoadAxisFields();
            LegendPosition = (int)(options?.LegendPosition ?? WorksheetChartLegendPosition.Bottom);
            Description = options?.Description ?? "";
            LabelValues = options?.DataLabels?.ShowValue == true;
            LabelCategories = options?.DataLabels?.ShowCategory == true;
            LabelPercent = options?.DataLabels?.ShowPercentage == true;
            LabelSize = options?.DataLabels?.ShowBubbleSize == true;
            LinkLabels = options?.DataLabels?.LinkNumberFormat != false;
            LabelFormat = options?.DataLabels?.NumberFormat ?? "";
            RefreshFormattingVisibility();
        }

        private void RefreshAxisChoices()
        {
            if (_axisIndex == 2 && !HasRightAxis)
            {
                _axisIndex = 0;
                LoadAxisFields();
                RefreshFormattingVisibility();
            }
            Notify(nameof(AxisChoices));
            Notify(nameof(AxisIndex));
        }

        private void LoadAxisFields()
        {
            var axis = AxisIndex switch { 1 => _categoryAxis, 2 => _rightAxis, _ => _valueAxis };
            AxisTitle = axis?.Title ?? "";
            AxisMinimum = Number(axis?.Minimum);
            AxisMaximum = Number(axis?.Maximum);
            MajorUnit = Number(axis?.MajorUnit);
            MinorUnit = Number(axis?.MinorUnit);
            LogBase = Number(axis?.LogarithmicBase);
            MajorGrid = axis?.MajorGridlines ?? (AxisIndex == 0 || IsRadar);
            MinorGrid = axis?.MinorGridlines == true;
            ShowTicks = axis?.ShowTickLabels != false;
            ReverseAxis = axis?.Reversed == true;
            LinkAxis = axis?.LinkNumberFormat != false;
            AxisFormat = axis?.NumberFormat ?? "";
        }

        private void SaveAxisFields()
        {
            var min = AxisIsNumeric ? ReadNumber(AxisMinimum, "最小值") : null;
            var max = AxisIsNumeric ? ReadNumber(AxisMaximum, "最大值") : null;
            var major = AxisIsNumeric ? ReadNumber(MajorUnit, "主要单位") : null;
            var minor = AxisIsNumeric ? ReadNumber(MinorUnit, "次要单位") : null;
            var basis = AxisCanLog ? ReadNumber(LogBase, "对数底数") : null;
            if (min is not null && max is not null && min >= max) throw new ArgumentException("坐标轴最大值必须大于最小值。");
            if (major is <= 0 || minor is <= 0) throw new ArgumentException("刻度单位必须大于零。");
            if (basis is not null && (basis is < 2 or > 1000 || min is <= 0 || max is <= 0 || major is not null || minor is not null))
                throw new ArgumentException("对数底数须在 2 到 1000 之间。上下限须大于零，刻度单位留空。");
            bool? grid = MajorGrid == (AxisIndex == 0 || IsRadar) ? null : MajorGrid;
            var axis = new WorksheetChartAxis(AxisTitle.Trim(), min, max, major, minor, basis, ReverseAxis,
                grid, MinorGrid && AxisIsNumeric, ShowTicks, OptionalText(AxisFormat), LinkAxis);
            var options = axis == new WorksheetChartAxis() ? null : axis;
            if (AxisIndex == 0) _valueAxis = options;
            else if (AxisIndex == 2) _rightAxis = options;
            else _categoryAxis = options;
        }

        private WorksheetChartFormatting? ReadFormatting(WorksheetChart chart)
        {
            if (!IsPie) SaveAxisFields();
            var category = !IsPie ? _categoryAxis : null;
            if (category is not null && !chart.DateAxis && !chart.Kind.UsesNumericX())
                category = category with { Minimum = null, Maximum = null, MajorUnit = null, MinorUnit = null, LogarithmicBase = null, MinorGridlines = false };
            else if (category is not null && !chart.Kind.UsesNumericX())
                category = category with { LogarithmicBase = null };
            bool percentage = IsPie && LabelPercent;
            var labels = LabelValues || LabelCategories || percentage || IsBubble && LabelSize
                ? new WorksheetChartDataLabels(LabelValues, LabelCategories, percentage, OptionalText(LabelFormat), LinkLabels)
                    { ShowBubbleSize = IsBubble && LabelSize }
                : null;
            var result = new WorksheetChartFormatting(category, IsPie ? null : _valueAxis, labels,
                (WorksheetChartLegendPosition)LegendPosition, OptionalText(Description))
            {
                SecondaryValueAxis = chart.HasSecondaryAxis ? _rightAxis : null,
                DataTable = AllowTable && ShowTable ? new(TableKeys, TableHorizontal, TableVertical, TableOutline) : null
            };
            return result == new WorksheetChartFormatting() ? null : result;
        }

        private void LoadSeriesFormatting(WorksheetChartSeriesFormatting? options)
        {
            SeriesColor = options?.Color ?? "";
            Trend = options?.LinearTrend is not null;
            ErrorKind = options?.ErrorBars is { } errors ? (int)errors.Kind + 1 : 0;
            ErrorDirection = (int)(options?.ErrorBars?.Direction ?? WorksheetChartErrorDirection.Both);
            ErrorAmount = Number(options?.ErrorBars?.Amount);
            ErrorCaps = options?.ErrorBars?.EndCaps != false;
        }

        private WorksheetChartSeriesFormatting? ReadSeriesFormatting()
        {
            if (IsPie) return _draft[_series].Formatting?.Color is { } existing ? new(existing) : null;
            string? color = OptionalText(SeriesColor);
            if (color is not null && (color.Length != 7 || color[0] != '#' || color[1..].Any(character => !Uri.IsHexDigit(character))))
                throw new ArgumentException("请输入六位 RGB 色值，例如 #246C51。");
            var trend = Trend && CanShowTrend
                ? _draft[_series].Formatting?.LinearTrend ?? new WorksheetChartLinearTrend() : null;
            WorksheetChartErrorBars? bars = null;
            if (!IsRadar && ErrorKind > 0)
            {
                double? amount = ReadNumber(ErrorAmount, "误差量");
                if (amount is null or < 0) throw new ArgumentException("误差量必须是非负数。");
                bars = new((WorksheetChartErrorKind)(ErrorKind - 1), amount.Value, (WorksheetChartErrorDirection)ErrorDirection, ErrorCaps);
            }
            return color is null && trend is null && bars is null ? null : new(color?.ToUpperInvariant(), trend, bars);
        }

        private static string Number(double? value) => value?.ToString("R", CultureInfo.CurrentCulture) ?? "";
        private static string? OptionalText(string value) => value.Trim() is { Length: > 0 } text ? text : null;
        private static double? ReadNumber(string value, string name)
        {
            string text = value.Trim();
            if (text.Length == 0) return null;
            if ((!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double parsed) &&
                    !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) || !double.IsFinite(parsed))
                throw new ArgumentException($"{name}必须是有限数值。");
            return parsed;
        }
    }
}
