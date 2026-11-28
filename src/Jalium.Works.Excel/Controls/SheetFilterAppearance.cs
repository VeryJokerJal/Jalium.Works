using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed partial class FilterTools
    {
        private static readonly string[] DynamicLabels =
        [
            "高于平均值", "低于平均值", "今天", "昨天", "明天", "上周", "本周", "下周",
            "上月", "本月", "下月", "上季度", "本季度", "下季度", "去年", "今年", "明年", "今年至今",
            "每年第 1 季度", "每年第 2 季度", "每年第 3 季度", "每年第 4 季度",
            "每年 1 月", "每年 2 月", "每年 3 月", "每年 4 月", "每年 5 月", "每年 6 月",
            "每年 7 月", "每年 8 月", "每年 9 月", "每年 10 月", "每年 11 月", "每年 12 月"
        ];

        private FilterVisualChoice[] _visualChoices = [];
        private WorksheetFilterCriteria? _selectedVisual;
        private int _visualTarget, _dynamicIndex;
        private string _visualStatus = "";

        public Visibility VisualVisibility => UiState.Visible(Mode == 4);
        public Visibility DynamicVisibility => UiState.Visible(Mode == 5);
        public string[] DynamicChoices => DynamicLabels;
        public FilterVisualChoice[] VisualChoices => _visualChoices;
        public string VisualStatus { get => _visualStatus; private set => Set(ref _visualStatus, value); }
        public int DynamicIndex
        {
            get => _dynamicIndex;
            set { if (value >= 0 && value < DynamicLabels.Length && Set(ref _dynamicIndex, value)) Notify(nameof(DynamicHint)); }
        }
        public string DynamicHint => (WorksheetDynamicFilterKind)DynamicIndex is WorksheetDynamicFilterKind.AboveAverage or WorksheetDynamicFilterKind.BelowAverage
            ? "以该列的全部数值计算平均值。" : "重新应用时按所选日期范围筛选。";

        public int VisualTarget
        {
            get => _visualTarget;
            set
            {
                if (value < 0 || value > (int)WorksheetFilterVisualKind.Icon || !Set(ref _visualTarget, value)) return;
                _selectedVisual = null;
                Status = "";
                if (Mode == 4) RequestOptions();
            }
        }

        public int VisualChoiceIndex
        {
            get => Array.FindIndex(_visualChoices, choice => choice.Criterion == _selectedVisual);
            set
            {
                if (value >= 0 && value < _visualChoices.Length && _selectedVisual != _visualChoices[value].Criterion)
                {
                    _selectedVisual = _visualChoices[value].Criterion;
                    Status = "";
                    Notify(nameof(VisualChoiceIndex));
                }
            }
        }

        private void LoadAdditionalCriteria(WorksheetFilterCriteria? criteria)
        {
            _selectedVisual = criteria switch
            {
                WorksheetColorFilter color => color with { Color = color.Color?.ToUpperInvariant() },
                WorksheetIconFilter icon => icon,
                _ => null
            };
            Set(ref _visualTarget, (int)(criteria switch
            {
                WorksheetColorFilter color => color.Target,
                WorksheetIconFilter => WorksheetFilterVisualKind.Icon,
                _ => WorksheetFilterVisualKind.FillColor
            }), nameof(VisualTarget));
            DynamicIndex = (int)((criteria as WorksheetDynamicFilter)?.Kind ?? WorksheetDynamicFilterKind.AboveAverage);
        }

        private void SetVisualChoices(FilterVisualChoice[] choices)
        {
            Set(ref _visualChoices, choices, nameof(VisualChoices));
            Notify(nameof(VisualChoiceIndex));
        }

        private async Task LoadVisualsAsync(WorkbookDocument workbook, Guid sheetId, CellRange range, int column, WorksheetFilterVisualKind kind)
        {
            using var request = _optionRequest.Begin();
            if (request is null) return;
            VisualStatus = "正在读取筛选选项…";
            try
            {
                var options = await Task.Run(() => new WorkbookCalculation(workbook).GetFilterVisuals(sheetId, range, column, kind,
                    cancellationToken: request.Token), request.Token).ConfigureAwait(false);
                await UiState.PublishAsync(_owner.Dispatcher, request, () =>
                {
                    if (_owner._workbook != workbook || !IsOpen || Mode != 4) return;
                    var criteria = options.Choices.ToList();
                    if (_selectedVisual is { } selected && !criteria.Contains(selected)) criteria.Add(selected);
                    SetVisualChoices(criteria.Select(criterion => new FilterVisualChoice(criterion)).ToArray());
                    VisualStatus = !options.IsComplete ? "当前只显示部分选项。" : criteria.Count == 0 ? "此列没有可筛选的颜色或图标。" : "";
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                await UiState.PublishAsync(_owner.Dispatcher, request, () => VisualStatus = error.Message).ConfigureAwait(false);
            }
        }
    }

    private sealed class FilterVisualChoice
    {
        public FilterVisualChoice(WorksheetFilterCriteria criterion)
        {
            Criterion = criterion;
            if (criterion is WorksheetColorFilter color)
            {
                bool fill = color.Target == WorksheetFilterVisualKind.FillColor;
                Label = color.Color ?? (fill ? "无填充" : "自动字体颜色");
                if (color.Color is { } rgb && fill) Swatch = UiState.Brush(rgb);
                else if (color.Color is { } textColor)
                {
                    Glyph = "Aa";
                    GlyphBrush = UiState.Brush(textColor);
                }
                return;
            }

            var icon = (WorksheetIconFilter)criterion;
            if (icon.Index is not { } index)
            {
                Label = "无图标";
                return;
            }
            var appearance = new WorksheetCellIcon(icon.Set, index, ShowValue: true);
            Glyph = appearance.Glyph;
            GlyphBrush = UiState.Brush(appearance.Color);
            var set = icon.Set switch { WorksheetIconSet.Arrows => "方向箭头", WorksheetIconSet.TrafficLights => "信号灯", _ => "状态符号" };
            var level = index switch { 0 => "低", 1 => "中", _ => "高" };
            Label = $"{set} · {level}";
        }

        public WorksheetFilterCriteria Criterion { get; }
        public string Label { get; }
        public string Glyph { get; } = "";
        public Brush? Swatch { get; }
        public Brush? GlyphBrush { get; }
    }
}
