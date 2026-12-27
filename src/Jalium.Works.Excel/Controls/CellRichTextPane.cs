using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Excel;

/// <summary>A templateable editor for the character runs of a worksheet cell.</summary>
[TemplatePart(Name = "PART_CellRichTextSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_CellRichTextInput", Type = typeof(TextBox))]
public sealed class CellRichTextPane : Control
{
    private static readonly DependencyPropertyKey StateKey = DependencyProperty.RegisterReadOnly(nameof(TemplateState),
        typeof(object), typeof(CellRichTextPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = StateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);

    private FrameworkElement? _surface;
    private TextBox? _text;
    private EditorComposition? _composition;
    private Action<string>? _accepted;

    static CellRichTextPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(CellRichTextPane),
        new FrameworkPropertyMetadata(typeof(CellRichTextPane)));

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        _composition?.Dispose();
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_CellRichTextSurface") as FrameworkElement;
        _text = GetTemplateChild("PART_CellRichTextInput") as TextBox;
        _composition = _text is { } field ? new(field) : null;
        if (_composition is not null)
            _composition.Accepted += (_, _) => { if (_text is { } input) _accepted?.Invoke(input.Text); };
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    internal bool IsComposing => _composition?.IsComposing == true;
    internal bool IsProvisional => _composition?.IsProvisional == true;
    internal void CancelComposition() => _composition?.Cancel();

    internal void SetTemplateState(object state, Action<string> accepted)
    {
        _accepted = accepted;
        SetValue(StateKey, state);
        if (_surface is not null) _surface.DataContext = state;
    }

    internal (int Start, int Length) Selection(string value)
    {
        if (_text is not { SelectionLength: > 0 } input) return (0, value.Length);
        int first = Math.Clamp(input.SelectionStart, 0, input.Text.Length);
        int last = Math.Clamp(first + input.SelectionLength, first, input.Text.Length);
        int start = Math.Min(value.Length, input.Text[..first].ReplaceLineEndings("\n").Length);
        int end = Math.Min(value.Length, input.Text[..last].ReplaceLineEndings("\n").Length);
        return (start, end - start);
    }
}

public partial class ExcelEditor
{
    private CellRichTextPane? _cellRichTextPane;

    private sealed class CellRichTextTools : Bindable
    {
        private readonly ExcelEditor _owner;
        private Guid _sheetId;
        private CellAddress _address;
        private Cell? _source;
        private WorksheetRichText _initial = new([]);
        private WorksheetRichText _draft = new([]);
        private bool _open, _dirty;
        private string _content = "", _points = "", _family = "", _color = "", _status = "";

        internal CellRichTextTools(ExcelEditor owner)
        {
            _owner = owner;
            Open = new(OpenCell, () => TryTarget(out _, out _, out _));
            Back = new(() => { if (ApplyDraft()) Reset(); });
            Discard = new(Reset);
            Apply = new(() => ApplyDraft(), () => _dirty);
            Mark = new(value => { if (value is string name) Toggle(name); }, _ => _open && Content.Length != 0);
            Format = new(ApplyCharacterFormat, () => _open && Content.Length != 0);
        }

