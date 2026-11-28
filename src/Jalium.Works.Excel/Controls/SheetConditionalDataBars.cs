using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private sealed class ConditionalDataBars : Bindable
    {
        private enum Section { Appearance, Limits, Colors }

        private static readonly WorksheetDataBarOptions Legacy = new(Gradient: false, NegativeFillColor: "#C44746", AxisColor: "#62726A");
        private static readonly WorksheetDataBarOptions Initial = new(NegativeFillColor: "#B84C68", AxisColor: "#526B61");
        private bool _loading, _classic, _rightToLeft, _border;
        private Section _section;
        private int _fill = 1, _direction, _axis;
        private string _minimumLength = "0", _maximumLength = "100";
        private BarColor? _editingColor;
        private ImageSource? _preview;

        public ConditionalDataBars()
        {
            Lower = new(upper: false);
            Upper = new(upper: true);
            var positive = new BarColor(this, "正值填充", "正值", "#337E69");
            var border = new BarColor(this, "正值边框", "边框", "#25604E");
            Colors = [
                positive, new(this, "负值填充", "负值", "#B84C68", positive),
                border, new(this, "负值边框", "负框", "#84304D", border), new(this, "零轴颜色", "零轴", "#526B61")
            ];
            Presets = [
                Preset("松绿", "#337E69"), Preset("湖蓝", "#3484A3"), Preset("深蓝", "#315F9D"),
                Preset("琥珀", "#BF742D"), Preset("莓红", "#B84C68"), Preset("石墨", "#384841")
            ];
            CloseColor = new(() => PickColor(null));
            ShowAppearance = new(() => SelectSection(Section.Appearance));
            ShowLimits = new(() => SelectSection(Section.Limits));
            ShowColors = new(() => SelectSection(Section.Colors));
        }

        public BarThreshold Lower { get; }
        public BarThreshold Upper { get; }
        public BarColor[] Colors { get; }
        public BarPreset[] Presets { get; }
        public WorksCommand CloseColor { get; }
        public WorksCommand ShowAppearance { get; }
        public WorksCommand ShowLimits { get; }
        public WorksCommand ShowColors { get; }
        public bool AppearanceCurrent => _section == Section.Appearance;
        public bool LimitsCurrent => _section == Section.Limits;
        public bool ColorsCurrent => _section == Section.Colors;
        public Visibility AppearanceVisibility => UiState.Visible(AppearanceCurrent);
        public Visibility LimitsVisibility => UiState.Visible(LimitsCurrent);
        public Visibility ColorsVisibility => UiState.Visible(ColorsCurrent);
        public ImageSource? Preview { get => _preview; private set => Set(ref _preview, value); }
        public BarColor? EditingColor { get => _editingColor; private set => Set(ref _editingColor, value); }
        public Visibility ColorEditorVisibility => UiState.Visible(EditingColor is not null);
        public int FillIndex { get => _fill; set { if (value is 0 or 1 && Set(ref _fill, value)) Changed(); } }
        public int DirectionIndex { get => _direction; set { if (value is >= 0 and <= 2 && Set(ref _direction, value)) Changed(); } }
        public int AxisIndex { get => _axis; set { if (value is >= 0 and <= 2 && Set(ref _axis, value)) Changed(); } }
        public bool BorderEnabled { get => _border; set { if (Set(ref _border, value)) Changed(); } }
        public string MinimumLength { get => _minimumLength; set { if (Set(ref _minimumLength, value)) Changed(); } }
        public string MaximumLength { get => _maximumLength; set { if (Set(ref _maximumLength, value)) Changed(); } }

        internal void Load(DataBarCondition? bar, bool rightToLeft)
        {
            _loading = true;
            _classic = bar is { Options: null };
            _rightToLeft = rightToLeft;
            var options = bar?.Options ?? (_classic ? Legacy : Initial);
            try
            {
                PickColor(null);
                Lower.Load(bar?.Minimum ?? new(WorksheetThresholdKind.AutomaticMinimum));
                Upper.Load(bar?.Maximum ?? new(WorksheetThresholdKind.AutomaticMaximum));
                FillIndex = options.Gradient ? 1 : 0;
                AxisIndex = (int)options.AxisPosition;
                DirectionIndex = (int)options.Direction;
                BorderEnabled = options.BorderColor is not null;
                MinimumLength = (bar?.MinimumLength ?? 0).ToString(CultureInfo.CurrentCulture);
                MaximumLength = (bar?.MaximumLength ?? 100).ToString(CultureInfo.CurrentCulture);
                Colors[0].Load(bar?.Color);
                Colors[1].Load(options.NegativeFillColor);
                Colors[2].Load(options.BorderColor);
                Colors[3].Load(options.NegativeBorderColor);
                Colors[4].Load(options.AxisColor);
            }
            finally { _loading = false; }
            Changed();
        }

        internal DataBarCondition? Build(bool showValue)
        {
            if (Lower.Build() is not { } low || Upper.Build() is not { } high ||
                low.Kind == high.Kind && low.Value > high.Value ||
                !ReadLengths(out int minimumLength, out int maximumLength) ||
                !TryColors(out var positive, out var options))
                return null;
            return new DataBarCondition(low, high, positive, minimumLength, maximumLength, showValue)
            {
                Options = _classic && options == Legacy && low.Kind != WorksheetThresholdKind.AutomaticMinimum &&
                    high.Kind != WorksheetThresholdKind.AutomaticMaximum ? null : options
            };
        }

        private bool ReadLengths(out int minimum, out int maximum)
        {
            bool minValid = int.TryParse(MinimumLength, out minimum), maxValid = int.TryParse(MaximumLength, out maximum);
            return minValid && maxValid && minimum >= 0 && minimum <= maximum && maximum <= 100;
        }

        private bool TryColors(out string positive, out WorksheetDataBarOptions options)
        {
            string? fill = Colors[0].Rgb;
            string? negative = Colors[1].UsePositive ? null : Colors[1].Rgb;
            string? border = BorderEnabled ? Colors[2].Rgb : null;
            string? negativeBorder = BorderEnabled && !Colors[3].UsePositive ? Colors[3].Rgb : null;
            string? axis = AxisIndex == (int)WorksheetDataBarAxisPosition.None ? "#000000" : Colors[4].Rgb;
            positive = fill ?? Colors[0].Default;
            options = new(FillIndex == 1, (WorksheetDataBarDirection)DirectionIndex, (WorksheetDataBarAxisPosition)AxisIndex,
                negative, border, negativeBorder, axis ?? Colors[4].Default);
            return fill is not null && (Colors[1].UsePositive || negative is not null) && axis is not null &&
                (!BorderEnabled || border is not null && (Colors[3].UsePositive || negativeBorder is not null));
        }

        private bool Visible(BarColor color) =>
            color == Colors[4] ? AxisIndex != (int)WorksheetDataBarAxisPosition.None :
            color != Colors[2] && color != Colors[3] || BorderEnabled;

        private void PickColor(BarColor? color)
        {
            EditingColor = ReferenceEquals(EditingColor, color) ? null : color;
            Notify(nameof(ColorEditorVisibility));
            foreach (var entry in Colors) entry.NotifySelection();
        }

        private BarPreset Preset(string name, string color) =>
            new(name, UiState.Brush(color), new WorksCommand(() => EditingColor?.Select(color)));

        private void SelectSection(Section section)
        {
            if (_section == section) return;
            _section = section;
            Notify(nameof(AppearanceCurrent)); Notify(nameof(LimitsCurrent)); Notify(nameof(ColorsCurrent));
            Notify(nameof(AppearanceVisibility)); Notify(nameof(LimitsVisibility)); Notify(nameof(ColorsVisibility));
        }

        private void Changed()
        {
            if (_loading) return;
            if (EditingColor is { } color && !Visible(color)) PickColor(null);
            foreach (var entry in Colors) entry.NotifyAppearance();
            TryColors(out string positive, out var options);
            if (!ReadLengths(out int min, out int max)) { min = 0; max = 100; }
            Preview = MakePreview(new DataBarCondition(default, default, positive, min, max) { Options = options }, _rightToLeft);
        }

        private static ImageSource MakePreview(DataBarCondition rule, bool rightToLeft)
        {
            const int width = 185, cellHeight = 18;
            var drawing = new DrawingGroup();
            drawing.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, width, cellHeight * 3))));
            int[] samples = [-40, 0, 90];
            for (int index = 0; index < samples.Length; index++)
            {
                var bar = WorkbookCalculation.DrawDataBar(rule, -40, 120, samples[index], rightToLeft);
                double top = cellHeight * index + 3;
                if (bar.End > bar.Start)
                {
                    var fill = WorksheetDataBarBrushes.Fill(bar, UiState.Brush(bar.Color));
                    var pen = bar.BorderColor is { } border ? new Pen(UiState.Brush(border), .85) : null;
                    drawing.Children.Add(new GeometryDrawing(fill, pen,
                        new RectangleGeometry(new Rect(1 + bar.Start * (width - 2), top, (bar.End - bar.Start) * (width - 2), 12))));
                }
                if (bar.Axis is { } axis)
                {
                    double x = 1 + axis * (width - 2);
                    drawing.Children.Add(new GeometryDrawing(null, new Pen(UiState.Brush(bar.AxisColor), .8) { DashStyle = DashStyles.Dash },
                        new LineGeometry(new Point(x, top - 1), new Point(x, top + 13))));
                }
            }
            var image = new DrawingImage(drawing);
            if (image.CanFreeze) image.Freeze();
            return image;
        }

        public sealed class BarColor : Bindable
        {
            private readonly ConditionalDataBars _owner;
            private readonly BarColor? _positive;
            private string _text;
            private bool _usePositive;

            internal BarColor(ConditionalDataBars owner, string name, string label, string color, BarColor? positive = null)
            {
                _owner = owner;
                _positive = positive;
                Name = name;
                Label = label;
                Default = color;
                _text = color;
                Edit = new(() => owner.PickColor(this));
            }

            public string Name { get; }
            public string Label { get; }
            public WorksCommand Edit { get; }
            public bool IsCurrent => ReferenceEquals(_owner.EditingColor, this);
            public Visibility Visibility => UiState.Visible(_owner.Visible(this));
            public Visibility ShareVisibility => UiState.Visible(_positive is not null);
            public string ShareLabel => _positive is null ? "" : $"沿用{_positive.Name}";
            public Brush Brush => UiState.Brush((UsePositive ? _positive?.Rgb : Rgb) ?? Default);
            public string Text { get => _text; set { if (Set(ref _text, value)) _owner.Changed(); } }
            public bool UsePositive
            {
                get => _usePositive;
                set { if (_positive is not null && Set(ref _usePositive, value)) _owner.Changed(); }
            }
            public bool CanEdit => !UsePositive;
            internal string Default { get; }
            internal string? Rgb => Text is { } text && WorksheetConditionalFormats.IsColor(text) ? text.ToUpperInvariant() : null;

            internal void Load(string? value)
            {
                Text = value ?? Default;
                UsePositive = value is null;
            }

            internal void Select(string value) { Text = value; UsePositive = false; }
            internal void NotifySelection() => Notify(nameof(IsCurrent));
            internal void NotifyAppearance() { Notify(nameof(Brush)); Notify(nameof(Visibility)); Notify(nameof(CanEdit)); }
        }

        public sealed record BarPreset(string Name, Brush Brush, WorksCommand Pick);
    }

    private sealed class BarThreshold(bool upper) : Bindable
    {
        private static readonly string[] LowChoices = ["自动", "最小值", "数值", "百分比", "百分位", "公式"];
        private static readonly string[] HighChoices = ["自动", "最大值", "数值", "百分比", "百分位", "公式"];
        private int _choice;
        private string _text = "";

        public string Label => upper ? "上限" : "下限";
        public string[] Choices => upper ? HighChoices : LowChoices;
        public string Prompt => Choice == 5 ? "=$B$1" : Choice is 3 or 4 ? "0–100" : Label + "数值";
        public Visibility ValueVisibility => UiState.Visible(Choice >= 2);
        public string Text { get => _text; set => Set(ref _text, value); }
        public int Choice
        {
            get => _choice;
            set
            {
                if (value < 0 || value >= Choices.Length || !Set(ref _choice, value)) return;
                Notify(nameof(Prompt)); Notify(nameof(ValueVisibility));
            }
        }

        internal void Load(WorksheetConditionalThreshold threshold)
        {
            Choice = threshold.Kind switch
            {
                WorksheetThresholdKind.Minimum or WorksheetThresholdKind.Maximum => 1,
                WorksheetThresholdKind.Number => 2, WorksheetThresholdKind.Percent => 3,
                WorksheetThresholdKind.Percentile => 4, WorksheetThresholdKind.Formula => 5,
                _ => 0
            };
            Text = threshold.Formula ?? (Choice >= 2 ? threshold.Value.ToString("G", CultureInfo.CurrentCulture) : "");
        }

        internal WorksheetConditionalThreshold? Build()
        {
            var kind = Choice switch
            {
                0 => upper ? WorksheetThresholdKind.AutomaticMaximum : WorksheetThresholdKind.AutomaticMinimum,
                1 => upper ? WorksheetThresholdKind.Maximum : WorksheetThresholdKind.Minimum,
                2 => WorksheetThresholdKind.Number,
                3 => WorksheetThresholdKind.Percent,
                4 => WorksheetThresholdKind.Percentile,
                _ => WorksheetThresholdKind.Formula
            };
            if (Choice < 2) return new(kind);
            if (kind == WorksheetThresholdKind.Formula)
                return WorksheetConditionalFormats.ValidThresholdFormula(Text.Trim())
                    ? new WorksheetConditionalThreshold(kind) { Formula = Text.Trim() } : null;
            return ConditionalTools.ParseNumber(Text, out double number) && (Choice == 2 || number is >= 0 and <= 100)
                ? new(kind, number) : null;
        }
    }
}
