using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

/// <summary>A lookless style catalog and inspector. Hosts submit the requested styles through their document session.</summary>
public sealed class WordStyleInspector : Control
{
    private readonly StyleState _state;

    static WordStyleInspector() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordStyleInspector), new FrameworkPropertyMetadata(typeof(WordStyleInspector)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(StyleState))]
    public WordStyleInspector() => _state = new(this);

    public static readonly DependencyProperty StylesProperty = DependencyProperty.Register(nameof(Styles), typeof(TextStyleSheet),
        typeof(WordStyleInspector), new PropertyMetadata(null, (owner, _) => ((WordStyleInspector)owner)._state.ReadCatalog()));
    public static readonly DependencyProperty ParagraphProperty = DependencyProperty.Register(nameof(Paragraph), typeof(TextParagraph),
        typeof(WordStyleInspector), new PropertyMetadata(null, (owner, _) => ((WordStyleInspector)owner)._state.UpdateParagraph()));
    public static readonly DependencyProperty CanModifyProperty = DependencyProperty.Register(nameof(CanModify), typeof(bool),
        typeof(WordStyleInspector), new PropertyMetadata(false, (owner, _) => ((WordStyleInspector)owner)._state.RefreshCommands()));

    public TextStyleSheet? Styles { get => GetValue(StylesProperty) as TextStyleSheet; set => SetValue(StylesProperty, value); }
    public TextParagraph? Paragraph { get => GetValue(ParagraphProperty) as TextParagraph; set => SetValue(ParagraphProperty, value); }
    public bool CanModify { get => (bool)GetValue(CanModifyProperty)!; set => SetValue(CanModifyProperty, value); }

    public event EventHandler? Dismissed;
    public event EventHandler<TextParagraphStyle>? SaveRequested;
    public event EventHandler<string>? ApplyRequested;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_StyleInspectorSurface") is FrameworkElement surface) surface.DataContext = _state;
    }

    internal string Status { set => _state.Status = value; }
    internal void SelectParagraphStyle() => _state.SelectParagraphStyle();

    private sealed class StyleState : Bindable
    {
        private readonly WordStyleInspector _owner;
        private TextParagraphStyle[] _styles = [];
        private TextParagraphStyle[] _bases = [];
        private TextParagraphStyle? _editing;
        private string? _saveId;
        private bool _loading;
        private int _selected = -1, _baseIndex, _alignment, _underline;
        private bool _bold, _italic;
        private string _name = "", _font = "", _size = "", _color = "", _before = "", _after = "", _status = "";

        internal StyleState(WordStyleInspector owner)
        {
            _owner = owner;
            Close = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            New = new(() => Load(null), () => Editable && _styles.Length < TextStyleResolver.MaximumStyles);
            Save = new(Publish, () => Editable && !string.IsNullOrWhiteSpace(Name));
            Apply = new(() => owner.ApplyRequested?.Invoke(owner, _editing!.Id),
                () => Editable && _editing is not null && owner.Paragraph is not null);
        }

        public WorksCommand Close { get; }
        public WorksCommand New { get; }
        public WorksCommand Save { get; }
        public WorksCommand Apply { get; }
        public bool Editable => _owner.CanModify;
        public bool ReadOnly => !Editable;
        public string[] StyleNames { get; private set; } = [];
        public string[] BaseNames { get; private set; } = [];
        public string[] Alignments { get; } = ["继承", "左对齐", "居中", "右对齐", "两端对齐"];
        public string[] UnderlineOptions { get; } = ["继承", "显示", "关闭"];
        public string Name { get => _name; set { if (Set(ref _name, value)) Save.Requery(); } }
        public string Font { get => _font; set => Set(ref _font, value); }
        public string Size { get => _size; set => Set(ref _size, value); }
        public string Color { get => _color; set => Set(ref _color, value); }
        public string SpaceBefore { get => _before; set => Set(ref _before, value); }
        public string SpaceAfter { get => _after; set => Set(ref _after, value); }
        public string Status { get => _status; set => Set(ref _status, value); }
        public int AlignmentIndex { get => _alignment; set => Set(ref _alignment, value); }
        public int UnderlineIndex { get => _underline; set => Set(ref _underline, value); }
        public bool ToggleBold { get => _bold; set => Set(ref _bold, value); }
        public bool ToggleItalic { get => _italic; set => Set(ref _italic, value); }
        public string EditorTitle => _editing is null ? "新建样式" : "编辑样式";

        public string CurrentParagraph
        {
            get
            {
                if (_owner.Paragraph is not { } paragraph) return "在正文中放置光标以应用样式。";
                string? id = new TextStyleResolver(_owner.Styles).StyleFor(paragraph);
                return $"当前段落 · {_styles.FirstOrDefault(style => style.Id == id)?.Name ?? "文档默认样式"}";
            }
        }

        public string BaseAppearance
        {
            get
            {
                var resolver = new TextStyleResolver(_owner.Styles);
                var baseStyle = BaseIndex > 0 && BaseIndex <= _bases.Length
                    ? resolver.Resolve(_bases[BaseIndex - 1].Id) : _owner.Styles?.Defaults;
                return $"继承格式 · {baseStyle?.Font ?? "文档字体"} · {(baseStyle?.PointSize is { } points ? $"{points:0.##} 磅" : "文档字号")}";
            }
        }

        public int Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value) || _loading || (uint)value >= (uint)_styles.Length) return;
                Load(_styles[value]);
            }
        }

        public int BaseIndex
        {
            get => _baseIndex;
            set { if (Set(ref _baseIndex, value)) Notify(nameof(BaseAppearance)); }
        }

        internal void ReadCatalog()
        {
            string? selected = _saveId ?? _editing?.Id;
            _styles = _owner.Styles?.ParagraphStyles.ToArray() ?? [];
            _loading = true;
            StyleNames = _styles.Select(style => style.Name).ToArray();
            Notify(nameof(StyleNames));
            _loading = false;
            int index = Array.FindIndex(_styles, style => style.Id == selected);
            if (index < 0) SelectParagraphStyle();
            else Load(_styles[index]);
            UpdateParagraph();
        }

        internal void SelectParagraphStyle()
        {
            string? requested = _owner.Paragraph is { } paragraph ? new TextStyleResolver(_owner.Styles).StyleFor(paragraph) :
                _owner.Styles?.DefaultStyleId;
            Load(_styles.FirstOrDefault(style => style.Id == requested) ?? _styles.FirstOrDefault());
        }

        internal void UpdateParagraph()
        {
            Notify(nameof(CurrentParagraph));
            Apply.Requery();
        }

        internal void RefreshCommands()
        {
            Notify(nameof(Editable)); Notify(nameof(ReadOnly));
            New.Requery(); Save.Requery(); Apply.Requery();
        }

        private void Load(TextParagraphStyle? style)
        {
            _loading = true;
            _editing = style;
            Selected = Array.IndexOf(_styles, style);
            _bases = _styles.Where(item => item.Id != style?.Id).ToArray();
            BaseNames = ["文档默认设置", .. _bases.Select(item => item.Name)];
            Notify(nameof(BaseNames));
            BaseIndex = Array.FindIndex(_bases, item => item.Id == style?.BasedOn) + 1;
            var format = style?.Properties;
            Name = style?.Name ?? "";
            Font = format?.Font ?? "";
            Size = Show(format?.PointSize);
            Color = format?.Color ?? "";
            SpaceBefore = Show(format?.SpaceBefore);
            SpaceAfter = Show(format?.SpaceAfter);
            AlignmentIndex = format?.Alignment is { } alignment ? (int)alignment + 1 : 0;
            UnderlineIndex = format?.Underline is true ? 1 : format?.Underline is false ? 2 : 0;
            ToggleBold = format?.Bold == true;
            ToggleItalic = format?.Italic == true;
            Status = "";
            _loading = false;
            Notify(nameof(EditorTitle)); Notify(nameof(BaseAppearance));
            RefreshCommands();

            static string Show(double? value) => value?.ToString("0.##", CultureInfo.CurrentCulture) ?? "";
        }

        private void Publish()
        {
            if (!OptionalNumber(Size, out var points) || !OptionalNumber(SpaceBefore, out var before) ||
                !OptionalNumber(SpaceAfter, out var after))
            {
                Status = "请输入有效的字号和段间距，留空可继承。";
                return;
            }
            var old = _editing?.Properties;
            var props = new TextStyleProperties(Blank(Font), points, Blank(Color)?.ToUpperInvariant(),
                ToggleBold ? true : old?.Bold == false ? false : null,
                ToggleItalic ? true : old?.Italic == false ? false : null,
                UnderlineIndex switch { 1 => true, 2 => false, _ => null },
                AlignmentIndex is >= 1 and <= 4 ? (ParagraphAlignment)(AlignmentIndex - 1) : null,
                before, after, old?.OutlineLevel);
            string name = Name.Trim();
            if (!TextStyleResolver.ValidName(name) || !TextStyleResolver.ValidProperties(props))
            {
                Status = "字号为 1–400 磅，间距为非负数，颜色使用 #RRGGBB。";
                return;
            }
            string id = _editing?.Id ?? "JaliumStyle" + Guid.NewGuid().ToString("N");
            var style = new TextParagraphStyle(id, name, BaseIndex > 0 && BaseIndex <= _bases.Length ? _bases[BaseIndex - 1].Id : null,
                props == new TextStyleProperties() ? null : props);
            _saveId = id;
            try { _owner.SaveRequested?.Invoke(_owner, style); }
            finally { _saveId = null; }

            static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            static bool OptionalNumber(string value, out double? number)
            {
                number = null;
                if (string.IsNullOrWhiteSpace(value)) return true;
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out var parsed)) return false;
                number = parsed;
                return true;
            }
        }
    }
}
