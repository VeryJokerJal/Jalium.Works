using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Pdf;

/// <summary>A replaceable form-reading and filling pane for a PDF reader host.</summary>
public sealed class PdfFormPane : Control
{
    private readonly FormTools _tools;

    static PdfFormPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfFormPane), new FrameworkPropertyMetadata(typeof(PdfFormPane)));

    private static readonly DependencyPropertyKey TemplateStatePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(PdfFormPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStatePropertyKey.DependencyProperty;
    public object TemplateState => _tools;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FormTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FieldRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OptionRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(PdfFormChoice))]
    public PdfFormPane()
    {
        _tools = new(this);
        SetValue(TemplateStatePropertyKey, _tools);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_FormSurface") is FrameworkElement surface) surface.DataContext = _tools;
    }

    internal event EventHandler? Dismissed;
    internal event EventHandler<PdfFormWidget?>? LocationRequested;
    internal event EventHandler<ImmutableArray<PdfFormEdit>>? DraftChanged;
    internal event EventHandler? BrowseCopyRequested;
    internal event EventHandler<CopyRequest>? SaveRequested;
    internal void ShowForm(PdfFormReport? form, ImmutableArray<PdfFormEdit> drafts) => _tools.SetForm(form, drafts);
    internal void ShowStatus(string text) => _tools.Status = text;
    internal void SetBusy(bool busy) => _tools.Busy = busy;
    internal void SuggestCopyPath(string path) => _tools.SuggestCopyPath(path);
    internal void SetCopyPath(string path) => _tools.CopyPath = path;

    internal sealed record CopyRequest(string Destination, ImmutableArray<PdfFormEdit> Edits);

    private sealed class FormTools : Bindable
    {
        private readonly PdfFormPane _owner;
        private PdfFormReport? _form;
        private readonly Dictionary<string, PdfFormEdit> _drafts = new(StringComparer.Ordinal);
        private ImmutableArray<FieldRow> _rows = [];
        private ImmutableArray<OptionRow> _options = [];
        private FieldRow? _selected;
        private string _query = "", _status = "", _text = "";
        private string _suggestedCopy = "", _copyPath = "";
        private OptionRow? _option;
        private bool _checked, _busy, _copyOpen;

        internal FormTools(PdfFormPane owner)
        {
            _owner = owner;
            CloseCommand = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            BackCommand = new(() => Selected = null, () => !_busy);
            StageCommand = new(() => Stage(ReadInput()), () => !_busy && !_copyOpen && Active is { CanFill: true });
            ClearCommand = new(() => Stage([]), () => !_busy && !_copyOpen && Active is { CanFill: true, IsRequired: false });
            SaveCommand = new(() =>
            {
                if (CopyPath.Length == 0) CopyPath = _suggestedCopy;
                CopyOpen = true;
            }, () => !_busy && !_copyOpen && _drafts.Count > 0);
            BrowseCopyCommand = new(() => owner.BrowseCopyRequested?.Invoke(owner, EventArgs.Empty), () => !_busy && _copyOpen);
            CancelCopyCommand = new(() => CopyOpen = false, () => !_busy && _copyOpen);
            WriteCopyCommand = new(() => owner.SaveRequested?.Invoke(owner, new(CopyPath, [.. _drafts.Values])),
                () => !_busy && _copyOpen && _drafts.Count > 0 && !string.IsNullOrWhiteSpace(CopyPath));
        }

        private PdfFormField? Active => _selected?.Field;
        private bool UseText => Active is { Kind: PdfFormFieldKind.Text } || Active is { AllowsCustomValue: true };
        private bool UseCheck => Active is { Kind: PdfFormFieldKind.CheckBox, Choices.Length: 1 };

        internal bool Busy { set { if (Set(ref _busy, value)) Requery(); } }
        public WorksCommand CloseCommand { get; }
        public WorksCommand BackCommand { get; }
        public WorksCommand StageCommand { get; }
        public WorksCommand ClearCommand { get; }
        public WorksCommand SaveCommand { get; }
        public WorksCommand BrowseCopyCommand { get; }
        public WorksCommand CancelCopyCommand { get; }
        public WorksCommand WriteCopyCommand { get; }
        public ImmutableArray<FieldRow> Rows => _rows;
        public ImmutableArray<OptionRow> Options => _options;
        public string PageSummary => _form is null ? "" : $"{_form.Fields.Length} 个字段";
        public string DraftSummary => _drafts.Count > 0 ? $"{_drafts.Count} 个字段待保存" : "";
        public Visibility DraftVisibility => UiState.Visible(_drafts.Count > 0);
        public Visibility CopyEditor => UiState.Visible(_copyOpen);
        public Visibility CopyButton => UiState.Visible(!_copyOpen);
        public Visibility Listing => UiState.Visible(Active is null && !_copyOpen);
        public Visibility Editor => UiState.Visible(Active is not null && !_copyOpen);
        public Visibility Editable => UiState.Visible(Active is { CanFill: true });
        public Visibility ReadOnly => UiState.Visible(Active is { CanFill: false });
        public Visibility TextEditor => UiState.Visible(Active is { CanFill: true } && UseText);
        public Visibility CheckEditor => UiState.Visible(Active is { CanFill: true } && UseCheck);
        public Visibility ChoiceEditor => UiState.Visible(Active is { CanFill: true, AllowsMultiple: false } && !UseText && !UseCheck);
        public Visibility MultipleEditor => UiState.Visible(Active is { CanFill: true, AllowsMultiple: true });
        public Visibility StatusVisibility => UiState.Visible(_status.Length > 0);
        public Visibility CandidateVisibility => UiState.Visible(Active is { AllowsCustomValue: true } && !_options.IsEmpty);
        public string Caption => Active?.Label ?? "";
        public string FieldName => Active is { } descriptor && descriptor.Name != descriptor.Label ? descriptor.Name : "";
        public Visibility NameVisibility => UiState.Visible(FieldName.Length > 0);
        public string Constraint
        {
            get
            {
                if (Active is not { } descriptor) return "";
                if (descriptor.Restriction is { } reason) return reason;
                var pieces = new List<string>();
                if (descriptor.IsRequired) pieces.Add("必填");
                if (descriptor.MaxLength is { } size) pieces.Add($"最多 {size} 个字符");
                if (descriptor.AllowsMultiple) pieces.Add("可选择多项");
                return string.Join(" · ", pieces);
            }
        }
        public Visibility ConstraintVisibility => UiState.Visible(Constraint.Length > 0);
        public string Readout => Active is { Values.Length: > 0 } descriptor ? string.Join("、", descriptor.Values) : "当前无值";
        public double TextHeight => Active?.IsMultiline == true ? 96 : 36;
        public bool AcceptsReturn => Active?.IsMultiline == true;
        public bool Checked { get => _checked; set => Set(ref _checked, value); }
        public string Text { get => _text; set => Set(ref _text, value); }
        public string CopyPath { get => _copyPath; set { if (Set(ref _copyPath, value ?? "")) WriteCopyCommand.Requery(); } }

        private bool CopyOpen
        {
            set
            {
                if (!Set(ref _copyOpen, value)) return;
                Notify(nameof(CopyEditor));
                Notify(nameof(CopyButton));
                RefreshDetails();
            }
        }

        internal void SuggestCopyPath(string path)
        {
            if (_suggestedCopy == path) return;
            _suggestedCopy = path;
            CopyPath = path;
            CopyOpen = false;
        }

        public OptionRow? SelectedOption
        {
            get => _option;
            set { if (Set(ref _option, value) && value is not null && Active is { AllowsCustomValue: true }) Text = value.Value; }
        }

        public string Status
        {
            get => _status;
            set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); }
        }

        public string Query
        {
            get => _query;
            set { if (Set(ref _query, value ?? "")) RefreshRows(); }
        }

        public FieldRow? Selected
        {
            get => _selected;
            set
            {
                if (_busy || _copyOpen || !Set(ref _selected, value)) return;
                if (value is { Field: { } descriptor })
                {
                    var saved = _drafts.GetValueOrDefault(descriptor.Name)?.Values ?? descriptor.Values;
                    _options = [.. descriptor.Choices.Select(option => new OptionRow(option, saved.Contains(option.Value)))];
                    _option = _options.FirstOrDefault(option => option.Checked);
                    Notify(nameof(Options));
                    Notify(nameof(SelectedOption));
                    Text = saved.Length > 0 ? saved[0] : "";
                    Checked = !saved.IsEmpty;
                    _owner.LocationRequested?.Invoke(_owner, descriptor.Widgets.FirstOrDefault());
                }
                else _owner.LocationRequested?.Invoke(_owner, null);
                RefreshDetails();
            }
        }

        internal void SetForm(PdfFormReport? form, ImmutableArray<PdfFormEdit> drafts)
        {
            _form = form;
            _drafts.Clear();
            foreach (var pending in drafts) _drafts[pending.Name] = pending;
            CopyOpen = false;
            Set(ref _selected, null, nameof(Selected));
            Query = "";
            Status = form is null ? "" : form.Notices.Length > 0 ? string.Join("\n", form.Notices) :
                form.Fields.IsEmpty ? "此 PDF 没有 AcroForm 字段。" : "";
            Notify(nameof(PageSummary));
            Notify(nameof(DraftSummary));
            Notify(nameof(DraftVisibility));
            RefreshRows();
            RefreshDetails();
        }

        private void RefreshRows()
        {
            string match = _query.Trim();
            _rows = _form is null ? [] : [.. _form.Fields.Where(field => match.Length == 0 ||
                field.Name.Contains(match, StringComparison.OrdinalIgnoreCase) || field.Label.Contains(match, StringComparison.OrdinalIgnoreCase))
                .Select(field => new FieldRow(field, _drafts.ContainsKey(field.Name)))];
            Notify(nameof(Rows));
        }

        private void RefreshDetails()
        {
            foreach (var property in new[] { nameof(Listing), nameof(Editor), nameof(Editable), nameof(ReadOnly),
                nameof(TextEditor), nameof(CheckEditor), nameof(ChoiceEditor), nameof(MultipleEditor), nameof(CandidateVisibility),
                nameof(Caption), nameof(FieldName), nameof(NameVisibility), nameof(Constraint), nameof(ConstraintVisibility),
                nameof(Readout), nameof(TextHeight), nameof(AcceptsReturn) })
                Notify(property);
            Requery();
        }

        private void Requery()
        {
            StageCommand.Requery();
            ClearCommand.Requery();
            BackCommand.Requery();
            SaveCommand.Requery();
            BrowseCopyCommand.Requery();
            CancelCopyCommand.Requery();
            WriteCopyCommand.Requery();
        }

        private ImmutableArray<string> ReadInput()
        {
            if (UseText) return Text.Length > 0 ? [Text] : [];
            if (UseCheck) return Checked ? [Active!.Choices[0].Value] : [];
            if (Active?.AllowsMultiple == true) return [.. _options.Where(option => option.Checked).Select(option => option.Value)];
            return SelectedOption is { } selected ? [selected.Value] : [];
        }

        private void Stage(ImmutableArray<string> values)
        {
            if (Active is not { CanFill: true } field) return;
            if (field.IsRequired && (values.IsEmpty || values.All(string.IsNullOrWhiteSpace)))
            {
                Status = "请填写必填字段。";
                return;
            }
            if (values.SequenceEqual(field.Values, StringComparer.Ordinal)) _drafts.Remove(field.Name);
            else _drafts[field.Name] = new(field.Name, values);
            _owner.DraftChanged?.Invoke(_owner, [.. _drafts.Values]);
            Selected = null;
            Status = "";
            Notify(nameof(DraftSummary));
            Notify(nameof(DraftVisibility));
            RefreshRows();
            Requery();
        }
    }

    private sealed class FieldRow(PdfFormField descriptor, bool changed)
    {
        internal PdfFormField Field => descriptor;
        public string Label => descriptor.Label;
        public string Detail
        {
            get
            {
                var description = descriptor.Kind switch
                {
                    PdfFormFieldKind.Text => "文本",
                    PdfFormFieldKind.CheckBox => "复选",
                    PdfFormFieldKind.Radio => "单选",
                    PdfFormFieldKind.Choice => "选项",
                    PdfFormFieldKind.PushButton => "按钮",
                    PdfFormFieldKind.Signature => "签名",
                    _ => "字段"
                };
                if (!descriptor.Widgets.IsEmpty) description += $" · 第 {descriptor.Widgets[0].PageNumber} 页";
                return description + (changed ? " · 待保存" : descriptor.IsRequired ? " · 必填" : "");
            }
        }
        public override string ToString() => Label;
    }

    private sealed class OptionRow(PdfFormChoice source, bool initial) : Bindable
    {
        private bool _checked = initial;
        public string Label => source.Label;
        public string Value => source.Value;
        public bool Checked { get => _checked; set => Set(ref _checked, value); }
        public override string ToString() => Label;
    }
}
