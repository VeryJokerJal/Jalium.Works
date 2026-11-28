using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class ConditionalIconSetChoice(WorksheetIconSet? set)
    {
        private ImageSource[]? _images;
        public WorksheetIconSet? Set { get; } = set;
        public string Label => Set switch
        {
            WorksheetIconSet.Arrows => "三向箭头",
            WorksheetIconSet.GrayArrows => "三向灰箭头",
            WorksheetIconSet.FourArrows => "四向箭头",
            WorksheetIconSet.FourGrayArrows => "四向灰箭头",
            WorksheetIconSet.FiveArrows => "五向箭头",
            WorksheetIconSet.FiveGrayArrows => "五向灰箭头",
            WorksheetIconSet.Flags => "旗帜",
            WorksheetIconSet.TrafficLights => "信号灯",
            WorksheetIconSet.FramedTrafficLights => "方框信号灯",
            WorksheetIconSet.FourTrafficLights => "四色信号灯",
            WorksheetIconSet.Signs => "形状标记",
            WorksheetIconSet.Symbols => "圆形状态",
            WorksheetIconSet.PlainSymbols => "状态符号",
            WorksheetIconSet.RedToBlack => "红灰圆点",
            WorksheetIconSet.FourRatings => "评分 · 四档",
            WorksheetIconSet.FiveRatings => "评分 · 五档",
            WorksheetIconSet.Quarters => "圆形进度",
            WorksheetIconSet.Stars => "星级",
            WorksheetIconSet.Triangles => "趋势三角",
            WorksheetIconSet.Boxes => "方格进度",
            _ => "无图标"
        };

        public ImageSource[] Images => _images ??= Set is { } kind
            ? [.. Enumerable.Range(0, WorksheetIconSets.LevelCount(kind)).Select(index => WorksheetIconImages.Get(new(kind, index)))]
            : [];

        internal static string IconLabel(WorksheetIconReference icon)
            => $"{Choices[(int)icon.Set].Label} · 第 {icon.Index + 1} 档";

        internal static ConditionalIconSetChoice[] Choices { get; } =
            [.. WorksheetIconSets.All.Select(set => new ConditionalIconSetChoice(set))];
        internal static ConditionalIconSetChoice[] Overrides { get; } = [new(null), .. Choices];
    }

    private sealed record ConditionalIconChoice(WorksheetIconReference Icon)
    {
        public ImageSource Picture => WorksheetIconImages.Get(Icon);
        public string Label => $"第 {Icon.Index + 1} 档";
    }

    private sealed partial class ConditionalTools
    {
        private bool _reverseIcons, _customIcons;
        private int _iconSet = (int)WorksheetIconSet.TrafficLights, _replacementSet, _replacementIndex;
        private ConditionalIconBand? _replacing;
        private bool _loadingIcons;
        private WorksheetConditionalThreshold _firstBoundary = new(WorksheetThresholdKind.Percent);

        public ObservableCollection<ConditionalIconBand> IconBands { get; } = [];
        public ConditionalIconSetChoice[] IconSets => ConditionalIconSetChoice.Choices;
        public ConditionalIconSetChoice[] ReplacementSets => ConditionalIconSetChoice.Overrides;
        public ConditionalIconChoice[] ReplacementIcons { get; private set; } = [];
        public WorksCommand ReplaceIcon { get; private set; } = null!;
        public WorksCommand CloseReplacement { get; private set; } = null!;
        public Visibility ReplacementVisibility => UiState.Visible(_replacing is not null);
        public Visibility ReplacementIconsVisibility => UiState.Visible(ReplacementIcons.Length > 0);
        public string ReplacementTitle => _replacing is { } band ? $"替换第 {band.Index + 1} 档图标" : "";
        public bool CanReverseIcons => !CustomIconMode && CanWrite;

        private WorksheetIconSet CurrentIconSet => IconSets[IconSetIndex].Set!.Value;

        public bool ReverseIcons
        {
            get => _reverseIcons;
            set { if (Set(ref _reverseIcons, value)) RefreshIconPreviews(); }
        }

        public bool CustomIconMode
        {
            get => _customIcons;
            set
            {
                if (_customIcons == value) return;
                if (value)
                    foreach (var band in IconBands)
                        band.Custom = IconAt(band);
                Set(ref _customIcons, value);
                CloseIconReplacement();
                RefreshIconPreviews();
            }
        }

        public int IconSetIndex
        {
            get => _iconSet;
            set
            {
                if (_loadingIcons || value < 0 || value >= IconSets.Length || !Set(ref _iconSet, value)) return;
                if (WorksheetIconSets.LevelCount(CurrentIconSet) != IconBands.Count)
                {
                    Set(ref _customIcons, false, nameof(CustomIconMode));
                    SetIcons(WorksheetIconSets.DefaultThresholds(CurrentIconSet), []);
                }
                CloseIconReplacement();
                RefreshIconPreviews();
            }
        }

        public int ReplacementSetIndex
        {
            get => _replacementSet;
            set
            {
                if (value < 0 || value >= ReplacementSets.Length || !Set(ref _replacementSet, value)) return;
                UpdateReplacementChoices(0);
            }
        }

        public int ReplacementIndex
        {
            get => _replacementIndex;
            set { if (value >= 0 && value < ReplacementIcons.Length) Set(ref _replacementIndex, value); }
        }

        private void InitializeIconTools()
        {
            ReplaceIcon = new(ApplyIconReplacement, () => _replacing is not null && CanWrite && CustomIconMode);
            CloseReplacement = new(CloseIconReplacement);
        }

        private void LoadIconSettings(IconSetCondition? icons)
        {
            CloseIconReplacement();
            _loadingIcons = true;
            try
            {
                Set(ref _iconSet, (int)(icons?.Set ?? WorksheetIconSet.TrafficLights), nameof(IconSetIndex));
                Set(ref _reverseIcons, icons?.Reverse ?? false, nameof(ReverseIcons));
                var custom = icons?.CustomIcons ?? [];
                Set(ref _customIcons, !custom.IsEmpty, nameof(CustomIconMode));
                SetIcons(icons?.Thresholds ?? WorksheetIconSets.DefaultThresholds(CurrentIconSet), custom);
            }
            finally { _loadingIcons = false; }
            RefreshIconPreviews();
        }

        private void SetIcons(ImmutableArray<WorksheetConditionalThreshold> thresholds, ImmutableArray<WorksheetIconReference?> customized)
        {
            _firstBoundary = thresholds[0];
            IconBands.Clear();
            for (int index = 0; index < thresholds.Length; index++)
                IconBands.Add(new(this, index, thresholds[index], customized.IsEmpty ? null : customized[index]));
        }

        private IconSetCondition? BuildIcons()
        {
            var thresholds = ImmutableArray.CreateBuilder<WorksheetConditionalThreshold>(IconBands.Count);
            if (IconBands.Count == 0) return null;
            thresholds.Add(_firstBoundary);
            foreach (var band in IconBands.Skip(1))
            {
                var kind = band.KindIndex switch
                {
                    1 => WorksheetThresholdKind.Percent, 2 => WorksheetThresholdKind.Percentile, 3 => WorksheetThresholdKind.Formula,
                    _ => WorksheetThresholdKind.Number
                };
                if (kind == WorksheetThresholdKind.Formula)
                {
                    string formula = band.Value.Trim();
                    if (!WorksheetConditionalFormats.ValidThresholdFormula(formula)) return null;
                    thresholds.Add(new WorksheetConditionalThreshold(kind, Inclusive: band.ComparisonIndex == 0) { Formula = formula });
                    continue;
                }
                if (!ParseNumber(band.Value, out double value)) return null;
                if (kind != WorksheetThresholdKind.Number && (value is < 0 or > 100)) return null;
                var previous = thresholds[^1];
                if (previous.Kind == kind && previous.Value > value) return null;
                thresholds.Add(new(kind, value, Inclusive: band.ComparisonIndex == 0));
            }
            return new IconSetCondition(CurrentIconSet, thresholds.MoveToImmutable(), ReverseIcons, ShowVisualValue)
            {
                CustomIcons = CustomIconMode ? [.. IconBands.Select(band => band.Custom)] : []
            };
        }

        private WorksheetIconReference? IconAt(ConditionalIconBand band) => CustomIconMode
            ? band.Custom : new(CurrentIconSet, ReverseIcons ? IconBands.Count - 1 - band.Index : band.Index);

        private void RefreshIconPreviews()
        {
            Notify(nameof(CanReverseIcons));
            foreach (var band in IconBands) band.Update();
            ReplaceIcon.Requery();
        }

        private void BeginIconReplacement(ConditionalIconBand band)
        {
            _replacing = band;
            var icon = IconAt(band);
            Set(ref _replacementSet, icon is { } current ? (int)current.Set + 1 : 0, nameof(ReplacementSetIndex));
            UpdateReplacementChoices(icon?.Index ?? 0);
            Notify(nameof(ReplacementTitle));
            Notify(nameof(ReplacementVisibility));
            ReplaceIcon.Requery();
        }

        private void UpdateReplacementChoices(int selected)
        {
            var set = ReplacementSets[ReplacementSetIndex].Set;
            ReplacementIcons = set is { } family
                ? [.. Enumerable.Range(0, WorksheetIconSets.LevelCount(family)).Select(index => new ConditionalIconChoice(new(family, index)))]
                : [];
            _replacementIndex = Math.Min(selected, ReplacementIcons.Length - 1);
            Notify(nameof(ReplacementIcons));
            Notify(nameof(ReplacementIndex));
            Notify(nameof(ReplacementIconsVisibility));
        }

        private void ApplyIconReplacement()
        {
            if (_replacing is not { } band) return;
            band.Custom = ReplacementIndex < 0 ? null : ReplacementIcons[ReplacementIndex].Icon;
            band.Update();
            CloseIconReplacement();
        }

        private void CloseIconReplacement()
        {
            if (_replacing is null) return;
            _replacing = null;
            Notify(nameof(ReplacementVisibility));
            ReplaceIcon.Requery();
        }

        public sealed class ConditionalIconBand : Bindable
        {
            private readonly ConditionalTools _tools;
            private string _value;
            private int _kind, _comparison;

            internal ConditionalIconBand(ConditionalTools tools, int index, WorksheetConditionalThreshold threshold, WorksheetIconReference? custom)
            {
                _tools = tools;
                Index = index;
                Custom = custom;
                if (threshold.Kind == WorksheetThresholdKind.Maximum)
                    threshold = threshold with { Kind = WorksheetThresholdKind.Percent, Value = 100 };
                _value = threshold.Formula ?? threshold.Value.ToString("G", CultureInfo.CurrentCulture);
                _kind = threshold.Kind switch
                {
                    WorksheetThresholdKind.Percent => 1, WorksheetThresholdKind.Percentile => 2, WorksheetThresholdKind.Formula => 3, _ => 0
                };
                _comparison = threshold.Inclusive ? 0 : 1;
                Edit = new(() => tools.BeginIconReplacement(this), () => tools.CanWrite && tools.CustomIconMode);
                ToggleComparison = new(() => { _comparison = 1 - _comparison; Notify(nameof(ComparisonLabel)); }, () => tools.CanWrite);
            }

            internal int Index { get; }
            internal WorksheetIconReference? Custom { get; set; }
            public WorksCommand Edit { get; }
            public WorksCommand ToggleComparison { get; }
            public string Value { get => _value; set => Set(ref _value, value); }
            public int KindIndex { get => _kind; set { if (value is >= 0 and <= 3) Set(ref _kind, value); } }
            internal int ComparisonIndex => _comparison;
            public string ComparisonLabel => _comparison == 0 ? "≥" : ">";
            public Visibility EditVisibility => UiState.Visible(_tools.CustomIconMode);
            public Visibility BoundaryVisibility => UiState.Visible(Index != 0);
            public Visibility DefaultVisibility => UiState.Visible(Index == 0);
            public string IconLabel => _tools.IconAt(this) is { } icon ? ConditionalIconSetChoice.IconLabel(icon) : "无图标";
            public ImageSource? IconPicture => _tools.IconAt(this) is { } icon ? WorksheetIconImages.Get(icon) : null;
            public string BoundaryName => $"第 {Index + 1} 档阈值";
            public string EditLabel => $"更换第 {Index + 1} 档图标";

            internal void Update()
            {
                Notify(nameof(IconLabel)); Notify(nameof(IconPicture)); Notify(nameof(EditVisibility));
                Edit.Requery();
                ToggleComparison.Requery();
            }
        }
    }
}
