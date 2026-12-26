using System.Diagnostics.CodeAnalysis;
using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

internal interface ISlideTextReview
{
    WorksCommand CommentSelection { get; }
}

/// <summary>A templateable paragraph and character formatting pane for slide text.</summary>
public sealed class SlideRichTextPane : Control
{
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(SlideRichTextPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);
    private FrameworkElement? _surface;
    private TextBox? _paragraph;

    static SlideRichTextPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(SlideRichTextPane),
        new FrameworkPropertyMetadata(typeof(SlideRichTextPane)));

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_RichTextSurface") as FrameworkElement;
        _paragraph = GetTemplateChild("PART_Paragraph") as TextBox;
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    internal void SetTemplateState(object? state)
    {
        SetValue(TemplateStateKey, state);
        if (_surface is not null) _surface.DataContext = state;
    }

    internal (int Start, int Length) Selection(string value, bool atCaret = false)
    {
        if (_paragraph is not { } input) return atCaret ? (value.Length, 0) : (0, value.Length);
        if (input.SelectionLength == 0 && !atCaret) return (0, value.Length);
        string source = input.Text;
        int first = Math.Clamp(input.SelectionLength == 0 ? input.CaretIndex : input.SelectionStart, 0, source.Length);
        int last = Math.Clamp(first + input.SelectionLength, first, source.Length);
        int start = source[..first].ReplaceLineEndings("\n").Length;
        int end = source[..last].ReplaceLineEndings("\n").Length;
        return (Math.Min(start, value.Length), Math.Min(end - start, Math.Max(0, value.Length - start)));
    }

    internal void SelectQuote(string paragraph, int start, int length)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_paragraph is not { IsVisible: true } input || input.Text.ReplaceLineEndings("\n") != paragraph) return;
            input.Focus();
            input.Select(NativeIndex(start), NativeIndex(start + length) - NativeIndex(start));
            input.BringIntoView();

            int NativeIndex(int position)
            {
                int index = 0;
                for (int offset = 0; offset < position && index < input.Text.Length; offset++, index++)
                    if (input.Text[index] == '\r' && index + 1 < input.Text.Length && input.Text[index + 1] == '\n') index++;
                return index;
            }
        });
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.Key != Key.M || e.KeyboardModifiers != (ModifierKeys.Control | ModifierKeys.Alt) ||
            _paragraph?.IsKeyboardFocusWithin != true || TemplateState is not ISlideTextReview tools ||
            !tools.CommentSelection.CanExecute(null)) return;
        e.Handled = true;
        tools.CommentSelection.Execute(null);
    }
}

public partial class PowerPointEditor
{
    private static readonly string[] SlideTextDirections =
        ["横排", "顺时针旋转 90°", "逆时针旋转 90°", "东亚竖排", "蒙古文竖排", "逐字竖排（从左到右）", "逐字竖排（从右到左）"];
    private static readonly string[] SlideColumnOrders = ["正向分栏", "反向分栏"];

    private SlideRichTextPane? _richTextPane;
    private bool SelectedRichTextTarget => PowerPointSdk.CanEditRichText(SelectedObject) ||
        SelectedObject?.Table is not null && _tableFocus is not null;

    private void ToggleRichTextPane()
    {
        if (!TryCommitInput() || _richTextPane is null) return;
        if (_tools.RichText.IsOpen) { _tools.RichText.Close(); return; }
        if (!SelectedRichTextTarget) return;
        if (_tools.Transitions.IsOpen) _tools.Transitions.Toggle();
        _tools.Review.Close();
        _tools.Comments.Close();
        _tools.Animations.Close();
        _tools.Charts.Close();
        _tools.ReadingOrder.Close();
        _tools.Media.Close();
        _tools.Layout.Close();
        _tools.RichText.Open();
    }

