using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private enum ConditionalKind { Number, Text, Duplicate, Unique, Top, Bottom, Above, Below, Formula, ColorScale, DataBar, IconSet }

    private sealed record ConditionalRow(WorksheetConditionalFormat Rule)
    {
        public string Scope => string.Join(" · ", Rule.Areas);
        public string Caption => Rule.Condition switch
        {
            CellValueCondition number => number.Second is { } second
                ? $"数值 · {ComparisonName(number.Operator)} {number.First:G} / {second:G}"
                : $"数值 · {ComparisonName(number.Operator)} {number.First:G}",
            CellTextCondition text => $"文本 · {text.Text}",
            DuplicateValueCondition duplicate => duplicate.Duplicates ? "重复值" : "唯一值",
            RankedValueCondition rank => $"{(rank.Bottom ? "末尾" : "前")} {rank.Rank}{(rank.Percent ? "%" : " 项")}",
            AverageValueCondition average => average.Below ? "低于平均值" : "高于平均值",
            FormulaCondition formula => formula.Formula,
            ColorScaleCondition scale => $"{scale.Stops.Length} 色色阶",
            DataBarCondition => "数据条",
            IconSetCondition => "图标集",
            _ => ""
        };
        public Brush? Swatch => (Rule.Condition switch
        {
            ColorScaleCondition scale => scale.Stops[^1].Color,
            DataBarCondition bar => bar.Color,
            IconSetCondition => "#226D51",
            _ => Rule.Format.Fill
        }) is { } fill ? UiState.Brush(fill) : null;

        private static string ComparisonName(WorksheetValidationOperator comparison) => comparison switch
        {
            WorksheetValidationOperator.NotBetween => "不介于", WorksheetValidationOperator.Equal => "＝",
            WorksheetValidationOperator.NotEqual => "≠", WorksheetValidationOperator.Greater => "＞",
            WorksheetValidationOperator.GreaterOrEqual => "≥", WorksheetValidationOperator.Less => "＜",
            WorksheetValidationOperator.LessOrEqual => "≤", _ => "介于"
        };
    }

    private sealed class ConditionalTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private Guid _sheet;
        private ConditionalRow? _selected;
        private CellRange? _draft;
        private ConditionalKind _kind;
        private WorksheetCondition? _sourceVisual;
        private WorksheetValidationOperator _comparison = WorksheetValidationOperator.Greater;
        private int _textMode;
        private bool _open, _refreshing, _stop, _percent, _inclusive;
        private string _first = "", _second = "", _text = "", _rank = "10", _status = "";
        private ConditionalCellFormat _format = Palette("Sage");
        private string _lowLimit = "", _highLimit = "", _barColor = "#529783";
        private bool _showVisualValue = true, _reverseIcons;
        private int _iconSet = 1;

        internal ConditionalTools(ExcelEditor owner)
        {
            _owner = owner;
            Toggle = new(() =>
            {
                if (IsOpen) { Close(); owner.Activate(); return; }
                owner._tools.SortOpen = false;
                owner._tools.Names.Close();
                owner._tools.Validation.Close();
                owner._tools.Filters.Close();
                owner._tools.Tables.Close();
                owner._tools.Print.Close();
                owner._tools.Cleanup.Close();
                owner._tools.Charts.Close();
                owner._tools.Sparklines.Close();
                owner._tools.Notes.Close();
                owner._tools.Audit.Close();
                owner._tools.Outline.Close();
                if (Set(ref _open, true, nameof(IsOpen))) Notify(nameof(Visibility));
                Refresh();
                if (Selected is null) Start();
            }, () => _owner.ActiveSheet is not null);
            New = new(Start, () => _owner.CanEdit && _owner.ActiveSheet is not null);
            Save = new(Commit, () => CanWrite);
            Delete = new(Remove, () => _owner.CanEdit && Selected is not null);
            RaisePriority = new(() => Move(-1), () => _owner.CanEdit && Selected is { } row && Rows.IndexOf(row) > 0);
            LowerPriority = new(() => Move(1), () => _owner.CanEdit && Selected is { } row && Rows.IndexOf(row) < Rows.Count - 1);
            ChoosePalette = new(value =>
            {
                if (value is not string name) return;
                var palette = Palette(name);
                if (_kind == ConditionalKind.DataBar)
                    _barColor = palette.Color ?? "#529783";
                else
                    _format = _format with { Fill = palette.Fill, Color = palette.Color };
                Notify(nameof(PreviewFill));
                Notify(nameof(PreviewInk));
            }, _ => CanWrite);
        }

        public ObservableCollection<ConditionalRow> Rows { get; } = [];
        public WorksCommand Toggle { get; }
        public WorksCommand New { get; }
        public WorksCommand Save { get; }
        public WorksCommand Delete { get; }
        public WorksCommand RaisePriority { get; }
        public WorksCommand LowerPriority { get; }
        public WorksCommand ChoosePalette { get; }
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility EmptyVisibility => UiState.Visible(Rows.Count == 0);
        public Visibility FormVisibility => UiState.Visible(_draft.HasValue || Selected is not null);
        public Visibility NumberVisibility => UiState.Visible(_kind == ConditionalKind.Number);
        public Visibility TextVisibility => UiState.Visible(_kind is ConditionalKind.Text or ConditionalKind.Formula);
        public Visibility TextModeVisibility => UiState.Visible(_kind == ConditionalKind.Text);
        public Visibility RankVisibility => UiState.Visible(_kind is ConditionalKind.Top or ConditionalKind.Bottom);
        public Visibility AverageVisibility => UiState.Visible(_kind is ConditionalKind.Above or ConditionalKind.Below);
        public Visibility BoundsVisibility => UiState.Visible(_kind is ConditionalKind.ColorScale or ConditionalKind.DataBar);
        public Visibility IconsVisibility => UiState.Visible(_kind == ConditionalKind.IconSet);
        public Visibility GraphicValueVisibility => UiState.Visible(_kind is ConditionalKind.DataBar or ConditionalKind.IconSet);
        public Visibility PaletteVisibility => UiState.Visible(_kind != ConditionalKind.ColorScale && _kind != ConditionalKind.IconSet);
        public Visibility SecondVisibility => UiState.Visible(_comparison is WorksheetValidationOperator.Between or WorksheetValidationOperator.NotBetween);
        public bool CanWrite => _owner.CanEdit && (_draft.HasValue || Selected is not null);
        public string Scope => Selected?.Scope ?? _draft?.ToString() ?? "";
        public string TextLabel => _kind == ConditionalKind.Formula ? "公式" : "匹配文字";
        public string TextHint => _kind == ConditionalKind.Formula ? "=A1>100" : "";
        public Brush? PreviewFill => (_kind == ConditionalKind.DataBar ? _barColor : _format.Fill) is { } color ? UiState.Brush(color) : null;
        public Brush PreviewInk => UiState.Brush(_kind == ConditionalKind.DataBar ? "#FFFFFF" : _format.Color ?? "#172922");
        public string First { get => _first; set => Set(ref _first, value); }
        public string Second { get => _second; set => Set(ref _second, value); }
        public string Text { get => _text; set => Set(ref _text, value); }
        public string Rank { get => _rank; set => Set(ref _rank, value); }
        public bool Percent { get => _percent; set => Set(ref _percent, value); }
        public bool Inclusive { get => _inclusive; set => Set(ref _inclusive, value); }
        public bool StopIfTrue { get => _stop; set => Set(ref _stop, value); }
        public string LowLimit { get => _lowLimit; set => Set(ref _lowLimit, value); }
        public string HighLimit { get => _highLimit; set => Set(ref _highLimit, value); }
        public bool ShowVisualValue { get => _showVisualValue; set => Set(ref _showVisualValue, value); }
        public bool ReverseIcons { get => _reverseIcons; set => Set(ref _reverseIcons, value); }
        public int IconSetIndex
        {
            get => _iconSet;
            set { if (Enum.IsDefined((WorksheetIconSet)value)) Set(ref _iconSet, value); }
        }
        public string Status { get => _status; private set => Set(ref _status, value); }

        public int KindIndex
        {
            get => (int)_kind;
            set
            {
                if (!Enum.IsDefined((ConditionalKind)value) || !Set(ref _kind, (ConditionalKind)value)) return;
                Notify(nameof(NumberVisibility)); Notify(nameof(TextVisibility)); Notify(nameof(TextModeVisibility));
                Notify(nameof(RankVisibility)); Notify(nameof(AverageVisibility)); Notify(nameof(TextLabel)); Notify(nameof(TextHint));
                Notify(nameof(BoundsVisibility)); Notify(nameof(IconsVisibility)); Notify(nameof(GraphicValueVisibility));
                Notify(nameof(PaletteVisibility)); Notify(nameof(PreviewFill)); Notify(nameof(PreviewInk));
            }
        }

        public int ComparisonIndex
        {
            get => (int)_comparison;
            set
            {
                if (Enum.IsDefined((WorksheetValidationOperator)value) && Set(ref _comparison, (WorksheetValidationOperator)value))
                    Notify(nameof(SecondVisibility));
            }
        }

        public int TextModeIndex
        {
            get => _textMode;
            set { if (Enum.IsDefined((CellTextConditionMode)value)) Set(ref _textMode, value); }
        }

        public ConditionalRow? Selected
        {
            get => _selected;
            set
            {
                if (_refreshing || !Set(ref _selected, value)) return;
                _draft = null;
                Load(value?.Rule);
            }
        }

        internal void Close()
        {
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
        }

        internal void Refresh()
        {
            if (!IsOpen || _owner.ActiveSheet is not { } sheet) return;
            bool differentSheet = sheet.Id != _sheet;
            _sheet = sheet.Id;
            var rows = sheet.ConditionalFormats.Select(rule => new ConditionalRow(rule)).ToArray();
            if (!differentSheet && Rows.SequenceEqual(rows)) return;
            var selectedId = differentSheet ? null : Selected?.Rule.Id;
            _refreshing = true;
            try
            {
                Rows.Clear();
                foreach (var row in rows) Rows.Add(row);
            }
            finally { _refreshing = false; }
            Selected = rows.FirstOrDefault(row => row.Rule.Id == selectedId);
            Notify(nameof(Selected));
            if (differentSheet && Selected is null) Start();
            Notify(nameof(EmptyVisibility));
            UpdateCommands();
        }

        private void Start()
        {
            _owner.CommitPendingInput();
            Selected = null;
            _draft = _owner.CanEdit ? _owner._grid?.Selection : null;
            Load(null);
        }

        private void Load(WorksheetConditionalFormat? rule)
        {
            var condition = rule?.Condition;
            _sourceVisual = condition is ColorScaleCondition or DataBarCondition or IconSetCondition ? condition : null;
            KindIndex = (int)(condition switch
            {
                CellTextCondition => ConditionalKind.Text, FormulaCondition => ConditionalKind.Formula,
                DuplicateValueCondition duplicate => duplicate.Duplicates ? ConditionalKind.Duplicate : ConditionalKind.Unique,
                RankedValueCondition rank => rank.Bottom ? ConditionalKind.Bottom : ConditionalKind.Top,
                AverageValueCondition average => average.Below ? ConditionalKind.Below : ConditionalKind.Above,
                ColorScaleCondition => ConditionalKind.ColorScale, DataBarCondition => ConditionalKind.DataBar,
                IconSetCondition => ConditionalKind.IconSet,
                _ => ConditionalKind.Number
            });
            var number = condition as CellValueCondition;
            ComparisonIndex = (int)(number?.Operator ?? WorksheetValidationOperator.Greater);
            First = number?.First.ToString("G", CultureInfo.CurrentCulture) ?? "";
            Second = number?.Second?.ToString("G", CultureInfo.CurrentCulture) ?? "";
            TextModeIndex = (int)((condition as CellTextCondition)?.Mode ?? CellTextConditionMode.Contains);
            Text = condition switch { CellTextCondition text => text.Text, FormulaCondition formula => formula.Formula, _ => "" };
            Rank = ((condition as RankedValueCondition)?.Rank ?? 10).ToString(CultureInfo.CurrentCulture);
            Percent = condition is RankedValueCondition { Percent: true };
            Inclusive = condition is AverageValueCondition { Inclusive: true };
            StopIfTrue = rule?.StopIfTrue ?? false;
            _format = rule?.Format ?? Palette("Sage");
            var limits = condition switch
            {
                ColorScaleCondition scale => (scale.Stops[0].Threshold, scale.Stops[^1].Threshold),
                DataBarCondition bar => (bar.Minimum, bar.Maximum),
                _ => (new WorksheetConditionalThreshold(WorksheetThresholdKind.Minimum), new(WorksheetThresholdKind.Maximum))
            };
            LowLimit = TextLimit(limits.Item1);
            HighLimit = TextLimit(limits.Item2);
            ShowVisualValue = condition switch { DataBarCondition bar => bar.ShowValue, IconSetCondition icons => icons.ShowValue, _ => true };
            ReverseIcons = condition is IconSetCondition { Reverse: true };
            IconSetIndex = (int)((condition as IconSetCondition)?.Set ?? WorksheetIconSet.TrafficLights);
            _barColor = (condition as DataBarCondition)?.Color ?? "#529783";
            Status = "";
            Notify(nameof(PreviewFill)); Notify(nameof(PreviewInk));
            UpdateCommands();
        }

        internal void UpdateCommands()
        {
            Notify(nameof(FormVisibility)); Notify(nameof(CanWrite)); Notify(nameof(Scope));
            Toggle.Requery(); New.Requery(); Save.Requery(); Delete.Requery();
            RaisePriority.Requery(); LowerPriority.Requery(); ChoosePalette.Requery();
        }

        private void Commit()
        {
            if (_owner.ActiveSheet is not { } sheet || sheet.Id != _sheet) return;
            var existing = Selected?.Rule;
            if (BuildCondition() is not { } condition)
            {
                Status = "请检查规则的比较值、阈值、排名或公式。";
                return;
            }
            ImmutableArray<CellRange> areas = existing?.Areas ?? [_draft!.Value];
            var format = condition is DataBarCondition or ColorScaleCondition or IconSetCondition
                ? _sourceVisual is null ? new ConditionalCellFormat() : _format : _format;
            var rule = new WorksheetConditionalFormat(existing?.Id ?? Guid.NewGuid(), areas, condition, format, StopIfTrue);
            var rules = existing is null ? sheet.ConditionalFormats.Add(rule) : sheet.ConditionalFormats.Replace(existing, rule);
            if (rule == existing || _owner.Execute(new SetWorksheetConditionalFormats(sheet.Id, rules)))
            {
                Selected = Rows.FirstOrDefault(row => row.Rule.Id == rule.Id);
                Status = "已保存规则。";
            }
        }

        private WorksheetCondition? BuildCondition()
        {
            if (_kind is ConditionalKind.ColorScale or ConditionalKind.DataBar)
                return BuildColorRule();
            if (_kind == ConditionalKind.IconSet)
                return new IconSetCondition((WorksheetIconSet)IconSetIndex,
                    (_sourceVisual as IconSetCondition)?.Thresholds ??
                    [new(WorksheetThresholdKind.Percent), new(WorksheetThresholdKind.Percent, 33), new(WorksheetThresholdKind.Percent, 67)],
                    ReverseIcons, ShowVisualValue);
            if (_kind == ConditionalKind.Number)
            {
                if (!ParseNumber(First, out double first)) return null;
                if (_comparison is not (WorksheetValidationOperator.Between or WorksheetValidationOperator.NotBetween))
                    return new CellValueCondition(_comparison, first);
                return ParseNumber(Second, out double second) && first <= second ? new CellValueCondition(_comparison, first, second) : null;
            }
            return _kind switch
            {
                ConditionalKind.Text when Text.Length is >= 1 and <= 255 => new CellTextCondition(Text, (CellTextConditionMode)TextModeIndex),
                ConditionalKind.Formula when Text.Trim() is { Length: >= 2 } expression && expression.StartsWith('=') => new FormulaCondition(expression),
                ConditionalKind.Duplicate or ConditionalKind.Unique => new DuplicateValueCondition(_kind == ConditionalKind.Duplicate),
                ConditionalKind.Top or ConditionalKind.Bottom when int.TryParse(Rank, out int rank) && rank >= 1 && rank <= (Percent ? 100 : 1000) =>
                    new RankedValueCondition(rank, _kind == ConditionalKind.Bottom, Percent),
                ConditionalKind.Above or ConditionalKind.Below => new AverageValueCondition(_kind == ConditionalKind.Below, Inclusive),
                _ => null
            };
        }

        private WorksheetCondition? BuildColorRule()
        {
            if (_kind == ConditionalKind.DataBar)
            {
                var bar = _sourceVisual as DataBarCondition ??
                    new DataBarCondition(new(WorksheetThresholdKind.Minimum), new(WorksheetThresholdKind.Maximum), _barColor);
                var first = ReadLimit(LowLimit, bar.Minimum, WorksheetThresholdKind.Minimum);
                var last = ReadLimit(HighLimit, bar.Maximum, WorksheetThresholdKind.Maximum);
                if (first is null || last is null || IsReversed(first.Value, last.Value)) return null;
                return bar with { Minimum = first.Value, Maximum = last.Value, Color = _barColor, ShowValue = ShowVisualValue };
            }
            var scale = _sourceVisual as ColorScaleCondition ?? new ColorScaleCondition(
                [new(new(WorksheetThresholdKind.Minimum), "#F0B9B8"), new(new(WorksheetThresholdKind.Percentile, 50), "#F5E2A9"),
                 new(new(WorksheetThresholdKind.Maximum), "#9ACBA9")]);
            var stops = scale.Stops;
            var low = ReadLimit(LowLimit, stops[0].Threshold, WorksheetThresholdKind.Minimum);
            var high = ReadLimit(HighLimit, stops[^1].Threshold, WorksheetThresholdKind.Maximum);
            if (low is null || high is null || IsReversed(low.Value, high.Value)) return null;
            return scale with { Stops = stops.SetItem(0, stops[0] with { Threshold = low.Value })
                .SetItem(stops.Length - 1, stops[^1] with { Threshold = high.Value }) };
        }

        private static WorksheetConditionalThreshold? ReadLimit(string text, WorksheetConditionalThreshold existing, WorksheetThresholdKind automatic)
        {
            if (string.IsNullOrWhiteSpace(text))
                return existing.Kind == WorksheetThresholdKind.Number ? new(automatic) : existing;
            return ParseNumber(text, out double number) ? new(WorksheetThresholdKind.Number, number) : null;
        }

        private static bool IsReversed(WorksheetConditionalThreshold low, WorksheetConditionalThreshold high) =>
            low.Kind == WorksheetThresholdKind.Number && high.Kind == WorksheetThresholdKind.Number && low.Value > high.Value;

        private static string TextLimit(WorksheetConditionalThreshold threshold) => threshold.Kind == WorksheetThresholdKind.Number
            ? threshold.Value.ToString("G", CultureInfo.CurrentCulture) : "";

        private void Remove()
        {
            if (Selected is { } row && _owner.ActiveSheet is { } sheet &&
                _owner.Execute(new SetWorksheetConditionalFormats(sheet.Id, sheet.ConditionalFormats.Remove(row.Rule))))
                Status = "已移除规则。";
        }

        private void Move(int direction)
        {
            if (Selected is not { } row || _owner.ActiveSheet is not { } sheet) return;
            var rules = sheet.ConditionalFormats;
            int index = rules.IndexOf(row.Rule);
            int next = index + direction;
            if (index >= 0 && next >= 0 && next < rules.Length &&
                _owner.Execute(new SetWorksheetConditionalFormats(sheet.Id, rules.RemoveAt(index).Insert(next, row.Rule))))
                Status = "已更新规则顺序。";
        }

        private static bool ParseNumber(string text, out double number)
            => (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out number) ||
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) && double.IsFinite(number);

        private static ConditionalCellFormat Palette(string name) => name switch
        {
            "Blue" => new("#EBF1FB", "#315F9D"), "Amber" => new("#FFF1DD", "#8B5127"), "Rose" => new("#F8EBEC", "#984A50"),
            _ => new("#E8F3EA", "#226349")
        };
    }
}
