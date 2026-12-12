using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Media;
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
    public static readonly DependencyProperty NumberingStylesProperty = DependencyProperty.Register(nameof(NumberingStyles), typeof(IReadOnlyList<TextNamedNumberingStyle>),
        typeof(WordStyleInspector), new PropertyMetadata(null, (owner, _) => ((WordStyleInspector)owner)._state.UpdateNumberingChoices()));
    public static readonly DependencyProperty CanModifyProperty = DependencyProperty.Register(nameof(CanModify), typeof(bool),
        typeof(WordStyleInspector), new PropertyMetadata(false, (owner, _) => ((WordStyleInspector)owner)._state.RefreshCommands()));
    public static readonly DependencyProperty HasTextSelectionProperty = DependencyProperty.Register(nameof(HasTextSelection), typeof(bool),
        typeof(WordStyleInspector), new PropertyMetadata(false, (owner, _) => ((WordStyleInspector)owner)._state.UpdateParagraph()));

    public TextStyleSheet? Styles { get => GetValue(StylesProperty) as TextStyleSheet; set => SetValue(StylesProperty, value); }
    public TextParagraph? Paragraph { get => GetValue(ParagraphProperty) as TextParagraph; set => SetValue(ParagraphProperty, value); }
    public IReadOnlyList<TextNamedNumberingStyle>? NumberingStyles
    {
        get => GetValue(NumberingStylesProperty) as IReadOnlyList<TextNamedNumberingStyle>;
        set => SetValue(NumberingStylesProperty, value);
    }
    public bool CanModify { get => (bool)GetValue(CanModifyProperty)!; set => SetValue(CanModifyProperty, value); }
    public bool HasTextSelection { get => (bool)GetValue(HasTextSelectionProperty)!; set => SetValue(HasTextSelectionProperty, value); }

    public event EventHandler? Dismissed;
    public event EventHandler<TextParagraphStyle>? SaveRequested;
    public event EventHandler<string>? ApplyRequested;
    public event EventHandler<TextCharacterStyle>? CharacterSaveRequested;
    public event EventHandler<string?>? CharacterApplyRequested;
    public event EventHandler<TextTheme>? ThemeSaveRequested;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_StyleInspectorSurface") is FrameworkElement surface) surface.DataContext = _state;
    }

    internal string Status { set => _state.Status = value; }
    internal void SelectParagraphStyle() => _state.SelectParagraphStyle();

    private sealed class StyleState : Bindable
    {
        private enum Catalog { Paragraph, Character, Theme }
        private sealed record Entry(string Id, string Name, string? BasedOn, TextStyleProperties? Properties,
            string? Linked = null, Guid? NumberingListId = null);

        private static readonly (string Role, string Label)[] ThemeColors =
        [
            ("text1", "文字 1"), ("background1", "背景 1"), ("text2", "文字 2"), ("background2", "背景 2"),
            ("accent1", "强调色 1"), ("accent2", "强调色 2"), ("accent3", "强调色 3"), ("accent4", "强调色 4"),
            ("accent5", "强调色 5"), ("accent6", "强调色 6"), ("hyperlink", "超链接"), ("followedHyperlink", "已访问链接"),
            ("dark1", "深色 1"), ("light1", "浅色 1"), ("dark2", "深色 2"), ("light2", "浅色 2")
        ];
        private readonly WordStyleInspector _owner;
        private Entry[] _styles = [], _bases = [];
        private TextCharacterStyle[] _links = [];
        private (Guid? ListId, string Name)[] _numberingChoices = [];
        private int _numberingIndex;
        private Entry? _editing;
        private Catalog _catalog;
        private string? _saveId;
        private bool _loading;
        private int _selected = -1, _baseIndex, _alignment, _direction, _underline, _bold, _italic, _linkIndex, _fontOrigin, _colorOrigin;
        private string _name = "", _font = "", _size = "", _color = "", _before = "", _after = "", _status = "";
        private TextTheme? _loadedTheme;
        private TextTheme _theme = TextTheme.CreateDefault();
        private int _paletteIndex = 4;
        private string _paletteHex = "", _themeName = "", _majorLatin = "", _minorLatin = "", _majorEast = "", _minorEast = "";

        internal StyleState(WordStyleInspector owner)
        {
            _owner = owner;
            Close = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            New = new(() => Load(null), () => Editable && _styles.Length < TextStyleResolver.MaximumStyles);
            Save = new(() => { if (IsTheme) PublishTheme(); else Publish(); },
                () => Editable && !string.IsNullOrWhiteSpace(IsTheme ? ThemeName : Name));
            Apply = new(() =>
            {
                if (IsCharacter) owner.CharacterApplyRequested?.Invoke(owner, _editing!.Id);
                else owner.ApplyRequested?.Invoke(owner, _editing!.Id);
            }, () => Editable && _editing is not null && (IsCharacter ? owner.HasTextSelection : owner.Paragraph is not null));
            ClearCharacter = new(() => owner.CharacterApplyRequested?.Invoke(owner, null), () => Editable && owner.HasTextSelection);
            SelectCatalog = new(value =>
            {
                if (value is not string requested || !Enum.TryParse<Catalog>(requested, out var catalog) || _catalog == catalog) return;
                _catalog = catalog;
                _editing = null;
                ReadCatalog();
                Notify(nameof(IsParagraph)); Notify(nameof(IsCharacter)); Notify(nameof(IsTheme));
                Notify(nameof(StyleFields)); Notify(nameof(ParagraphFields)); Notify(nameof(ThemeFields)); Notify(nameof(CharacterFields));
                Notify(nameof(ApplyLabel)); Notify(nameof(SaveLabel));
                RefreshCommands();
            });
            LoadTheme();
        }

        public WorksCommand Close { get; }
        public WorksCommand New { get; }
        public WorksCommand Save { get; }
        public WorksCommand Apply { get; }
        public WorksCommand ClearCharacter { get; }
        public WorksCommand SelectCatalog { get; }
        public bool Editable => _owner.CanModify;
        public bool ReadOnly => !Editable;
        public bool IsParagraph => _catalog == Catalog.Paragraph;
        public bool IsCharacter => _catalog == Catalog.Character;
        public bool IsTheme => _catalog == Catalog.Theme;
        public Visibility StyleFields => UiState.Visible(!IsTheme);
        public Visibility ParagraphFields => UiState.Visible(IsParagraph);
        public Visibility CharacterFields => UiState.Visible(IsCharacter);
        public Visibility ThemeFields => UiState.Visible(IsTheme);
        public string ApplyLabel => IsCharacter ? "应用到选区" : "应用到段落";
        public string SaveLabel => IsTheme ? "保存主题" : "保存样式";
        public string[] StyleNames { get; private set; } = [];
        public string[] BaseNames { get; private set; } = [];
        public string[] LinkNames { get; private set; } = [];
        public string[] NumberingNames { get; private set; } = [];
        public int NumberingIndex
        {
            get => _numberingIndex;
            set { if ((uint)value < (uint)_numberingChoices.Length) Set(ref _numberingIndex, value); }
        }
        public string[] FontOrigins { get; } = ["直接指定或继承", "主题标题字体", "主题正文字体"];
        public string[] ColorOrigins { get; } = ["直接指定或继承", .. ThemeColors.Select(item => item.Label)];
        public string[] PaletteSlots { get; } = ["深色 1", "浅色 1", "深色 2", "浅色 2", "强调色 1", "强调色 2", "强调色 3", "强调色 4",
            "强调色 5", "强调色 6", "超链接", "已访问链接"];
        public string[] Alignments { get; } = ["继承", "左对齐", "居中", "右对齐", "两端对齐", "对齐行首", "对齐行尾"];
        public string[] Directions { get; } = ["继承", "从左到右", "从右到左"];
        public string[] FormatOptions { get; } = ["继承", "启用", "关闭"];
        public string Name { get => _name; set { if (Set(ref _name, value)) Save.Requery(); } }
        public string Font { get => _font; set => Set(ref _font, value); }
        public string Size { get => _size; set => Set(ref _size, value); }
        public string Color { get => _color; set => Set(ref _color, value); }
        public string SpaceBefore { get => _before; set => Set(ref _before, value); }
        public string SpaceAfter { get => _after; set => Set(ref _after, value); }
        public string Status { get => _status; set => Set(ref _status, value); }
        public int AlignmentIndex { get => _alignment; set => Set(ref _alignment, value); }
        public int DirectionIndex { get => _direction; set => Set(ref _direction, value); }
        public int UnderlineIndex { get => _underline; set => Set(ref _underline, value); }
        public int LinkedIndex { get => _linkIndex; set { if (value >= 0 && value <= _links.Length) Set(ref _linkIndex, value); } }
        public int FontOrigin { get => _fontOrigin; set { if (value is >= 0 and <= 2) Set(ref _fontOrigin, value); } }
        public int ColorOrigin { get => _colorOrigin; set { if (value >= 0 && value <= ThemeColors.Length) Set(ref _colorOrigin, value); } }
        public int BoldIndex { get => _bold; set { if (value is >= 0 and <= 2) Set(ref _bold, value); } }
        public int ItalicIndex { get => _italic; set { if (value is >= 0 and <= 2) Set(ref _italic, value); } }
        public string EditorTitle => _editing is null ? "新建样式" : "编辑样式";
        public string ThemeName { get => _themeName; set { if (Set(ref _themeName, value)) Save.Requery(); } }
        public string MajorLatin { get => _majorLatin; set => Set(ref _majorLatin, value); }
        public string MinorLatin { get => _minorLatin; set => Set(ref _minorLatin, value); }
        public string MajorEast { get => _majorEast; set => Set(ref _majorEast, value); }
        public string MinorEast { get => _minorEast; set => Set(ref _minorEast, value); }
        public string PaletteHex { get => _paletteHex; set { if (Set(ref _paletteHex, value)) Notify(nameof(PaletteBrush)); } }
        public Brush PaletteBrush => TextStyleResolver.ValidColor(PaletteHex) ? UiState.Brush(PaletteHex) : Brushes.Transparent;
        public int PaletteIndex
        {
            get => _paletteIndex;
            set
            {
                if (value < 0 || value >= PaletteSlots.Length || value == _paletteIndex) return;
                if (TextStyleResolver.ValidColor(PaletteHex))
                    _theme = _theme with { Colors = _theme.Colors.SetItem(SlideDesignProjection.ColorSlots[_paletteIndex], PaletteHex.ToUpperInvariant()) };
                Set(ref _paletteIndex, value);
                PaletteHex = _theme.Colors[SlideDesignProjection.ColorSlots[value]];
            }
        }

        public string CurrentParagraph
        {
            get
            {
                if (IsCharacter) return _owner.HasTextSelection ? "正文已有选区" : "在正文中选择文字以应用样式。";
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
                    ? IsCharacter ? resolver.ApplyTheme(resolver.ResolveCharacter(_bases[BaseIndex - 1].Id)) : resolver.Resolve(_bases[BaseIndex - 1].Id)
                    : _owner.Styles?.Defaults is { } defaults ? resolver.ApplyTheme(defaults) : null;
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
            _styles = _owner.Styles is not { } sheet ? [] : IsCharacter
                ? sheet.CharacterStyles.Select(item => new Entry(item.Id, item.Name, item.BasedOn, item.Properties)).ToArray()
                : sheet.ParagraphStyles.Select(item => new Entry(item.Id, item.Name, item.BasedOn, item.Properties,
                    item.LinkedCharacterStyleId, item.NumberingListId)).ToArray();
            _loading = true;
            StyleNames = _styles.Select(style => style.Name).ToArray();
            Notify(nameof(StyleNames));
            _loading = false;
            int index = Array.FindIndex(_styles, style => style.Id == selected);
            if (index < 0) SelectParagraphStyle();
            else Load(_styles[index]);
            if (_owner.Styles is null || _loadedTheme != _owner.Styles.Theme) LoadTheme();
            UpdateParagraph();
        }

        internal void SelectParagraphStyle()
        {
            string? requested = IsCharacter ? _owner.Styles?.DefaultCharacterStyleId :
                _owner.Paragraph is { } paragraph ? new TextStyleResolver(_owner.Styles).StyleFor(paragraph) : _owner.Styles?.DefaultStyleId;
            Load(_styles.FirstOrDefault(style => style.Id == requested) ?? _styles.FirstOrDefault());
        }

        internal void UpdateParagraph()
        {
            Notify(nameof(CurrentParagraph));
            UpdateNumberingChoices();
            Apply.Requery();
            ClearCharacter.Requery();
        }

        private Guid? SelectedNumbering => (uint)NumberingIndex < (uint)_numberingChoices.Length ? _numberingChoices[NumberingIndex].ListId : null;

        internal void UpdateNumberingChoices() => LoadNumberingChoices(SelectedNumbering);

        private void LoadNumberingChoices(Guid? selected)
        {
            if (!IsParagraph) return;
            var choices = new List<(Guid? ListId, string Name)> { (null, "继承基样式"), (Guid.Empty, "不编号") };
            var seen = new HashSet<Guid>();
            foreach (var style in _owner.NumberingStyles ?? [])
                if (seen.Add(style.ListId)) choices.Add((style.ListId, style.Name));
            if (_owner.Paragraph?.Numbering is { } current && seen.Add(current.ListId))
                choices.Add((current.ListId, "当前段落的编号序列"));
            if (selected is { } list && list != Guid.Empty && seen.Add(list))
                choices.Add((list, "本样式的编号序列"));
            bool changed = !_numberingChoices.SequenceEqual(choices);
            if (changed)
            {
                _numberingChoices = choices.ToArray();
                NumberingNames = _numberingChoices.Select(item => item.Name).ToArray();
                Notify(nameof(NumberingNames));
            }
            int index = Array.FindIndex(_numberingChoices, item => item.ListId == selected);
            if (changed && index == NumberingIndex) Notify(nameof(NumberingIndex));
            else NumberingIndex = index;
        }

        internal void RefreshCommands()
        {
            Notify(nameof(Editable)); Notify(nameof(ReadOnly));
            New.Requery(); Save.Requery(); Apply.Requery(); ClearCharacter.Requery();
        }

        private void Load(Entry? style)
        {
            _loading = true;
            _editing = style;
            Selected = Array.IndexOf(_styles, style);
            _bases = _styles.Where(item => item.Id != style?.Id).ToArray();
            BaseNames = ["文档默认设置", .. _bases.Select(item => item.Name)];
            Notify(nameof(BaseNames));
            BaseIndex = Array.FindIndex(_bases, item => item.Id == style?.BasedOn) + 1;
            var taken = _owner.Styles?.ParagraphStyles.Where(item => item.Id != style?.Id).Select(item => item.LinkedCharacterStyleId)
                .OfType<string>().ToHashSet(StringComparer.Ordinal);
            _links = _owner.Styles?.CharacterStyles.Where(item => taken?.Contains(item.Id) != true).ToArray() ?? [];
            LinkNames = ["无关联字符样式", .. _links.Select(item => item.Name)];
            Notify(nameof(LinkNames));
            LinkedIndex = Array.FindIndex(_links, item => item.Id == style?.Linked) + 1;
            LoadNumberingChoices(style?.NumberingListId);
            var format = style?.Properties;
            Name = style?.Name ?? "";
            Font = FontName(format) ?? "";
            FontOrigin = FontKind(format);
            Size = Show(format?.PointSize);
            Color = format?.Color ?? "";
            ColorOrigin = Array.FindIndex(ThemeColors, item => item.Role == format?.ThemeColor?.Slot) + 1;
            SpaceBefore = Show(format?.ParagraphLayout?.SpaceBefore ?? format?.SpaceBefore);
            SpaceAfter = Show(format?.ParagraphLayout?.SpaceAfter ?? format?.SpaceAfter);
            AlignmentIndex = format?.Alignment is { } alignment ? (int)alignment + 1 : 0;
            DirectionIndex = format?.ParagraphLayout?.RightToLeft switch { true => 2, false => 1, null => 0 };
            UnderlineIndex = FormatIndex(format?.Underline);
            BoldIndex = FormatIndex(format?.Bold);
            ItalicIndex = FormatIndex(format?.Italic);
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
            string? font = Blank(Font);
            var scriptFonts = old?.Fonts;
            if (FontOrigin != FontKind(old) || font != FontName(old))
            {
                bool major = FontOrigin == 1;
                scriptFonts = FontOrigin == 0 ? null : new(
                    new(font, major ? TextThemeFontRole.MajorLatin : TextThemeFontRole.MinorLatin),
                    new(ThemeRole: major ? TextThemeFontRole.MajorEastAsian : TextThemeFontRole.MinorEastAsian),
                    new(ThemeRole: major ? TextThemeFontRole.MajorComplexScript : TextThemeFontRole.MinorComplexScript));
                if (scriptFonts is not null) font = null;
            }
            else font = old?.Font;
            var color = ColorOrigin > 0 ? ThemeColors[ColorOrigin - 1].Role : null;
            var themeColor = color is null ? null : color == old?.ThemeColor?.Slot ? old?.ThemeColor : new TextThemeColor(color);
            var paragraphLayout = IsParagraph ? (old?.ParagraphLayout ?? TextParagraphLayout.Empty) with
            {
                SpaceBefore = null, SpaceAfter = null,
                RightToLeft = DirectionIndex switch { 2 => true, 1 => false, _ => null }
            } : null;
            var props = new TextStyleProperties(font, points, Blank(Color)?.ToUpperInvariant(),
                FormatFlag(BoldIndex), FormatFlag(ItalicIndex), FormatFlag(UnderlineIndex),
                IsParagraph && AlignmentIndex >= 1 && AlignmentIndex < Alignments.Length ? (ParagraphAlignment)(AlignmentIndex - 1) : null,
                IsParagraph ? before : null, IsParagraph ? after : null, old?.OutlineLevel)
            {
                Fonts = scriptFonts, ThemeColor = themeColor,
                Pagination = old?.Pagination,
                ParagraphLayout = paragraphLayout == TextParagraphLayout.Empty ? null : paragraphLayout
            };
            string name = Name.Trim();
            if (!TextStyleResolver.ValidName(name) || !TextStyleResolver.ValidProperties(props))
            {
                Status = "字号为 1–400 磅，间距为非负数，颜色使用 #RRGGBB。";
                return;
            }
            string id = _editing?.Id ?? "JaliumStyle" + Guid.NewGuid().ToString("N");
            var basedOn = BaseIndex > 0 && BaseIndex <= _bases.Length ? _bases[BaseIndex - 1].Id : null;
            var properties = props == new TextStyleProperties() ? null : props;
            _saveId = id;
            try
            {
                if (IsCharacter) _owner.CharacterSaveRequested?.Invoke(_owner, new(id, name, basedOn, properties));
                else _owner.SaveRequested?.Invoke(_owner, new(id, name, basedOn, properties)
                    {
                        LinkedCharacterStyleId = LinkedIndex > 0 && LinkedIndex <= _links.Length ? _links[LinkedIndex - 1].Id : null,
                        NumberingListId = SelectedNumbering
                    });
            }
            finally { _saveId = null; }

            static bool OptionalNumber(string value, out double? number)
            {
                number = null;
                if (string.IsNullOrWhiteSpace(value)) return true;
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out var parsed)) return false;
                number = parsed;
                return true;
            }
        }

        private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        private static int FormatIndex(bool? value) => value is true ? 1 : value is false ? 2 : 0;
        private static bool? FormatFlag(int index) => index switch { 1 => true, 2 => false, _ => null };
        private static string? FontName(TextStyleProperties? style) => style?.Font ?? style?.Fonts?.Latin?.Family;
        private static int FontKind(TextStyleProperties? style) => style?.Fonts?.Latin?.ThemeRole switch
        {
            TextThemeFontRole.MajorLatin or TextThemeFontRole.MajorEastAsian or TextThemeFontRole.MajorComplexScript => 1,
            TextThemeFontRole.MinorLatin or TextThemeFontRole.MinorEastAsian or TextThemeFontRole.MinorComplexScript => 2, _ => 0
        };

        private void LoadTheme()
        {
            _loadedTheme = _owner.Styles?.Theme;
            _theme = _loadedTheme ?? TextTheme.CreateDefault();
            ThemeName = _theme.Name;
            PaletteHex = _theme.Colors[SlideDesignProjection.ColorSlots[PaletteIndex]];
            MajorLatin = _theme.MajorFonts.Latin ?? "";
            MinorLatin = _theme.MinorFonts.Latin ?? "";
            MajorEast = _theme.MajorFonts.EastAsian ?? "";
            MinorEast = _theme.MinorFonts.EastAsian ?? "";
        }

        private void PublishTheme()
        {
            if (!TextStyleResolver.ValidColor(PaletteHex.Trim()))
            {
                Status = "请输入 #RRGGBB 格式的颜色。";
                return;
            }
            var updated = _theme with
            {
                Name = ThemeName.Trim(),
                Colors = _theme.Colors.SetItem(SlideDesignProjection.ColorSlots[PaletteIndex], PaletteHex.Trim().ToUpperInvariant()),
                MajorFonts = _theme.MajorFonts with { Latin = Blank(MajorLatin), EastAsian = Blank(MajorEast) },
                MinorFonts = _theme.MinorFonts with { Latin = Blank(MinorLatin), EastAsian = Blank(MinorEast) }
            };
            if (!updated.IsValid)
            {
                Status = "请检查主题名称和字体名称。";
                return;
            }
            _owner.ThemeSaveRequested?.Invoke(_owner, updated);
        }
    }
}