    private sealed class RichTextTools : Bindable, ISlideTextReview
    {
        private readonly PowerPointEditor _owner;
        private SlideObject? _source;
        private SlideTableRange? _cell;
        private SlideTableCell? _cellSource;
        private SlideRichText? _model;
        private int _index, _alignment, _bullet, _fit, _direction, _columnOrder;
        private bool _loading, _wrap;
        private string _content = "", _left = "", _right = "", _indent = "", _before = "", _after = "", _spacing = "";
        private string _insetLeft = "", _insetTop = "", _insetRight = "", _insetBottom = "", _columns = "", _gap = "";
        private string _size = "", _color = "", _font = "", _status = "";

        internal RichTextTools(PowerPointEditor owner)
        {
            _owner = owner;
            ListMarker = new(owner, () => CanEdit && IsPicture, message => Status = message,
                () => { if (!_loading && CanEdit) Dirty = true; });
            Dismiss = new(owner.ToggleRichTextPane);
            CommentSelection = new(ReviewSelectedText, () => CanEdit && _cell is null && owner._commentsPane is not null);
            Apply = new(() => ApplyDraft(), () => CanEdit);
            PreviewFit = new(PreviewLayout, () => CanEdit && _cell is null);
            FollowLayout = new(RestoreInheritedLayout, () => CanEdit && HasPlaceholder);
            FollowCharacters = new(RestoreInheritedCharacters, () => CanEdit && HasPlaceholder);
            Previous = new(() => Select(_index - 1), () => _index > 0);
            Next = new(() => Select(_index + 1), () => _index + 1 < _model?.Paragraphs.Length);
            Insert = new(() => ChangeParagraph(remove: false), () => CanEdit && _model?.Paragraphs.Length < SlideRichText.MaximumParagraphs);
            Remove = new(() => ChangeParagraph(remove: true), () => CanEdit && _model?.Paragraphs.Length > 1);
            Bold = new(() => Transform(style => style with { Bold = !(style.Bold ?? _source?.Bold ?? false) }), () => CanEdit);
            Italic = new(() => Transform(style => style with { Italic = !style.Italic }), () => CanEdit);
            Underline = new(() => Transform(style => style with { Underline = !style.Underline }), () => CanEdit);
            Format = new(ApplyCharacterStyle, () => CanEdit);
            ToggleWrap = new(() => Wrap = !Wrap, () => CanEdit);
            InsertEquation = new(OpenInlineEquation, () => CanEdit && _cell is null && _owner._equationPane is not null);
        }