        public WorksCommand Open { get; }
        public WorksCommand Back { get; }
        public WorksCommand Discard { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Mark { get; }
        public WorksCommand Format { get; }
        public Visibility Visibility => UiState.Visible(_open);
        public Visibility WholeCellVisibility => UiState.Visible(!_open);
        public Visibility DiscardVisibility => UiState.Visible(_dirty);
        internal bool Dirty => _dirty;
        public string Address => _address.ToString();
        public bool IsInputReadOnly => _owner.ActiveSheet is not { } sheet || !WorksheetProtectionPolicy.CanWriteCell(sheet, _address);
        public string Points { get => _points; set => Set(ref _points, value); }
        public string Family { get => _family; set => Set(ref _family, value); }
        public string Color { get => _color; set => Set(ref _color, value); }
        public string Status { get => _status; private set => Set(ref _status, value); }
        public CellFontSample Sample
        {
            get
            {
                var calculation = _owner._calculation;
                var style = DocumentOutput.ResolveWorksheetFont(calculation?.BaseCellStyle(_sheetId, _address), calculation?.GridFont) ?? new();
                var text = DraftForText();
                return new(text.PlainText, style) { RichText = text, Theme = calculation?.FontTheme, Palette = calculation?.CellPalette };
            }
        }

        public string Content
        {
            get => _content;
            set
            {
                if (_owner._cellRichTextPane?.IsProvisional != true) AcceptContent(value);
            }
        }

        internal void AcceptContent(string value)
        {
            value = value.ReplaceLineEndings("\n");
            if (!Set(ref _content, value, nameof(Content))) return;
            Status = "";
            Changed();
        }

        private bool TryTarget(out Worksheet sheet, out CellAddress address, out Cell? cell)
        {
            sheet = _owner.ActiveSheet!;
            address = default;
            cell = null;
            if (_owner._cellRichTextPane is null || !_owner.CanEdit || _owner.HasSheetGroup || sheet is null ||
                sheet.Protection is { AllowFormatting: false } || _owner._grid is not { } grid) return false;
            var merge = sheet.MergeAt(grid.Anchor);
            address = merge?.Anchor ?? grid.Anchor;
            if (grid.SelectionSet.Areas.Length != 1 || grid.Selection.Count != 1 && grid.Selection != merge?.Range ||
                sheet.ArrayFormulaAt(address) is not null || sheet.PivotAt(address) is not null ||
                _owner._calculation?.SpillAt(sheet.Id, address) is not null) return false;
            cell = sheet.Cells.GetValueOrDefault(address);
            return cell is null || !cell.IsFormula && cell.RichValue is null && FormulaValue.FromCell(cell).Kind is FormulaValueKind.Text or FormulaValueKind.Blank;
        }

        private void OpenCell()
        {
            if (!_owner.TryCommitPendingInput() || !TryTarget(out var sheet, out var address, out var cell)) return;
            _sheetId = sheet.Id;
            _address = address;
            _open = true;
            Load(cell);
            Notify(nameof(Visibility)); Notify(nameof(WholeCellVisibility)); Notify(nameof(Address)); Notify(nameof(IsInputReadOnly));
        }

        internal void Refresh()
        {
            Open.Requery();
            if (!_open) return;
            if (!TryTarget(out var sheet, out var address, out var cell) || sheet.Id != _sheetId || address != _address)
            {
                if (!_dirty) Reset();
                return;
            }
            if (!_dirty && _source != cell) Load(cell);
            Notify(nameof(Sample));
            Notify(nameof(IsInputReadOnly));
        }

        internal void Reset()
        {
            if (!_open) return;
            _owner._cellRichTextPane?.CancelComposition();
            _open = _dirty = false;
            _source = null;
            _draft = _initial = new([]);
            Notify(nameof(Visibility)); Notify(nameof(WholeCellVisibility)); Notify(nameof(DiscardVisibility));
        }

        private void Load(Cell? cell)
        {
            _source = cell;
            _initial = cell?.RichText ?? WorksheetRichText.FromPlainText(cell is null ? "" : FormulaValue.FromCell(cell).Text ?? "");
            _draft = _initial;
            _content = _draft.PlainText.ReplaceLineEndings("\n");
            Points = Family = Color = Status = "";
            _dirty = false;
            Notify(nameof(Content)); Notify(nameof(Sample)); Notify(nameof(DiscardVisibility));
            Mark.Requery(); Format.Requery(); Apply.Requery();
        }

        private WorksheetRichText DraftForText() => _draft.EditText(Content);

        private void Changed()
        {
            bool dirty = Content != _initial.PlainText.ReplaceLineEndings("\n") || !_initial.Runs.SequenceEqual(_draft.Runs);
            if (_dirty != dirty)
            {
                _dirty = dirty;
                Notify(nameof(DiscardVisibility));
                Apply.Requery();
            }
            Notify(nameof(Sample));
            Mark.Requery(); Format.Requery();
        }

        private void Toggle(string mark)
        {
            var basis = _owner._calculation?.BaseCellStyle(_sheetId, _address) ?? new();
            var font = basis.FontDetails ?? new();
            FormatRange(style => mark switch
            {
                "Bold" => style with { Bold = !(style.Bold ?? basis.Bold) },
                "Italic" => style with { Italic = !(style.Italic ?? basis.Italic) },
                "Underline" => style with { Underline = (style.Underline ?? font.Underline) == WorksheetUnderline.None
                    ? WorksheetUnderline.Single : WorksheetUnderline.None },
                "Strike" => style with { StrikeThrough = !(style.StrikeThrough ?? font.StrikeThrough) },
                "Superscript" => style with { Baseline = (style.Baseline ?? font.Baseline) == WorksheetFontBaseline.Superscript
                    ? WorksheetFontBaseline.Baseline : WorksheetFontBaseline.Superscript },
                "Subscript" => style with { Baseline = (style.Baseline ?? font.Baseline) == WorksheetFontBaseline.Subscript
                    ? WorksheetFontBaseline.Baseline : WorksheetFontBaseline.Subscript },
                _ => style
            });
        }

        private void ApplyCharacterFormat()
        {
            double? points = null;
            string family = Family.Trim();
            string? color = WorksheetCellColor.Normalize(Color.Trim());
            if (Points.Length != 0)
            {
                if (!double.TryParse(Points, NumberStyles.Float, CultureInfo.CurrentCulture, out double parsed) || parsed is not (>= 1 and <= 409))
                { Status = "字号可填写 1 至 409 磅。"; return; }
                points = parsed;
            }
            if (family.Length != 0 && !WorksheetThemeFontFamily.ValidFamily(family) || Color.Length != 0 && color is null)
            { Status = "请检查字体名称和颜色值，例如 #21684D。"; return; }
            if (points is null && family.Length == 0 && color is null) return;
            FormatRange(style => style with
            {
                FontFamily = family.Length == 0 ? style.FontFamily : family, PointSize = points ?? style.PointSize,
                Theme = family.Length == 0 ? style.Theme : WorksheetThemeFontRole.None,
                Color = color is null ? style.Color : new(WorksheetColorSource.Rgb, color)
            });
        }

        private void FormatRange(Func<WorksheetCharacterStyle, WorksheetCharacterStyle> change)
        {
            if (Content.Length == 0 || _owner._cellRichTextPane?.IsComposing == true) return;
            var (start, length) = _owner._cellRichTextPane?.Selection(Content) ?? (0, Content.Length);
            var edited = DraftForText().Format(start, length, change);
            try { edited.Validate(Content); }
            catch (InvalidDataException error) { Status = error.Message; return; }
            _draft = edited;
            Status = "";
            Changed();
        }

        internal bool ApplyDraft()
        {
            if (!_open) return true;
            if (_owner._cellRichTextPane?.IsComposing == true) { Status = "请先确认或取消当前的输入法选词。"; return false; }
            if (!_dirty) return true;
            if (_owner._tools.Validation.AcceptReviewVisibility == Visibility.Visible) return false;
            if (_owner.ActiveSheet is not { } sheet || sheet.Id != _sheetId || sheet.Cells.GetValueOrDefault(_address) != _source)
            { Status = "单元格已更新。请重新打开该单元格。"; return false; }
            try
            {
                var draft = DraftForText();
                var edit = ExcelSdk.PlanCellRichText(sheet, _address, draft);
                if (edit.Values[_address] == _source)
                {
                    Load(_source);
                    return true;
                }
                _owner.SubmitValidatedInput(edit, () =>
                {
                    Load(_owner.ActiveSheet?.Cells.GetValueOrDefault(_address));
                    Status = "已应用。";
                });
            }
            catch (InvalidDataException error) { Status = error.Message; }
            return !_dirty;
        }
    }
}
