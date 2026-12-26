using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordPageView
{
    private FrameworkElement? _characterPanel;
    private TextBox? _fontField, _sizeField, _colorField, _spacingField;
    private bool _showHiddenText;
    private WordCharacterFormatChange? _typingFormat;
    private WordPageTextSelection? _formattingSelection;
    private ImmutableArray<WordTextRange> _restoreFormattingSelection = [];

    private void BindCharacterFields()
    {
        _characterPanel = GetTemplateChild("PART_CharacterPanel") as FrameworkElement;
        _fontField = GetTemplateChild("PART_CharacterFont") as TextBox;
        _sizeField = GetTemplateChild("PART_CharacterSize") as TextBox;
        _colorField = GetTemplateChild("PART_CharacterColor") as TextBox;
        _spacingField = GetTemplateChild("PART_CharacterSpacing") as TextBox;
        foreach (var field in new[] { _fontField, _sizeField, _colorField, _spacingField })
            if (field is not null) field.KeyDown += CharacterFieldKey;
    }

    private void UnbindCharacterFields()
    {
        foreach (var field in new[] { _fontField, _sizeField, _colorField, _spacingField })
            if (field is not null) field.KeyDown -= CharacterFieldKey;
        _characterPanel = null;
        _fontField = _sizeField = _colorField = _spacingField = null;
    }

    private void CharacterFieldKey(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            _tools.Character.NotifyFields();
            FocusPageInput();
            args.Handled = true;
            return;
        }
        if (args.Key != Key.Enter || sender is not TextBox field) return;
        args.Handled = true;

        string value = field.Text.Trim();
        if (value.Length == 0) return;
        WordCharacterFormatChange change;
        if (ReferenceEquals(field, _fontField)) change = new(Font: value);
        else if (ReferenceEquals(field, _colorField)) change = new(Color: value.StartsWith('#') ? value : "#" + value);
        else if (double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out double number) ||
                 double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            change = ReferenceEquals(field, _sizeField) ? new(PointSize: number) : new(CharacterSpacing: number);
        else
        {
            _tools.Message = "请输入有效的磅值。";
            return;
        }
        if (ApplyCharacterFormatting(change)) FocusPageInput();
    }

    private WordCharacterFormatChange? CurrentCharacterFormat()
    {
        if (!_editing || _snapshot is not { Document: TextDocument } snapshot || _editPoint is null) return null;
        var selection = _textLayout is { } layout ? ActiveSelection(layout) : null;
        var value = WordCharacterFormatting.Inspect(snapshot, selection, _editPoint);
        return selection is null && _typingFormat is { } pending ? value?.Overlay(pending) ?? pending : value;
    }

    private void RefreshCharacterFormatting()
    {
        if (_tools.Character.IsOpen && !_trackingText)
            _tools.Character.SetCurrent(CurrentCharacterFormat());
    }

    private bool ApplyCharacterFormatting(WordCharacterFormatChange change)
    {
        if (!_editing || HasInputComposition || _editPoint is null || _textLayout is not { } layout ||
            _snapshot is not { } snapshot || EditingHost is not { } host) return false;
        try
        {
            EndTyping();
            var selection = ActiveSelection(layout);
            if (selection is null)
            {
                if (snapshot.Document is TextDocument { EditingProtection: { RestrictFormatting: true, IsActive: true } })
                    throw new UnauthorizedAccessException("当前文档限制字符格式。");
                var normalized = change.Normalize();
                _typingFormat = _typingFormat?.Overlay(normalized) ?? normalized;
                RefreshCharacterFormatting();
            }
            else
            {
                if (WordCharacterFormatting.Prepare(snapshot, selection, change, host.PageRevisionAuthor) is not { } edit)
                {
                    _tools.Character.NotifyFields();
                    return true;
                }
                _formattingSelection = selection;
                try { host.ApplyFixedPageEdit(snapshot, edit, null); }
                finally { _formattingSelection = null; }
            }
            _tools.Message = "";
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _tools.Message = error.Message;
            return false;
        }
    }

    private void ToggleHiddenText()
    {
        if (_snapshot is not { } snapshot || !_editing || HasInputComposition) return;
        _restoreFormattingSelection = _textLayout is { } layout ? ActiveSelection(layout)?.Ranges ?? [] : [];
        FinishTextDrag();
        _multipleSelection = null;
        _selectionAnchor = _editPoint;
        _selectionFocus = null;
        _textLayout = null;
        ReleasePreview();
        _pageRequest.Cancel();
        _showHiddenText = !_showHiddenText;
        _tools.Character.NotifyHiddenVisibility();
        _ = LoadAsync(snapshot, _page, _editPoint, refreshEdit: true);
    }

    private sealed class HighlightOption(TextHighlightColor value, string label)
    {
        public string Label { get; } = label;
        public Brush? Brush { get; } = TextCharacterEffects.Color(value) is { } color ? UiState.Brush(color) : null;
        internal TextHighlightColor Value { get; } = value;
    }

    private sealed class CharacterTools : Bindable
    {
        private static readonly HighlightOption[] Options =
        [
            new(TextHighlightColor.None, "无高亮"), new(TextHighlightColor.Yellow, "黄色"), new(TextHighlightColor.Green, "绿色"),
            new(TextHighlightColor.Cyan, "青色"), new(TextHighlightColor.Magenta, "品红"), new(TextHighlightColor.Blue, "蓝色"),
            new(TextHighlightColor.Red, "红色"), new(TextHighlightColor.DarkBlue, "深蓝"), new(TextHighlightColor.DarkCyan, "深青"),
            new(TextHighlightColor.DarkGreen, "深绿"), new(TextHighlightColor.DarkMagenta, "深品红"), new(TextHighlightColor.DarkRed, "深红"),
            new(TextHighlightColor.DarkYellow, "深黄"), new(TextHighlightColor.DarkGray, "深灰"), new(TextHighlightColor.LightGray, "浅灰"),
            new(TextHighlightColor.Black, "黑色"), new(TextHighlightColor.White, "白色")
        ];

        private readonly WordPageView _owner;
        private WordCharacterFormatChange? _current;
        internal bool IsOpen { get; private set; }

        internal CharacterTools(WordPageView owner)
        {
            _owner = owner;
            TogglePanel = new(() =>
            {
                IsOpen = !IsOpen;
                Notify(nameof(PanelVisibility));
                Notify(nameof(PanelOpen));
                owner.RefreshCharacterFormatting();
                owner.FocusPageInput();
            }, () => owner._editing);
            Bold = new(() => Apply(new(Bold: owner.CurrentCharacterFormat()?.Bold != true)));
            Italic = new(() => Apply(new(Italic: owner.CurrentCharacterFormat()?.Italic != true)));
            Underline = new(() => Apply(new(Underline: owner.CurrentCharacterFormat()?.Underline != true)));
            Superscript = new(() => Apply(new(Baseline: IsSuperscript ? TextBaseline.Normal : TextBaseline.Superscript)));
            Subscript = new(() => Apply(new(Baseline: IsSubscript ? TextBaseline.Normal : TextBaseline.Subscript)));
            SetEmphasis = new(parameter =>
            {
                if (parameter is string name && Enum.TryParse<TextEmphasisMark>(name, out var mark) && Enum.IsDefined(mark))
                    Apply(new() { Emphasis = mark });
            });
            Hide = new(() => Apply(new(Hidden: !IsHidden)));
            Reveal = new(owner.ToggleHiddenText);
        }

        public WorksCommand TogglePanel { get; }
        public WorksCommand Bold { get; }
        public WorksCommand Italic { get; }
        public WorksCommand Underline { get; }
        public WorksCommand Superscript { get; }
        public WorksCommand Subscript { get; }
        public WorksCommand SetEmphasis { get; }
        public WorksCommand Hide { get; }
        public WorksCommand Reveal { get; }

        public bool PanelOpen => IsOpen;
        public Visibility ButtonVisibility => UiState.Visible(_owner._editing);
        public Visibility PanelVisibility => UiState.Visible(IsOpen && _owner._editing);
        public string Font => _current?.Font ?? "";
        public string PointSize => _current?.PointSize?.ToString("0.##", CultureInfo.CurrentCulture) ?? "";
        public string Color => _current?.Color ?? "";
        public string Spacing => _current?.CharacterSpacing?.ToString("0.##", CultureInfo.CurrentCulture) ?? "";
        public bool IsBold => _current?.Bold == true;
        public bool IsItalic => _current?.Italic == true;
        public bool IsUnderlined => _current?.Underline == true;
        public bool IsSuperscript => _current?.Baseline == TextBaseline.Superscript;
        public bool IsSubscript => _current?.Baseline == TextBaseline.Subscript;
        public bool IsHidden => _current?.Hidden == true;
        public bool HasNoEmphasis => _current?.Emphasis == TextEmphasisMark.None;
        public bool HasUnderDot => _current?.Emphasis == TextEmphasisMark.UnderDot;
        public bool HasDot => _current?.Emphasis == TextEmphasisMark.Dot;
        public bool HasCircle => _current?.Emphasis == TextEmphasisMark.Circle;
        public bool HasComma => _current?.Emphasis == TextEmphasisMark.Comma;
        public bool ShowingHiddenText => _owner._showHiddenText;
        public IReadOnlyList<HighlightOption> Highlights => Options;
        public HighlightOption? Highlight
        {
            get => _current?.Highlight is { } value ? Options.First(choice => choice.Value == value) : null;
            set { if (value is not null && value.Value != _current?.Highlight) Apply(new(Highlight: value.Value)); }
        }

        internal void SetCurrent(WordCharacterFormatChange? format)
        {
            if (_current == format) return;
            _current = format;
            NotifyFields();
            Notify(nameof(IsBold)); Notify(nameof(IsItalic)); Notify(nameof(IsUnderlined));
            Notify(nameof(IsSuperscript)); Notify(nameof(IsSubscript)); Notify(nameof(IsHidden)); Notify(nameof(Highlight));
            Notify(nameof(HasNoEmphasis)); Notify(nameof(HasUnderDot)); Notify(nameof(HasDot));
            Notify(nameof(HasCircle)); Notify(nameof(HasComma));
        }

        internal void NotifyFields()
        {
            Notify(nameof(Font)); Notify(nameof(PointSize)); Notify(nameof(Color)); Notify(nameof(Spacing));
        }

        internal void EditingChanged()
        {
            Notify(nameof(ButtonVisibility)); Notify(nameof(PanelVisibility));
            TogglePanel.Requery();
        }

        internal void NotifyHiddenVisibility() => Notify(nameof(ShowingHiddenText));

        private void Apply(WordCharacterFormatChange change)
        {
            if (_owner.ApplyCharacterFormatting(change)) _owner.FocusPageInput();
        }
    }
}