        public string[] Alignments { get; } = ["默认对齐", "左对齐", "居中", "右对齐", "两端对齐"];
        public string[] Bullets { get; } = ["无项目符号", "字符", "编号", "图片"];
        public string[] Fits { get; } = ["沿用默认排版", "固定尺寸", "缩小文字", "随文字扩大"];
        public string[] Directions => SlideTextDirections;
        public string[] ColumnOrders => SlideColumnOrders;
        public WorksCommand Dismiss { get; }
        public WorksCommand Apply { get; }
        public WorksCommand PreviewFit { get; }
        public WorksCommand FollowLayout { get; }
        public WorksCommand FollowCharacters { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Insert { get; }
        public WorksCommand Remove { get; }
        public WorksCommand Bold { get; }
        public WorksCommand Italic { get; }
        public WorksCommand Underline { get; }
        public WorksCommand Format { get; }
        public WorksCommand ToggleWrap { get; }
        public WorksCommand InsertEquation { get; }
        public WorksCommand CommentSelection { get; }
        public bool IsOpen { get; private set; }
        internal bool Dirty { get; private set; }
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool CanEdit => IsOpen && _source is not null && _owner.CanEdit;
        public bool IsReadOnly => !CanEdit;
        public string Title => _cell is { } cell ? $"{new CellAddress(cell.Top, cell.Left)} 单元格富文本" : "富文本";
        public Visibility TextBoxOptions => UiState.Visible(_cell is null);
        public Visibility PlaceholderOptions => UiState.Visible(HasPlaceholder);
        public ListMarkerFields ListMarker { get; }
        public Visibility MarkerVisibility => UiState.Visible(Bullet != 0);
        public Visibility MarkerAppearanceVisibility => UiState.Visible(!IsPicture);
        public Visibility PictureVisibility => UiState.Visible(IsPicture);
        public Visibility NumberingVisibility => UiState.Visible(Bullet == (int)SlideBulletKind.ArabicPeriod);
        public Visibility CharacterVisibility => UiState.Visible(Bullet == (int)SlideBulletKind.Character);
        private bool IsPicture => Bullet == (int)SlideBulletKind.Picture;
        private bool HasPlaceholder => _cell is null && _source?.Design?.PlaceholderIndex is not null;
        public string ParagraphLabel => $"第 {_index + 1} 段 / {_model?.Paragraphs.Length ?? 1}";
        public string Content { get => _content; set => Edit(ref _content, value); }
        public string LeftIndent { get => _left; set => Edit(ref _left, value); }
        public string RightIndent { get => _right; set => Edit(ref _right, value); }
        public string FirstIndent { get => _indent; set => Edit(ref _indent, value); }
        public string Before { get => _before; set => Edit(ref _before, value); }
        public string After { get => _after; set => Edit(ref _after, value); }
        public string Spacing { get => _spacing; set => Edit(ref _spacing, value); }
        public string InsetLeft { get => _insetLeft; set => Edit(ref _insetLeft, value); }
        public string InsetTop { get => _insetTop; set => Edit(ref _insetTop, value); }
        public string InsetRight { get => _insetRight; set => Edit(ref _insetRight, value); }
        public string InsetBottom { get => _insetBottom; set => Edit(ref _insetBottom, value); }
        public string Columns { get => _columns; set => Edit(ref _columns, value); }
        public string Gap { get => _gap; set => Edit(ref _gap, value); }
        public string Size { get => _size; set => Set(ref _size, value); }
        public string Color { get => _color; set => Set(ref _color, value); }
        public string Font { get => _font; set => Set(ref _font, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public int Alignment { get => _alignment; set => Edit(ref _alignment, value); }
        public int Bullet
        {
            get => _bullet;
            set
            {
                Edit(ref _bullet, value);
                Notify(nameof(MarkerVisibility)); Notify(nameof(NumberingVisibility)); Notify(nameof(CharacterVisibility));
                Notify(nameof(MarkerAppearanceVisibility)); Notify(nameof(PictureVisibility));
                ListMarker.ChoosePicture.Requery();
            }
        }
        public int Fit { get => _fit; set => Edit(ref _fit, value); }
        public int Direction { get => _direction; set => Edit(ref _direction, value); }
        public int ColumnOrder { get => _columnOrder; set => Edit(ref _columnOrder, value); }
        public bool Wrap { get => _wrap; set => Edit(ref _wrap, value); }

        internal void Open()
        {
            IsOpen = true;
            Notify(nameof(Visibility));
            _owner._tools.NotifyInspectorMode();
            Refresh();
        }

        internal void Close()
        {
            if (!IsOpen) return;
            IsOpen = Dirty = false;
            _source = null;
            _cell = null;
            _cellSource = null;
            _model = null;
            ListMarker.Load(null, null, 0, readOnly: true);
            Notify(nameof(Visibility));
            _owner._tools.NotifyInspectorMode();
        }

        internal void Refresh()
        {
            if (!IsOpen) return;
            if (_owner.SelectedObject is not { } selected || !_owner.SelectedRichTextTarget) { Close(); return; }
            var range = selected.Table is null ? null : _owner._tableFocus;
            if (_source?.Id != selected.Id || _cell != range) _index = 0;
            if (range is { } position)
            {
                var cell = selected.Table!.Rows[position.Top].Cells[position.Left];
                if (_source?.Id == selected.Id && _cell == range && _cellSource == cell) return;
                _cell = range;
                _cellSource = cell;
                var box = cell.TextBox(cell.Margins ?? new());
                selected = cell.TextObject(selected.Id, selected.Bounds, box);
            }
            else
            {
                _cell = null;
                _cellSource = null;
                if (_source?.Id == selected.Id && _source.RichText == selected.RichText && _source.Text == selected.Text &&
                    _source.TextBox == selected.TextBox && _source.Design == selected.Design)
                {
                    _source = selected;
                    return;
                }
            }
            _source = selected;
            _model = selected.EditableRichText();
            _index = Math.Clamp(_index, 0, _model.Paragraphs.Length - 1);
            Load();
        }

        private void Load()
        {
            if (_source is null || _model is null) return;
            _loading = true;
            var paragraph = _model.Paragraphs[_index];
            var box = _source.TextBox ?? SlideTextBox.DefaultFor(_source.Kind);
            Content = paragraph.PlainText;
            Alignment = paragraph.Alignment is { } alignment ? (int)alignment + 1 : 0;
            Bullet = (int)paragraph.Bullet;
            var bullet = paragraph.BulletDeclaration();
            if (paragraph.Placeholder is { } binding) bullet = bullet with { StartAt = binding.Local?.Bullet?.StartAt };
            ListMarker.Load(bullet, paragraph.BulletAppearance, paragraph.EffectiveListLevel, IsReadOnly);
            LeftIndent = Number(paragraph.LeftIndent); RightIndent = Number(paragraph.RightIndent); FirstIndent = Number(paragraph.FirstLineIndent);
            Before = Number(paragraph.SpaceBefore); After = Number(paragraph.SpaceAfter); Spacing = paragraph.LineSpacingPoints is { } row ? Number(row) : "";
            InsetLeft = Number(box.LeftInset); InsetTop = Number(box.TopInset); InsetRight = Number(box.RightInset); InsetBottom = Number(box.BottomInset);
            Columns = Number(box.Columns); Gap = Number(box.ColumnGap); Fit = (int)box.Fit; Wrap = box.Wrap;
            Direction = (int)box.Direction; ColumnOrder = box.RightToLeftColumns ? 1 : 0;
            Size = Color = Font = Status = "";
            Dirty = _loading = false;
            Notify(nameof(CanEdit)); Notify(nameof(IsReadOnly)); Notify(nameof(ParagraphLabel));
            Notify(nameof(Title)); Notify(nameof(TextBoxOptions)); Notify(nameof(PlaceholderOptions));
            foreach (var command in new[] { Apply, PreviewFit, FollowLayout, FollowCharacters, Previous, Next, Insert, Remove, Bold, Italic, Underline, Format, ToggleWrap, InsertEquation, CommentSelection })
                command.Requery();
        }

        private void ReviewSelectedText()
        {
            if (_source is not { } source || _cell is not null || _owner.CurrentSlide is not { } slide ||
                _owner._richTextPane is not { } pane) return;
            string text = Content.ReplaceLineEndings("\n");
            var (start, length) = pane.Selection(text, atCaret: true);
            if (length == 0)
            {
                Status = "请先在当前段落中选择要批注的文字。";
                return;
            }
            int index = _index;
            if (!_owner.TryCommitInput() || _owner.SelectedObject is not { } shape || shape.Id != source.Id ||
                _owner.CurrentSlide?.Id != slide.Id || _model is null || index != _index) return;
            int offset = _model.Paragraphs.Take(index).Sum(paragraph => paragraph.PlainText.Length + 1);
            var range = SlideCommentTextRange.Capture(shape, offset + start, length);
            if (range is null || !text.AsSpan(start, length).SequenceEqual(range.Quote))
            {
                Status = "请重新选择完整文字，选区最多可包含 8192 个 UTF-16 代码单元。";
                return;
            }
            _owner._tools.ToggleCommentsCommand.Execute(null);
            _owner._tools.Comments.StartTextComment(slide.Id, shape.Id, range);
        }

        internal void SelectQuote(SlideCommentTextRange range)
        {
            if (!IsOpen || _model is null || _source is null || !range.Matches(_source)) return;
            int start = range.Start;
            for (int index = 0; index < _model.Paragraphs.Length; index++)
            {
                string paragraph = _model.Paragraphs[index].PlainText;
                if (start <= paragraph.Length)
                {
                    Select(index);
                    int length = Math.Min(range.Length, paragraph.Length - start);
                    _owner._richTextPane?.SelectQuote(paragraph, start, length);
                    if (length < range.Length) Status = "引用跨越多个段落，这里已定位到起始段。";
                    return;
                }
                start -= paragraph.Length + 1;
            }
        }

        private void Select(int index)
        {
            if (_model is null || !ApplyDraft() || (uint)index >= (uint)_model.Paragraphs.Length) return;
            _index = index;
            Load();
        }

        private void ChangeParagraph(bool remove)
        {
            if (!ApplyDraft() || _model is not { } content || _source is not { } shape) return;
            var inserted = SlideRichParagraph.FromPlainText("") with { ListLevel = content.Paragraphs[_index].ListLevel };
            if (shape.Design?.TextBody is not null)
                inserted = inserted with { Placeholder = new(content.Paragraphs[_index].Placeholder?.Level ?? 0) };
            var paragraphs = remove ? content.Paragraphs.RemoveAt(_index) : content.Paragraphs.Insert(_index + 1, inserted);
            _index = remove ? Math.Min(_index, paragraphs.Length - 1) : _index + 1;
            Save(new(paragraphs), shape.TextBox);
        }

        private void ApplyCharacterStyle()
        {
            if (!Optional(Size, 1, 400, out var size) || Color.Length > 0 &&
                (Color.Length != 7 || Color[0] != '#' || !Color.Skip(1).All(char.IsAsciiHexDigit)) || Font.Length > 127 || Font.Any(char.IsControl))
            { Status = "输入 1–400 磅的字号、#RRGGBB 颜色或有效字体名称。"; return; }
            if (size is null && Color.Length == 0 && string.IsNullOrWhiteSpace(Font)) return;
            Transform(style => style with
            {
                PointSize = size ?? style.PointSize, Color = Color.Length > 0 ? Color.ToUpperInvariant() : style.Color,
                LatinFont = Font.Trim().Length > 0 ? Font.Trim() : style.LatinFont,
                EastAsianFont = Font.Trim().Length > 0 ? Font.Trim() : style.EastAsianFont,
                Theme = style.Theme is not { } theme ? null : theme with
                {
                    Color = Color.Length > 0 ? null : theme.Color,
                    LatinFont = Font.Trim().Length > 0 ? null : theme.LatinFont,
                    EastAsianFont = Font.Trim().Length > 0 ? null : theme.EastAsianFont
                }
            });
        }

        private void Transform(Func<SlideRunStyle, SlideRunStyle> change)
        {
            if (_model is null || !Build(out var paragraph, out var box)) return;
            var text = paragraph.PlainText;
            var (start, length) = _owner._richTextPane?.Selection(text) ?? (0, text.Length);
            if (length == 0) { Status = "输入文字后即可设置字符样式。"; return; }
            var inherited = _cellSource?.Italic == true ? new SlideRunStyle(Italic: true) : null;
            Save(new(_model.Paragraphs.SetItem(_index, paragraph.Format(start, length, change, inherited))), box);
        }

        internal bool ApplyDraft()
        {
            if (!Dirty) return true;
            return _model is not null && Build(out var paragraph, out var box) &&
                Save(new(_model.Paragraphs.SetItem(_index, paragraph)), box);
        }

        private void OpenInlineEquation()
        {
            var text = Content.ReplaceLineEndings("\n");
            var (offset, length) = _owner._richTextPane?.Selection(text, atCaret: true) ?? (text.Length, 0);
            if (!ApplyDraft() || _owner.CurrentSlide is not { } slide || _owner.SelectedObject is not { } shape) return;
            _owner.OpenEquation(slide.Id, shape, _index, offset, length);
        }

        private void RestoreInheritedCharacters()
        {
            if (_model is null || !HasPlaceholder || !Build(out var paragraph, out var box)) return;
            string text = paragraph.PlainText;
            var (start, length) = _owner._richTextPane?.Selection(text) ?? (0, text.Length);
            if (length == 0) return;
            if (paragraph.Placeholder is null) paragraph = paragraph with { Placeholder = new() };
            if (Save(new(_model.Paragraphs.SetItem(_index, paragraph.InheritCharacters(start, length))), box))
                Status = "所选文字已继承占位符字符样式。";
        }

        private void RestoreInheritedLayout()
        {
            if (!ApplyDraft() || _owner.CurrentSlide is not { } slide ||
                _owner.SelectedObject is not { Design: { PlaceholderIndex: not null } design } shape) return;
            var text = shape.EditableRichText();
            var paragraphs = text.Paragraphs.Select(paragraph =>
                paragraph with { Placeholder = paragraph.Placeholder is { } binding ? binding with { Local = null } : new() }).ToImmutableArray();
            var restored = shape.WithRichText(new(paragraphs)) with
            {
                Design = design with { TextBody = SlideTextBodyFormatting.Empty, Paragraphs = null },
                TextBox = shape.TextBox is { } box ? box with { LineSpacingPoints = null, LineSpacingRatio = null } : null
            };
            if (_owner.ChangeSlide(slide with { Objects = slide.Objects.Replace(shape, restored) }))
                Status = "已恢复占位符排版继承。";
        }

        private bool Build(out SlideRichParagraph paragraph, out SlideTextBox? box)
        {
            paragraph = null!;
            box = null;
            if (_source is null || _model is null) return false;
            if (!Required(LeftIndent, 0, 4_032, out double left) || !Required(RightIndent, 0, 4_032, out double right) ||
                !Required(FirstIndent, -4_032, 4_032, out double indent) || !Required(Before, 0, 1_584, out double before) ||
                !Required(After, 0, 1_584, out double after) || !Optional(Spacing, 0, 1_584, out double? spacing) ||
                !Required(InsetLeft, -14_400, 14_400, out double insetLeft) || !Required(InsetTop, -14_400, 14_400, out double insetTop) ||
                !Required(InsetRight, -14_400, 14_400, out double insetRight) || !Required(InsetBottom, -14_400, 14_400, out double insetBottom) ||
                !int.TryParse(Columns, out int columns) || columns is < 1 or > 16 || !Required(Gap, 0, 4_032, out double gap) ||
                Alignment is < 0 or > 4 || (uint)Bullet >= Bullets.Length || Fit is < 0 or > 3 ||
                (uint)Direction >= Directions.Length || (uint)ColumnOrder >= ColumnOrders.Length)
            { Status = "检查段落尺寸和边距，文本列数可填写 1–16。"; return false; }
            var source = _model.Paragraphs[_index];
            SlideParagraphBullet marker;
            SlideBulletAppearance? appearance;
            try
            {
                marker = ListMarker.ReadBullet((SlideBulletKind)Bullet);
                appearance = marker.Kind == SlideBulletKind.None ? source.BulletAppearance : ListMarker.ReadAppearance(IsPicture);
            }
            catch (InvalidDataException error) { Status = error.Message; return false; }
            var binding = source.Placeholder;
            var previousMarker = source.BulletDeclaration();
            bool markerEdited = marker != (binding is null ? previousMarker : previousMarker with { StartAt = binding.Local?.Bullet?.StartAt });
            paragraph = source.EditText(Content) with
            {
                Alignment = Alignment == 0 ? null : (ParagraphAlignment)(Alignment - 1), Bullet = (SlideBulletKind)Bullet,
                BulletCharacter = marker.Character, StartAt = markerEdited ? marker.StartAt : source.StartAt,
                Numbering = marker.Numbering, BulletAppearance = appearance, PictureBullet = marker.PictureBullet,
                ListLevel = binding is null ? ListMarker.Level : source.ListLevel,
                LeftIndent = left, RightIndent = right, FirstLineIndent = indent, SpaceBefore = before, SpaceAfter = after,
                LineSpacingPoints = spacing, LineSpacingRatio = spacing is null ? source.LineSpacingRatio : null
            };
            if (binding is not null && (markerEdited || binding.Level != ListMarker.Level))
            {
                var local = (binding.Local ?? SlideParagraphFormatting.Empty).Track(paragraph, source);
                if (markerEdited) local = local with { Bullet = marker };
                paragraph = paragraph with { Placeholder = binding with { Level = ListMarker.Level, Local = local } };
            }
            var existing = _source.TextBox ?? SlideTextBox.DefaultFor(_source.Kind);
            box = existing with
            {
                LeftInset = insetLeft, TopInset = insetTop, RightInset = insetRight, BottomInset = insetBottom,
                Columns = columns, ColumnGap = gap, Wrap = Wrap, Fit = (SlideTextFit)Fit,
                Direction = (SlideTextDirection)Direction, RightToLeftColumns = ColumnOrder == 1,
                FontScale = Fit == (int)SlideTextFit.ShrinkText ? existing.FontScale : 1,
                LineSpaceReduction = Fit == (int)SlideTextFit.ShrinkText ? existing.LineSpaceReduction : 0
            };
            if (box == SlideTextBox.DefaultFor(_source.Kind) && _source.TextBox is null) box = null;
            return true;
        }

        private void PreviewLayout()
        {
            if (_source is not { } source || _model is not { } model || !Build(out var paragraph, out var box)) return;
            try
            {
                var shape = source.WithRichText(new(model.Paragraphs.SetItem(_index, paragraph))) with { TextBox = box };
                Status = DescribeFit(PowerPointSdk.InspectTextFit(shape));
            }
            catch (InvalidDataException error) { Status = error.Message; }
        }

        private static string DescribeFit(SlideTextFitPreview fit)
        {
            string dimensions = $"{fit.Bounds.Width:0.##} × {fit.Bounds.Height:0.##} 磅 · 字号 {fit.FontScale:0.#%}";
            return fit.HasOverflow ? dimensions + " · 有文字超出边框" : dimensions;
        }

        private bool Save(SlideRichText rich, SlideTextBox? box)
        {
            if (!CanEdit || _source is not { } source || _owner.CurrentSlide is not { } slide) return false;
            ImmutableArray<RasterAsset> assets = IsPicture && ListMarker.DraftAsset is { } asset ? [asset] : [];
            bool saved;
            string status = "富文本已应用。";
            try
            {
                if (_cell is { } cell)
                {
                    if (_owner._tableFocus != cell || _owner.SelectedObject is not { Table: { } table } selected ||
                        selected.Id != source.Id || _cellSource is not { } previous || table.Rows[cell.Top].Cells[cell.Left] != previous)
                    { Status = "当前版本发生变化，请重新选择单元格。"; return false; }
                    var updated = table.WithCell(cell.Top, cell.Left, previous.WithRichText(rich));
                    saved = updated == table || _owner.Execute(new SetSlideTable(slide.Id, source.Id, updated, ResizeWithTable: false)
                    {
                        AddAssets = assets
                    });
                }
                else
                {
                    var candidate = source.WithRichText(rich) with { TextBox = box };
                    var fit = PowerPointSdk.InspectTextFit(candidate);
                    var shape = candidate with { Bounds = fit.Bounds };
                    saved = shape == source || _owner.ChangeSlide(slide with { Objects = slide.Objects.Replace(source, shape) }, assets);
                    status = "已应用 · " + DescribeFit(fit);
                }
            }
            catch (InvalidDataException error) { Status = error.Message; return false; }
            if (!saved) { Status = "当前版本发生变化，请重新选择文本。"; return false; }
            Dirty = false;
            Status = status;
            return true;
        }

        private void Edit<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? property = null)
        { if (Set(ref field, value, property) && !_loading && CanEdit) Dirty = true; }

        private static string Number(double value) => value.ToString("G", CultureInfo.CurrentCulture);
        private static bool Required(string text, double minimum, double maximum, out double result) =>
            InspectorNumber(text, out result) && result >= minimum && result <= maximum;
        private static bool Optional(string text, double minimum, double maximum, out double? value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            if (!Required(text, minimum, maximum, out double parsed)) return false;
            value = parsed;
            return true;
        }
    }
}
