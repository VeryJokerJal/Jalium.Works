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
            private SlideMasterDesign? _master;
            private SlideLayoutDesign? _layout;
            private int _target = -1, _level = 1, _anchor, _wrap, _fit, _alignment, _bullet, _spacingMode;
            private bool _open, _useLayout;
            private string _leftInset = "", _topInset = "", _rightInset = "", _bottomInset = "", _columns = "", _gap = "";
            private string _leftIndent = "", _rightIndent = "", _firstIndent = "", _before = "", _after = "", _lineSpacing = "";
            private string _bulletCharacter = "", _startAt = "";

            internal PlaceholderLayoutTools(DesignTools design)
            {
                _design = design;
                Toggle = new(TogglePanel, () => _design.Master is not null);
                Master = new(() => SelectScope(useLayout: false));
                Layout = new(() => SelectScope(useLayout: true), () => _design.Layout is not null);
                Apply = new(Commit, () => _open && CanEdit && Target >= 0);
            }

            private ImmutableArray<SlidePlaceholderDefinition> Definitions =>
                (_useLayout ? _layout?.Placeholders : _master?.Placeholders) ?? [];

            private SlidePlaceholderDefinition? Definition => (uint)_target < (uint)Definitions.Length ? Definitions[_target] : null;
            private int MasterStyle => _useLayout ? -1 : _target - Definitions.Length;
            private SlidePlaceholderFormatting? Formatting => Definition?.Formatting ?? (MasterStyle switch
            {
                0 => _master?.TitleStyle, 1 => _master?.BodyStyle, 2 => _master?.OtherStyle, _ => null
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
            public Visibility CharacterVisibility => UiState.Visible(Bullet == 2);
            public Visibility StartVisibility => UiState.Visible(Bullet == 3);
            public string[] Targets { get; private set; } = [];
            public string[] Levels { get; } = ["默认级别", "第 1 级", "第 2 级", "第 3 级", "第 4 级", "第 5 级",
                "第 6 级", "第 7 级", "第 8 级", "第 9 级"];
            public string[] Anchors { get; } = ["继承垂直对齐", "顶部", "居中", "底部"];
            public string[] WrapModes { get; } = ["继承换行", "自动换行", "禁止换行"];
            public string[] Fits { get; } = ["继承自动调整", "固定尺寸", "缩小文字", "随文字扩大"];
            public string[] Alignments { get; } = ["继承对齐", "左对齐", "居中", "右对齐", "两端对齐"];
            public string[] Bullets { get; } = ["继承项目符号", "无项目符号", "字符", "数字编号"];
            public string[] SpacingModes { get; } = ["继承行距", "固定磅值", "行高倍数"];
            public WorksCommand Toggle { get; }
            public WorksCommand Master { get; }
            public WorksCommand Layout { get; }
            public WorksCommand Apply { get; }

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
            public int Alignment { get => _alignment; set => Set(ref _alignment, value); }
            public int SpacingMode { get => _spacingMode; set => Set(ref _spacingMode, value); }
            public int Bullet
            {
                get => _bullet;
                set { if (Set(ref _bullet, value)) { Notify(nameof(CharacterVisibility)); Notify(nameof(StartVisibility)); } }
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
            public string BulletCharacter { get => _bulletCharacter; set => Set(ref _bulletCharacter, value ?? ""); }
            public string StartAt { get => _startAt; set => Set(ref _startAt, value ?? ""); }

            internal void Refresh()
            {
                Toggle.Requery();
                Layout.Requery();
                Apply.Requery();
                if (!_open) return;
                if (_design.Master is null) { Close(); return; }
                if (_master != _design.Master || _layout != _design.Layout) LoadScope(Target);
                Notify(nameof(IsReadOnly));
            }

            internal void Close()
            {
                if (!_open) return;
                _open = false;
                _master = null;
                _layout = null;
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
                _master = _design.Master;
                _layout = _design.Layout;
                Targets = [.. Definitions.Select(item => PlaceholderLabel(item.Type, item.Index)),
                    .. (_useLayout ? [] : new[] { "标题默认样式", "正文默认样式", "其他默认样式" })];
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
                BulletCharacter = format?.Bullet?.Character ?? "";
                StartAt = Number(format?.Bullet?.StartAt);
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
                    _design.Run(new SetPresentationDesign(design), "已应用占位符排版。");
                }
                catch (InvalidDataException error) { _design.Status = error.Message; }
            }

            private SlidePlaceholderFormatting ReadFormatting(SlidePlaceholderFormatting previous)
            {
                var body = previous.TextBody;
                if (Definition is not null)
                {
                    if ((uint)Anchor >= Anchors.Length || (uint)Wrap >= WrapModes.Length || (uint)Fit >= Fits.Length)
                        throw new InvalidDataException("请选择有效的文本框设置。");
                    body = new(
                        Amount(LeftInset, body?.LeftInset, -14_400, 14_400, "左边距"),
                        Amount(TopInset, body?.TopInset, -14_400, 14_400, "上边距"),
                        Amount(RightInset, body?.RightInset, -14_400, 14_400, "右边距"),
                        Amount(BottomInset, body?.BottomInset, -14_400, 14_400, "下边距"),
                        Anchor == 0 ? null : (SlideTextAnchor)(Anchor - 1), Wrap == 0 ? null : Wrap == 1,
                        Fit == 0 ? null : body?.AutoFit?.Mode == (SlideTextFit)Fit ? body.AutoFit : new((SlideTextFit)Fit),
                        Whole(Columns, 16, "分栏数量"), Amount(ColumnGap, body?.ColumnGap, 0, 4_032, "栏间距"));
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
                    spacing, Bullet switch
                    {
                        1 => new(SlideBulletKind.None),
                        2 => new(SlideBulletKind.Character, string.IsNullOrEmpty(BulletCharacter) ? "•" : BulletCharacter),
                        3 => new(SlideBulletKind.ArabicPeriod, StartAt: Whole(StartAt, 32_767, "起始编号")),
                        _ => null
                    });
                var paragraphs = previous.Paragraphs ?? ImmutableDictionary<int, SlideParagraphFormatting>.Empty;
                paragraphs = paragraph == SlideParagraphFormatting.Empty ? paragraphs.Remove(level) : paragraphs.SetItem(level, paragraph);
                return previous with { TextBody = body, Paragraphs = paragraphs.IsEmpty ? null : paragraphs };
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
