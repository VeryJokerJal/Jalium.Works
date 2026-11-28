using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private enum ConditionalKind { Number, Text, Duplicate, Unique, Top, Bottom, Above, Below, Formula, ColorScale, DataBar, IconSet, Date }

    private static string DatePeriodName(WorksheetDatePeriod period) => period switch
    {
        WorksheetDatePeriod.Yesterday => "昨天", WorksheetDatePeriod.Today => "今天", WorksheetDatePeriod.Tomorrow => "明天",
        WorksheetDatePeriod.LastSevenDays => "过去七天（含今天）",
        WorksheetDatePeriod.LastWeek => "上周", WorksheetDatePeriod.ThisWeek => "本周", WorksheetDatePeriod.NextWeek => "下周",
        WorksheetDatePeriod.LastMonth => "上个月", WorksheetDatePeriod.ThisMonth => "本月", _ => "下个月"
    };

    private sealed record ConditionalRow(WorksheetConditionalFormat Rule)
    {
        public string Scope => string.Join(" · ", Rule.Areas);
        public string Caption => Rule.Condition switch
        {
            CellValueCondition number => number.Second is { } second
                ? $"数值 · {ComparisonName(number.Operator)} {number.First:G} / {second:G}"
                : $"数值 · {ComparisonName(number.Operator)} {number.First:G}",
            CellTextCondition text => $"文本 · {text.Text}",
            DatePeriodCondition date => $"日期 · {DatePeriodName(date.Period)}",
            DuplicateValueCondition duplicate => duplicate.Duplicates ? "重复值" : "唯一值",
            RankedValueCondition rank => $"{(rank.Bottom ? "末尾" : "前")} {rank.Rank}{(rank.Percent ? "%" : " 项")}",
            AverageValueCondition average => average.Below ? "低于平均值" : "高于平均值",
            FormulaCondition formula => formula.Formula,
            ColorScaleCondition scale => $"{scale.Stops.Length} 色色阶",
            DataBarCondition => "数据条",
            IconSetCondition icons => ConditionalIconSetChoice.Choices[(int)icons.Set].Label + (icons.CustomIcons.IsEmpty ? "" : " · 自定义"),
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

    private sealed partial class ConditionalTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private Guid _sheet;
        private ConditionalRow? _selected;
        private CellRange? _draft;
        private ConditionalKind _kind;
        private WorksheetCondition? _sourceVisual;
        private WorksheetValidationOperator _comparison = WorksheetValidationOperator.Greater;
        private WorksheetDatePeriod _datePeriod = WorksheetDatePeriod.Today;
        private int _textMode;
        private bool _open, _refreshing, _stop, _percent, _inclusive;
        private string _first = "", _second = "", _text = "", _rank = "10", _status = "";
        private ConditionalCellFormat _format = Palette("Sage");
        private string _lowLimit = "", _highLimit = "";
        private string _scopeInput = "";
        private bool _showVisualValue = true;

        internal ConditionalTools(ExcelEditor owner)
        {
            _owner = owner;
            CopyRules = new(owner, UpdateCommands);
            InitializeIconTools();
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
                owner._tools.CloseAnnotations();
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
                _format = _format with { Fill = palette.Fill, Color = palette.Color };
                Notify(nameof(PreviewFill));
                Notify(nameof(PreviewInk));
            }, _ => CanWrite);
        }

        public ObservableCollection<ConditionalRow> Rows { get; } = [];
        public ConditionalDataBars DataBars { get; } = new();
        public ConditionalCopyTools CopyRules { get; }
        public string[] DatePeriods { get; } = [.. Enum.GetValues<WorksheetDatePeriod>().Select(DatePeriodName)];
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
        public Visibility FormVisibility => UiState.Visible(!CopyRules.IsOpen && (_draft.HasValue || Selected is not null));
        public Visibility NumberVisibility => UiState.Visible(_kind == ConditionalKind.Number);
        public Visibility TextVisibility => UiState.Visible(_kind is ConditionalKind.Text or ConditionalKind.Formula);
        public Visibility TextModeVisibility => UiState.Visible(_kind == ConditionalKind.Text);
        public Visibility DateVisibility => UiState.Visible(_kind == ConditionalKind.Date);
        public Visibility RankVisibility => UiState.Visible(_kind is ConditionalKind.Top or ConditionalKind.Bottom);
        public Visibility AverageVisibility => UiState.Visible(_kind is ConditionalKind.Above or ConditionalKind.Below);
        public Visibility BoundsVisibility => UiState.Visible(_kind == ConditionalKind.ColorScale);
        public Visibility DataBarVisibility => UiState.Visible(_kind == ConditionalKind.DataBar);
        public Visibility IconsVisibility => UiState.Visible(_kind == ConditionalKind.IconSet);
        public Visibility GraphicValueVisibility => UiState.Visible(_kind == ConditionalKind.IconSet);
        public Visibility PaletteVisibility => UiState.Visible(_kind is not (ConditionalKind.ColorScale or ConditionalKind.IconSet or ConditionalKind.DataBar));
        public Visibility SecondVisibility => UiState.Visible(_comparison is WorksheetValidationOperator.Between or WorksheetValidationOperator.NotBetween);
        public bool CanWrite => _owner.CanEdit && (_draft.HasValue || Selected is not null);
        public string ScopeInput { get => _scopeInput; set => Set(ref _scopeInput, value); }
        public string TextLabel => _kind == ConditionalKind.Formula ? "公式" : "匹配文字";
        public string TextHint => _kind == ConditionalKind.Formula ? "=A1>100" : "";
        public Brush? PreviewFill => _format.Fill is { } color ? UiState.Brush(color) : null;
        public Brush PreviewInk => UiState.Brush(_format.Color ?? "#172922");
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
        public string Status { get => _status; private set => Set(ref _status, value); }

        public int KindIndex
        {
            get => (int)_kind;
            set
            {
                if (!Enum.IsDefined((ConditionalKind)value) || !Set(ref _kind, (ConditionalKind)value)) return;
                if (_kind != ConditionalKind.IconSet) CloseIconReplacement();
                Notify(nameof(NumberVisibility)); Notify(nameof(TextVisibility)); Notify(nameof(TextModeVisibility)); Notify(nameof(DateVisibility));
                Notify(nameof(RankVisibility)); Notify(nameof(AverageVisibility)); Notify(nameof(TextLabel)); Notify(nameof(TextHint));
                Notify(nameof(BoundsVisibility)); Notify(nameof(DataBarVisibility)); Notify(nameof(IconsVisibility)); Notify(nameof(GraphicValueVisibility));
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

        public int DatePeriodIndex
        {
            get => (int)_datePeriod;
            set
            {
                if (Enum.IsDefined((WorksheetDatePeriod)value)) Set(ref _datePeriod, (WorksheetDatePeriod)value);
            }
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
            CopyRules.Close();
            CloseIconReplacement();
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
            CopyRules.Close();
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
                DatePeriodCondition => ConditionalKind.Date,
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
            DatePeriodIndex = (int)((condition as DatePeriodCondition)?.Period ?? WorksheetDatePeriod.Today);
            ScopeInput = rule is not null ? string.Join(", ", rule.Areas) : _draft?.ToString() ?? "";
            Text = condition switch { CellTextCondition text => text.Text, FormulaCondition formula => formula.Formula, _ => "" };
            Rank = ((condition as RankedValueCondition)?.Rank ?? 10).ToString(CultureInfo.CurrentCulture);
            Percent = condition is RankedValueCondition { Percent: true };
            Inclusive = condition is AverageValueCondition { Inclusive: true };
            StopIfTrue = rule?.StopIfTrue ?? false;
            _format = rule?.Format ?? Palette("Sage");
            var limits = condition switch
            {
                ColorScaleCondition scale => (scale.Stops[0].Threshold, scale.Stops[^1].Threshold),
                _ => (new WorksheetConditionalThreshold(WorksheetThresholdKind.Minimum), new(WorksheetThresholdKind.Maximum))
            };
            LowLimit = TextLimit(limits.Item1);
            HighLimit = TextLimit(limits.Item2);
            ShowVisualValue = condition switch { DataBarCondition bar => bar.ShowValue, IconSetCondition icons => icons.ShowValue, _ => true };
            LoadIconSettings(condition as IconSetCondition);
            DataBars.Load(condition as DataBarCondition, _owner.ActiveSheet?.RightToLeft == true);
            Status = "";
            Notify(nameof(PreviewFill)); Notify(nameof(PreviewInk));
            UpdateCommands();
        }

        internal void UpdateCommands()
        {
            Notify(nameof(FormVisibility)); Notify(nameof(CanWrite));
            Toggle.Requery(); New.Requery(); Save.Requery(); Delete.Requery();
            RaisePriority.Requery(); LowerPriority.Requery(); ChoosePalette.Requery();
            RefreshIconPreviews();
            CopyRules.Requery();
        }

        private void Commit()
        {
            if (_owner.ActiveSheet is not { } sheet || sheet.Id != _sheet) return;
            var existing = Selected?.Rule;
            if (BuildCondition() is not { } condition)
            {
                Status = _kind == ConditionalKind.DataBar
                    ? "请检查阈值、颜色和条长范围。公式中的单元格地址须使用绝对引用。"
                    : "请检查规则的比较值、阈值、排名或公式。";
                return;
            }
            var areas = ReadAreas();
            if (areas.IsEmpty)
            {
                Status = "请输入有效且互不重叠的应用区域，可用逗号分隔。";
                return;
            }
            if (existing is not null && existing.Areas.SequenceEqual(areas)) areas = existing.Areas;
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
            if (_kind == ConditionalKind.DataBar)
                return DataBars.Build(ShowVisualValue);
            if (_kind == ConditionalKind.ColorScale)
                return BuildColorRule();
            if (_kind == ConditionalKind.IconSet)
                return BuildIcons();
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
                ConditionalKind.Date => new DatePeriodCondition(_datePeriod),
                ConditionalKind.Formula when Text.Trim() is { Length: >= 2 } expression && expression.StartsWith('=') => new FormulaCondition(expression),
                ConditionalKind.Duplicate or ConditionalKind.Unique => new DuplicateValueCondition(_kind == ConditionalKind.Duplicate),
                ConditionalKind.Top or ConditionalKind.Bottom when int.TryParse(Rank, out int rank) && rank >= 1 && rank <= (Percent ? 100 : 1000) =>
                    new RankedValueCondition(rank, _kind == ConditionalKind.Bottom, Percent),
                ConditionalKind.Above or ConditionalKind.Below => new AverageValueCondition(_kind == ConditionalKind.Below, Inclusive),
                _ => null
            };
        }

        private ImmutableArray<CellRange> ReadAreas()
        {
            string[] scopes = ScopeInput.Split([' ', '\t', '\n', '\r', ',', '，'], StringSplitOptions.RemoveEmptyEntries);
            if (scopes.Length is < 1 or > WorksheetConditionalFormats.MaximumAreas) return [];
            var areas = ImmutableArray.CreateBuilder<CellRange>(scopes.Length);
            foreach (var scope in scopes)
            {
                if (!WorksheetPrintSettings.TryParseArea(scope, out var area) || areas.Any(earlier => earlier.Intersects(area)))
                    return [];
                areas.Add(area);
            }
            return areas.MoveToImmutable();
        }

        private WorksheetCondition? BuildColorRule()
        {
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
                return existing.Kind is WorksheetThresholdKind.Number or WorksheetThresholdKind.Formula ? new(automatic) : existing;
            if (text.TrimStart().StartsWith('='))
                return WorksheetConditionalFormats.ValidThresholdFormula(text.Trim())
                    ? new WorksheetConditionalThreshold(WorksheetThresholdKind.Formula) { Formula = text.Trim() } : null;
            return ParseNumber(text, out double number) ? new(WorksheetThresholdKind.Number, number) : null;
        }

        private static bool IsReversed(WorksheetConditionalThreshold low, WorksheetConditionalThreshold high) =>
            low.Kind == WorksheetThresholdKind.Number && high.Kind == WorksheetThresholdKind.Number && low.Value > high.Value;

        private static string TextLimit(WorksheetConditionalThreshold threshold) => threshold.Kind == WorksheetThresholdKind.Number
            ? threshold.Value.ToString("G", CultureInfo.CurrentCulture) : threshold.Formula ?? "";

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

        internal static bool ParseNumber(string text, out double number)
            => (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out number) ||
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) && double.IsFinite(number);

        private static ConditionalCellFormat Palette(string name) => name switch
        {
            "Blue" => new("#EBF1FB", "#315F9D"), "Amber" => new("#FFF1DD", "#8B5127"), "Rose" => new("#F8EBEC", "#984A50"),
            _ => new("#E8F3EA", "#226349")
        };
    }
}
