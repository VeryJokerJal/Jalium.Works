using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed partial class DesignTools
    {
        internal sealed class PlaceholderLayoutTools : Bindable
        {
            private readonly DesignTools _design;
            private PresentationDesign? _presentation;
            private SlideMasterDesign? _master;
            private SlideLayoutDesign? _layout;
            private int _target = -1, _level = 1, _anchor, _wrap, _fit, _direction, _columnOrder, _alignment, _bullet, _spacingMode;
            private bool _open, _useLayout, _characterPage;
            private int _bold, _italic, _underline;
            private string _pointSize = "", _latinFont = "", _eastAsianFont = "", _fontColor = "";
            private string _leftInset = "", _topInset = "", _rightInset = "", _bottomInset = "", _columns = "", _gap = "";
            private string _leftIndent = "", _rightIndent = "", _firstIndent = "", _before = "", _after = "", _lineSpacing = "";

            internal PlaceholderLayoutTools(DesignTools design)
            {
                _design = design;
                ListMarker = new(_design._owner, () => _open && CanEdit && Target >= 0 && IsPicture, message => _design.Status = message);
                Toggle = new(TogglePanel, () => _design.Master is not null);
                Master = new(() => SelectScope(useLayout: false));
                Layout = new(() => SelectScope(useLayout: true), () => _design.Layout is not null);
                Apply = new(Commit, () => _open && CanEdit && Target >= 0);
                ParagraphPage = new(() => SelectPage(characters: false));
                CharacterPage = new(() => SelectPage(characters: true));
            }

            private ImmutableArray<SlidePlaceholderDefinition> Definitions =>
                (_useLayout ? _layout?.Placeholders : _master?.Placeholders) ?? [];

            private SlidePlaceholderDefinition? Definition => (uint)_target < (uint)Definitions.Length ? Definitions[_target] : null;
            private int MasterStyle => _useLayout ? -1 : _target - Definitions.Length;
            private SlidePlaceholderFormatting? Formatting => Definition?.Formatting ?? (MasterStyle switch
            {
                0 => _master?.TitleStyle, 1 => _master?.BodyStyle, 2 => _master?.OtherStyle,
                3 => new SlidePlaceholderFormatting { Paragraphs = _presentation?.DefaultParagraphs },
                _ => null
            });

            public bool CanEdit => _design.CanEdit;
            public bool IsReadOnly => !CanEdit;
            public bool IsOpen => _open;
            public bool IsMaster => !_useLayout;
            public bool IsLayout => _useLayout;
            public Visibility PanelVisibility => UiState.Visible(_open);
            public Visibility TargetVisibility => UiState.Visible(Target >= 0);
            public Visibility EmptyVisibility => UiState.Visible(Target < 0);
            public Visibility BodyVisibility => UiState.Visible(Definition is not null);
            public bool EditingCharacters => _characterPage;
            public bool EditingParagraph => !_characterPage;
            public Visibility ParagraphVisibility => UiState.Visible(!_characterPage);
            public Visibility FontVisibility => UiState.Visible(_characterPage);
            public Visibility CharacterVisibility => UiState.Visible(Bullet == 2);
            public Visibility StartVisibility => UiState.Visible(Bullet == 3);
            public Visibility MarkerAppearanceVisibility => UiState.Visible(Bullet != 1 && !IsPicture);
            public Visibility PictureVisibility => UiState.Visible(IsPicture);
            public ListMarkerFields ListMarker { get; }
            private bool IsPicture => Bullet == (int)SlideBulletKind.Picture + 1;
            public string[] Targets { get; private set; } = [];
            public string[] Levels { get; } = ["默认级别", "第 1 级", "第 2 级", "第 3 级", "第 4 级", "第 5 级",
                "第 6 级", "第 7 级", "第 8 级", "第 9 级"];
            public string[] Anchors { get; } = ["继承垂直对齐", "顶部", "居中", "底部"];
            public string[] WrapModes { get; } = ["继承换行", "自动换行", "禁止换行"];
            public string[] Fits { get; } = ["继承自动调整", "固定尺寸", "缩小文字", "随文字扩大"];
            public string[] Directions { get; } = ["继承文字方向", .. SlideTextDirections];
            public string[] ColumnOrders { get; } = ["继承分栏顺序", .. SlideColumnOrders];
            public string[] Alignments { get; } = ["继承对齐", "左对齐", "居中", "右对齐", "两端对齐"];
            public string[] Bullets { get; } = ["继承项目符号", "无项目符号", "字符", "数字编号", "图片"];
            public string[] SpacingModes { get; } = ["继承行距", "固定磅值", "行高倍数"];
            public string[] EmphasisModes { get; } = ["继承", "开启", "关闭"];
            public WorksCommand Toggle { get; }
            public WorksCommand Master { get; }
            public WorksCommand Layout { get; }
            public WorksCommand Apply { get; }
            public WorksCommand ParagraphPage { get; }
            public WorksCommand CharacterPage { get; }

            public int Target
            {
                get => _target;
                set { if ((uint)value < (uint)Targets.Length && Set(ref _target, value)) LoadTarget(); }
            }

            public int Level
            {
                get => _level;
                set { if ((uint)value < (uint)Levels.Length && Set(ref _level, value)) LoadParagraph(); }
            }

            public int Anchor { get => _anchor; set => Set(ref _anchor, value); }
            public int Wrap { get => _wrap; set => Set(ref _wrap, value); }
            public int Fit { get => _fit; set => Set(ref _fit, value); }
            public int Direction { get => _direction; set => Set(ref _direction, value); }
            public int ColumnOrder { get => _columnOrder; set => Set(ref _columnOrder, value); }
            public int Alignment { get => _alignment; set => Set(ref _alignment, value); }
            public int SpacingMode { get => _spacingMode; set => Set(ref _spacingMode, value); }
            public int Bullet
            {
                get => _bullet;
                set
                {
                    if (Set(ref _bullet, value))
                    {
                        Notify(nameof(CharacterVisibility)); Notify(nameof(StartVisibility)); Notify(nameof(MarkerAppearanceVisibility));
                        Notify(nameof(PictureVisibility));
                        ListMarker.ChoosePicture.Requery();
                    }
                }
            }

            public string LeftInset { get => _leftInset; set => Set(ref _leftInset, value ?? ""); }
            public string TopInset { get => _topInset; set => Set(ref _topInset, value ?? ""); }
            public string RightInset { get => _rightInset; set => Set(ref _rightInset, value ?? ""); }
            public string BottomInset { get => _bottomInset; set => Set(ref _bottomInset, value ?? ""); }
            public string Columns { get => _columns; set => Set(ref _columns, value ?? ""); }
            public string ColumnGap { get => _gap; set => Set(ref _gap, value ?? ""); }
            public string LeftIndent { get => _leftIndent; set => Set(ref _leftIndent, value ?? ""); }
            public string RightIndent { get => _rightIndent; set => Set(ref _rightIndent, value ?? ""); }
            public string FirstIndent { get => _firstIndent; set => Set(ref _firstIndent, value ?? ""); }
            public string Before { get => _before; set => Set(ref _before, value ?? ""); }
            public string After { get => _after; set => Set(ref _after, value ?? ""); }
            public string LineSpacing { get => _lineSpacing; set => Set(ref _lineSpacing, value ?? ""); }
            public string PointSize { get => _pointSize; set => Set(ref _pointSize, value ?? ""); }
            public string LatinFont { get => _latinFont; set => Set(ref _latinFont, value ?? ""); }
            public string EastAsianFont { get => _eastAsianFont; set => Set(ref _eastAsianFont, value ?? ""); }
            public string FontColor { get => _fontColor; set => Set(ref _fontColor, value ?? ""); }
            public int Bold { get => _bold; set => Set(ref _bold, value); }
            public int Italic { get => _italic; set => Set(ref _italic, value); }
            public int Underline { get => _underline; set => Set(ref _underline, value); }

            internal void Refresh()
            {
                Toggle.Requery();
                Layout.Requery();
                Apply.Requery();
                if (!_open) return;
                if (_design.Master is null) { Close(); return; }
                if (_presentation != _design._design || _master != _design.Master || _layout != _design.Layout) LoadScope(Target);
                Notify(nameof(IsReadOnly));
            }

            internal void Close()
            {
                if (!_open) return;
                _open = false;
                _presentation = null;
                _master = null;
                _layout = null;
                ListMarker.Load(null, null, 0, readOnly: true);
                Notify(nameof(IsOpen));
                Notify(nameof(PanelVisibility));
                Apply.Requery();
            }

            private void TogglePanel()
            {
                if (_open) { Close(); return; }
                _open = true;
                LoadScope(Target);
                Notify(nameof(IsOpen));
                Notify(nameof(PanelVisibility));
            }

            private void SelectPage(bool characters)
            {
                if (!Set(ref _characterPage, characters, nameof(EditingCharacters))) return;
                Notify(nameof(EditingParagraph));
                Notify(nameof(ParagraphVisibility));
                Notify(nameof(FontVisibility));
            }

            private void SelectScope(bool useLayout)
            {
                if (_useLayout == useLayout) return;
                _useLayout = useLayout;
                Notify(nameof(IsMaster));
                Notify(nameof(IsLayout));
                LoadScope(0);
            }

            private void LoadScope(int target)
            {
                _presentation = _design._design;
                _master = _design.Master;
                _layout = _design.Layout;
                Targets = [.. Definitions.Select(item => PlaceholderLabel(item.Type, item.Index)),
                    .. (_useLayout ? [] : new[] { "标题默认样式", "正文默认样式", "其他默认样式", "演示文稿默认样式" })];
                _target = Targets.Length == 0 ? -1 : Math.Clamp(target, 0, Targets.Length - 1);
                Notify(nameof(Targets));
                Notify(nameof(Target));
                LoadTarget();
            }

            private void LoadTarget()
            {
                var body = Formatting?.TextBody;
                LeftInset = Number(body?.LeftInset);
                TopInset = Number(body?.TopInset);
                RightInset = Number(body?.RightInset);
                BottomInset = Number(body?.BottomInset);
                Columns = Number(body?.Columns);
                ColumnGap = Number(body?.ColumnGap);
                Anchor = body?.Anchor is { } anchor ? (int)anchor + 1 : 0;
                Wrap = body?.Wrap is { } wrap ? wrap ? 1 : 2 : 0;
                Fit = (int)(body?.AutoFit?.Mode ?? SlideTextFit.Default);
                Direction = body?.Direction is { } direction ? (int)direction + 1 : 0;
                ColumnOrder = body?.RightToLeftColumns is { } reversed ? reversed ? 2 : 1 : 0;
                LoadParagraph();
                Notify(nameof(BodyVisibility));
                Notify(nameof(TargetVisibility));
                Notify(nameof(EmptyVisibility));
                Apply.Requery();
            }

            private void LoadParagraph()
            {
                var format = Formatting?.Paragraphs?.GetValueOrDefault(Level - 1);
                Alignment = format?.Alignment is { } alignment ? (int)alignment + 1 : 0;
                LeftIndent = Number(format?.LeftIndent);
                RightIndent = Number(format?.RightIndent);
                FirstIndent = Number(format?.FirstLineIndent);
                Before = Number(format?.SpaceBefore);
                After = Number(format?.SpaceAfter);
                SpacingMode = format?.LineSpacing is { } spacing ? spacing.InPoints ? 1 : 2 : 0;
                LineSpacing = Number(format?.LineSpacing?.Value);
                Bullet = format?.Bullet is { } bullet ? (int)bullet.Kind + 1 : 0;
                ListMarker.Load(format?.Bullet, format?.BulletAppearance, Math.Max(0, Level - 1), IsReadOnly);
                var characters = format?.Characters;
                PointSize = Number(characters?.PointSize);
                LatinFont = characters?.LatinFont ?? "";
                EastAsianFont = characters?.EastAsianFont ?? "";
                FontColor = characters?.Color?.Value ?? "";
                Bold = Mode(characters?.Bold);
                Italic = Mode(characters?.Italic);
                Underline = Mode(characters?.Underline);

                static int Mode(bool? value) => value is { } set ? set ? 1 : 2 : 0;
            }

            private void Commit()
            {
                if (!_design._owner.TryCommitInput() || _design._design is not { } design || _design.Master is not { } master) return;
                var previous = Formatting ?? SlidePlaceholderFormatting.Empty;
                try
                {
                    var updated = ReadFormatting(previous);
                    if (updated == previous) return;
                    if (_useLayout && _design.Layout is { } layout && Definition is { } placeholder)
                        design = design with { Layouts = design.Layouts.Replace(layout,
                            layout with { Placeholders = layout.Placeholders.Replace(placeholder, placeholder with { Formatting = updated }) }) };
                    else if (MasterStyle == 3)
                        design = design with { DefaultParagraphs = updated.Paragraphs };
                    else if (!_useLayout)
                    {
                        var edited = MasterStyle switch
                        {
                            0 => master with { TitleStyle = updated }, 1 => master with { BodyStyle = updated },
                            2 => master with { OtherStyle = updated },
                            _ when Definition is { } item => master with
                            {
                                Placeholders = master.Placeholders.Replace(item, item with { Formatting = updated })
                            },
                            _ => master
                        };
                        if (edited == master) return;
                        design = design with { Masters = design.Masters.Replace(master, edited) };
                    }
                    else return;
                    _design.Run(new SetPresentationDesign(design)
                    {
                        AddAssets = IsPicture && ListMarker.DraftAsset is { } asset ? [asset] : []
                    }, "已应用占位符排版。");
                }
                catch (InvalidDataException error) { _design.Status = error.Message; }
            }

            private SlidePlaceholderFormatting ReadFormatting(SlidePlaceholderFormatting previous)
            {
                var body = previous.TextBody;
                if (Definition is not null)
                {
                    if ((uint)Anchor >= Anchors.Length || (uint)Wrap >= WrapModes.Length || (uint)Fit >= Fits.Length ||
                        (uint)Direction >= Directions.Length || (uint)ColumnOrder >= ColumnOrders.Length)
                        throw new InvalidDataException("请选择有效的文本框设置。");
                    body = new(
                        Amount(LeftInset, body?.LeftInset, -14_400, 14_400, "左边距"),
                        Amount(TopInset, body?.TopInset, -14_400, 14_400, "上边距"),
                        Amount(RightInset, body?.RightInset, -14_400, 14_400, "右边距"),
                        Amount(BottomInset, body?.BottomInset, -14_400, 14_400, "下边距"),
                        Anchor == 0 ? null : (SlideTextAnchor)(Anchor - 1), Wrap == 0 ? null : Wrap == 1,
                        Fit == 0 ? null : body?.AutoFit?.Mode == (SlideTextFit)Fit ? body.AutoFit : new((SlideTextFit)Fit),
                        Whole(Columns, 16, "分栏数量"), Amount(ColumnGap, body?.ColumnGap, 0, 4_032, "栏间距"))
                    {
                        Direction = Direction == 0 ? null : (SlideTextDirection)(Direction - 1),
                        RightToLeftColumns = ColumnOrder == 0 ? null : ColumnOrder == 2
                    };
                    if (body == SlideTextBodyFormatting.Empty) body = null;
                }

                if ((uint)Alignment >= Alignments.Length || (uint)Bullet >= Bullets.Length || (uint)SpacingMode >= SpacingModes.Length)
                    throw new InvalidDataException("请选择有效的段落排版设置。");
                int level = Level - 1;
                var former = previous.Paragraphs?.GetValueOrDefault(level);
                SlideParagraphLineSpacing? spacing = null;
                if (SpacingMode != 0)
                {
                    double value = Amount(LineSpacing, former?.LineSpacing?.Value, 0, SpacingMode == 1 ? 1_584 : 132, "行距")
                        ?? throw new InvalidDataException("请输入行距值。");
                    spacing = new(value, InPoints: SpacingMode == 1);
                }
                var paragraph = new SlideParagraphFormatting(
                    Alignment == 0 ? null : (ParagraphAlignment)(Alignment - 1),
                    Amount(LeftIndent, former?.LeftIndent, 0, 4_032, "左缩进"),
                    Amount(RightIndent, former?.RightIndent, 0, 4_032, "右缩进"),
                    Amount(FirstIndent, former?.FirstLineIndent, -4_032, 4_032, "首行缩进"),
                    Amount(Before, former?.SpaceBefore, 0, 1_584, "段前间距"),
                    Amount(After, former?.SpaceAfter, 0, 1_584, "段后间距"),
                    spacing, Bullet == 0 ? null : ListMarker.ReadBullet((SlideBulletKind)(Bullet - 1)))
                {
                    Characters = ReadCharacters(former?.Characters),
                    BulletAppearance = Bullet == 1 ? former?.BulletAppearance : ListMarker.ReadAppearance(IsPicture)
                };
                var paragraphs = previous.Paragraphs ?? ImmutableDictionary<int, SlideParagraphFormatting>.Empty;
                paragraphs = paragraph == SlideParagraphFormatting.Empty ? paragraphs.Remove(level) : paragraphs.SetItem(level, paragraph);
                return previous with { TextBody = body, Paragraphs = paragraphs.IsEmpty ? null : paragraphs };
            }

            private SlideCharacterFormatting? ReadCharacters(SlideCharacterFormatting? previous)
            {
                string code = FontColor.Trim();
                SlidePaint? paint = previous?.Color;
                if (code.Length == 0) paint = null;
                else if (code != paint?.Value)
                {
                    paint = new(code.StartsWith('#') ? code.ToUpperInvariant() : code, FromTheme: !code.StartsWith('#'));
                    if (!SlideDesignProjection.ValidPaint(paint))
                        throw new InvalidDataException("文字颜色可填写 #RRGGBB 或主题色名称，例如 accent1。");
                }
                var characters = new SlideCharacterFormatting(
                    Amount(PointSize, previous?.PointSize, 1, 400, "字号"), paint,
                    Emphasis(Bold), Emphasis(Italic), Emphasis(Underline),
                    Font(LatinFont, eastAsian: false), Font(EastAsianFont, eastAsian: true));
                return characters == SlideCharacterFormatting.Empty ? null : characters;

                static bool? Emphasis(int value) => value switch
                {
                    0 => null, 1 => true, 2 => false, _ => throw new InvalidDataException("请选择有效的字符样式。")
                };
                static string? Font(string input, bool eastAsian)
                {
                    string name = input.Trim();
                    if (name.Length == 0) return null;
                    if (!SlideCharacterFormatting.ValidFont(name, eastAsian))
                        throw new InvalidDataException(eastAsian ? "请输入有效的东亚字体名称。" : "请输入有效的西文字体名称。");
                    return name;
                }
            }

            private static double? Amount(string input, double? previous, double min, double max, string name)
            {
                if (string.IsNullOrWhiteSpace(input)) return null;
                if (previous is { } value && Number(value) == input) return value;
                if (InspectorNumber(input, out double result) && result >= min && result <= max) return result;
                throw new InvalidDataException($"{name}请输入 {min:G} 到 {max:G} 的数字。");
            }

            private static int? Whole(string input, int maximum, string name)
            {
                if (string.IsNullOrWhiteSpace(input)) return null;
                if (int.TryParse(input, NumberStyles.Integer, CultureInfo.CurrentCulture, out int result) && result >= 1 && result <= maximum)
                    return result;
                throw new InvalidDataException($"{name}请输入 1 到 {maximum} 的整数。");
            }
        }
    }
}
