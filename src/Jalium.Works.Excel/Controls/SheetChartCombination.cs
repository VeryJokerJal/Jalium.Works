using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class ChartTools
    {
        private ImmutableArray<string> _comboNames = [];
        private WorksheetComboSeries[] _combination = [];
        private int _comboIndex;
        private bool _syncCombo;
        private WorksheetChartGrouping _grouping;

        private WorksheetComboSeries? CurrentGroup => IsCombo ? _combination.ElementAtOrDefault(_comboIndex) : null;
        public Visibility GroupingVisibility => UiState.Visible(((WorksheetChartKind)Kind).SupportsStacking() || CurrentGroup is not null);
        public string GroupingCaption => CurrentGroup is { } group
            ? $"{(group.SecondaryAxis ? "右轴" : "左轴")} · {ShapeName(group.Kind)}系列排列" : "系列排列";
        private static string ShapeName(WorksheetChartKind kind) => kind switch
        {
            WorksheetChartKind.Line => "折线", WorksheetChartKind.Area => "面积", _ => "柱形"
        };

        public WorksheetChartGrouping Grouping
        {
            get => CurrentGroup?.Grouping ?? _grouping;
            set
            {
                if (_syncCombo || !Enum.IsDefined(value) || value == Grouping) return;
                if (CurrentGroup is { } group)
                {
                    for (int i = 0; i < _combination.Length; i++)
                        if (_combination[i].Kind == group.Kind && _combination[i].SecondaryAxis == group.SecondaryAxis)
                            _combination[i] = _combination[i] with { Grouping = value };
                }
                else if (!IsCombo) _grouping = value;
                RefreshGrouping();
                Status = _loaded is not null ? "正在预览系列排列，应用后生效。" : "";
                QueuePreview();
            }
        }

        private void RefreshGrouping()
        {
            Notify(nameof(GroupingVisibility));
            Notify(nameof(GroupingCaption));
            Notify(nameof(Grouping));
        }

        private void JoinGroup(WorksheetComboSeries next)
        {
            var existing = _combination.FirstOrDefault(s => s.Kind == next.Kind && s.SecondaryAxis == next.SecondaryAxis);
            _combination[_comboIndex] = existing ?? next;
            RefreshGrouping();
        }

        private bool IsCombo => (WorksheetChartKind)Kind == WorksheetChartKind.Combo;
        private bool HasRightAxis => IsCombo && _combination.Any(item => item.SecondaryAxis);
        private bool CanShowTrend => !IsRadar && (IsCombo && _series < _combination.Length
            ? _combination[_series].Kind : (WorksheetChartKind)Kind) != WorksheetChartKind.Area;
        public Visibility ComboVisibility => UiState.Visible(IsCombo && _combination.Length >= 2);
        public Visibility SourcePickerVisibility => UiState.Visible(!IsCombo);
        public ImmutableArray<string> ComboNames => _comboNames;
        public int ComboIndex
        {
            get => _comboIndex;
            set
            {
                if (_syncCombo || value < 0 || value >= _combination.Length || _comboIndex == value) return;
                if (_loaded is not null)
                {
                    SeriesIndex = value;
                    if (_series != value) Notify(nameof(ComboIndex));
                }
                else SelectCombo(value);
            }
        }

        public int ComboShape
        {
            get => _combination.ElementAtOrDefault(_comboIndex)?.Kind switch
            {
                WorksheetChartKind.Line => 1, WorksheetChartKind.Area => 2, _ => 0
            };
            set
            {
                if (_syncCombo || !IsCombo || value is < 0 or > 2 || value == ComboShape || _comboIndex >= _combination.Length) return;
                JoinGroup(_combination[_comboIndex] with
                {
                    Kind = value switch { 1 => WorksheetChartKind.Line, 2 => WorksheetChartKind.Area, _ => WorksheetChartKind.Column }
                });
                Notify(nameof(ComboShape));
                Notify(nameof(TrendVisibility));
                QueuePreview();
            }
        }

        public bool ComboRight
        {
            get => _combination.ElementAtOrDefault(_comboIndex)?.SecondaryAxis == true;
            set
            {
                if (_syncCombo || !IsCombo || _comboIndex >= _combination.Length || value == ComboRight) return;
                bool previous = HasRightAxis;
                JoinGroup(_combination[_comboIndex] with { SecondaryAxis = value });
                Notify(nameof(ComboRight));
                if (previous != HasRightAxis) RefreshAxisChoices();
                QueuePreview();
            }
        }

        private void SelectCombo(int index)
        {
            _syncCombo = true;
            try
            {
                _comboIndex = index;
                RefreshGrouping();
                Notify(nameof(ComboIndex));
                Notify(nameof(ComboShape));
                Notify(nameof(ComboRight));
                Notify(nameof(TrendVisibility));
            }
            finally { _syncCombo = false; }
        }

        private void ResetCombination()
        {
            _comboIndex = 0;
            _grouping = _loaded?.Grouping ?? default;
            _combination = [];
            _comboNames = [];
            if (_loaded?.Kind == WorksheetChartKind.Combo) PrepareCombination(_draft);
            else Notify(nameof(ComboVisibility));
        }

        // FromSelection creates fresh IDs for each preview. Column slots are stable until the range changes shape.
        private void PrepareCombination(ImmutableArray<WorksheetChartSeries> series)
        {
            bool reset = _combination.Length != series.Length;
            if (!reset && _comboNames.SequenceEqual(series.Select(item => item.Name))) return;
            if (reset)
            {
                _combination = [.. series.Select((s, i) => s.Combo ?? (i == series.Length - 1
                    ? new WorksheetComboSeries(WorksheetChartKind.Line, true) : new WorksheetComboSeries(WorksheetChartKind.Column)))];
                _comboIndex = _loaded is null ? Math.Max(0, series.Length - 1) : _series;
            }
            _comboNames = [.. series.Select(s => s.Name)];
            _syncCombo = true;
            try { Notify(nameof(ComboNames)); }
            finally { _syncCombo = false; }
            SelectCombo(_comboIndex);
            Notify(nameof(ComboVisibility));
            if (reset) RefreshAxisChoices();
        }

        private WorksheetChart ApplyCombination(WorksheetChart chart)
        {
            if (chart.Series.Length < 2) throw new ArgumentException("组合图至少需要两个系列。");
            PrepareCombination(chart.Series);
            if (_combination.All(s => s.SecondaryAxis))
                throw new ArgumentException("请至少保留一个系列使用左侧主坐标轴。");
            if (_combination.All(s => s == _combination[0]))
                throw new ArgumentException("请选择不同图形，或将一个系列移到次坐标轴。");
            return chart with
            {
                Series = [.. chart.Series.Select((s, i) => s with
                {
                    Combo = _combination[i],
                    Formatting = _combination[i].Kind == WorksheetChartKind.Area && s.Formatting is { LinearTrend: not null } style
                        ? style with { LinearTrend = null } : s.Formatting
                })]
            };
        }
    }
}
