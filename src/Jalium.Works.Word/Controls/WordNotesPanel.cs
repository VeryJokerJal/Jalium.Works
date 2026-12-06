using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public enum WordNoteActionKind { Add, Update, Delete, LocateReference, LocateBody, Settings }

public sealed record WordNoteAction(WordNoteActionKind Kind, TextNoteKind NoteKind, Guid? NoteId = null,
    string? Body = null, TextNoteSettings? Settings = null);

/// <summary>A lookless editor and navigator for Word footnotes and endnotes.</summary>
[TemplatePart(Name = "PART_NoteBody", Type = typeof(TextBox))]
public sealed class WordNotesPanel : Control
{
    private readonly NoteModel _model;
    private TextBox? _noteBody;

    static WordNotesPanel() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordNotesPanel), new FrameworkPropertyMetadata(typeof(WordNotesPanel)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NoteModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NoteRow))]
    public WordNotesPanel() => _model = new(this);

    public static readonly DependencyProperty DocumentProperty = DependencyProperty.Register(nameof(Document), typeof(TextDocument),
        typeof(WordNotesPanel), new PropertyMetadata(null, (owner, _) => ((WordNotesPanel)owner)._model.Refresh()));
    public static readonly DependencyProperty CanModifyProperty = DependencyProperty.Register(nameof(CanModify), typeof(bool),
        typeof(WordNotesPanel), new PropertyMetadata(false, (owner, _) => ((WordNotesPanel)owner)._model.Requery()));

    public TextDocument? Document { get => (TextDocument?)GetValue(DocumentProperty); set => SetValue(DocumentProperty, value); }
    public bool CanModify { get => (bool)GetValue(CanModifyProperty)!; set => SetValue(CanModifyProperty, value); }
    public event EventHandler<WordNoteAction>? ActionRequested;
    public event EventHandler? Dismissed;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_NotesSurface") is FrameworkElement surface) surface.DataContext = _model;
        _noteBody = GetTemplateChild("PART_NoteBody") as TextBox;
    }

    internal string Status { set => _model.Status = value; }
    internal void Select(Guid id) => _model.Selected = _model.Rows.FirstOrDefault(row => row.Entry.Note.Id == id);

    internal void RevealSearchNote(Guid id, TextNoteKind kind, int start, int length)
    {
        if (_model.HasDraft)
        {
            Status = "请先保存当前注释草稿，再定位匹配。";
            return;
        }
        if ((_model.Footnotes ? TextNoteKind.Footnote : TextNoteKind.Endnote) != kind) _model.Switch.Execute(kind.ToString());
        Select(id);
        if (_model.Selected?.Entry.Note is not { } note || _model.Draft != note.Body) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_model.Selected?.Entry.Note != note || _noteBody is not { } body || body.Text != note.Body ||
                start < 0 || length <= 0 || start > body.Text.Length - length) return;
            body.Select(start, length);
        });
    }

    private sealed record NoteRow(TextNoteEntry Entry, string Snippet)
    {
        public string Label => Entry.Label;
        public string Context => $"第 {Entry.SectionNumber:N0} 节";
    }

    private sealed class NoteModel : Bindable
    {
        private static readonly TextListFormat[] Formats = [TextListFormat.Decimal, TextListFormat.DecimalZero,
            TextListFormat.LowerRoman, TextListFormat.UpperRoman, TextListFormat.LowerLetter, TextListFormat.UpperLetter];

        private readonly WordNotesPanel _owner;
        private TextNoteKind _kind;
        private NoteRow? _selected;
        private bool _draftNew, _showSettings, _separator = true;
        private string _draft = "", _start = "1", _status = "";
        private int _format, _restart;

        internal NoteModel(WordNotesPanel owner)
        {
            _owner = owner;
            Close = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            Switch = new(value =>
            {
                if (value is not string name || !Enum.TryParse(name, out TextNoteKind kind) || kind == _kind) return;
                _kind = kind;
                _draftNew = false;
                Selected = null;
                Refresh();
            });
            New = new(() =>
            {
                Selected = null;
                _draftNew = true;
                Draft = "";
                Status = "";
                Requery();
            }, () => owner.CanModify);
            Save = new(() => Request(_draftNew ? WordNoteActionKind.Add : WordNoteActionKind.Update, Draft),
                () => owner.CanModify && (_draftNew || Selected is not null) && !string.IsNullOrWhiteSpace(Draft));
            Delete = new(() => Request(WordNoteActionKind.Delete), () => owner.CanModify && Selected is not null);
            LocateReference = new(() => Request(WordNoteActionKind.LocateReference), () => Selected is not null);
            LocateBody = new(() => Request(WordNoteActionKind.LocateBody), () => Selected is not null);
            ToggleSettings = new(() => { _showSettings = !_showSettings; Notify(nameof(SettingsVisible)); Notify(nameof(ShowSettings)); });
            ApplySettings = new(SaveSettings, () => owner.CanModify && owner.Document is not null);
        }

        public WorksCommand Close { get; }
        public WorksCommand Switch { get; }
        public WorksCommand New { get; }
        public WorksCommand Save { get; }
        public WorksCommand Delete { get; }
        public WorksCommand LocateReference { get; }
        public WorksCommand LocateBody { get; }
        public WorksCommand ToggleSettings { get; }
        public WorksCommand ApplySettings { get; }
        public ObservableCollection<NoteRow> Rows { get; } = [];
        public IReadOnlyList<string> FormatNames { get; } = ["1、2、3", "01、02、03", "i、ii、iii", "I、II、III", "a、b、c", "A、B、C"];
        public IReadOnlyList<string> RestartNames { get; } = ["全文连续", "每节重新编号"];
        public int Format { get => _format; set => Set(ref _format, value); }
        public int Restart { get => _restart; set => Set(ref _restart, value); }
        public string Start { get => _start; set => Set(ref _start, value); }
        public bool Separator { get => _separator; set => Set(ref _separator, value); }
        internal bool HasDraft => Selected is { } row ? Draft != row.Entry.Note.Body : _draftNew && Draft.Length != 0;
        public bool CanModify => _owner.CanModify;
        public bool IsReadOnly => !CanModify;
        public bool ShowSettings => _showSettings;
        public bool Footnotes => _kind == TextNoteKind.Footnote;
        public bool Endnotes => !Footnotes;
        public string Count => $"{Rows.Count:N0} 条{(Footnotes ? "脚注" : "尾注")}";
        public string SaveText => _draftNew ? "插入" : "保存";
        public string DraftTitle => _draftNew ? "新建于当前插入点" : "注释内容";
        public Visibility SettingsVisible => UiState.Visible(ShowSettings);
        public Visibility SeparatorVisible => UiState.Visible(Footnotes);
        public Visibility EmptyVisible => UiState.Visible(Rows.Count == 0);
        public Visibility SelectedVisible => UiState.Visible(Selected is not null);
        public Visibility DraftVisible => UiState.Visible(_draftNew || Selected is not null);
        public string Draft { get => _draft; set { if (Set(ref _draft, value)) Save.Requery(); } }
        public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(StatusVisible)); } }
        public Visibility StatusVisible => UiState.Visible(Status.Length > 0);

        public NoteRow? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                if (value is not null) _draftNew = false;
                Draft = value?.Entry.Note.Body ?? "";
                Status = "";
                Requery();
            }
        }

        internal void Refresh()
        {
            Guid? selected = Selected?.Entry.Note.Id;
            Rows.Clear();
            if (_owner.Document is { } document)
            {
                foreach (var entry in TextNotes.Resolve(document).Where(entry => entry.Note.Kind == _kind))
                {
                    string body = entry.Note.Body.ReplaceLineEndings(" ").Replace('\t', ' ');
                    if (body.Length > 120) body = body[..(char.IsHighSurrogate(body[119]) ? 119 : 120)] + "…";
                    Rows.Add(new(entry, body));
                }
                var numbering = (Footnotes ? document.NoteSettings?.FootnoteNumbering : document.NoteSettings?.EndnoteNumbering) ?? new();
                Format = Array.IndexOf(Formats, numbering.Format);
                Restart = (int)numbering.Restart;
                Start = numbering.Start.ToString(CultureInfo.CurrentCulture);
                Separator = document.NoteSettings?.ShowFootnoteSeparator != false;
            }
            if (selected is { } id) Selected = Rows.FirstOrDefault(row => row.Entry.Note.Id == id);
            if (!_draftNew && Selected is null) Selected = Rows.FirstOrDefault();
            Notify(nameof(Footnotes)); Notify(nameof(Endnotes)); Notify(nameof(Count)); Notify(nameof(EmptyVisible)); Notify(nameof(SeparatorVisible));
            Requery();
        }

        internal void Requery()
        {
            Notify(nameof(IsReadOnly));
            New.Requery(); Save.Requery(); Delete.Requery(); LocateReference.Requery(); LocateBody.Requery(); ApplySettings.Requery();
            Notify(nameof(CanModify)); Notify(nameof(SaveText)); Notify(nameof(DraftTitle)); Notify(nameof(SelectedVisible)); Notify(nameof(DraftVisible));
        }

        private void Request(WordNoteActionKind kind, string? body = null) =>
            _owner.ActionRequested?.Invoke(_owner, new(kind, _kind, Selected?.Entry.Note.Id, body));

        private void SaveSettings()
        {
            if (_owner.Document is not { } document || Format < 0 || Format >= Formats.Length || Restart is < 0 or > 1 ||
                !int.TryParse(Start, NumberStyles.Integer, CultureInfo.CurrentCulture, out int start) || start is < 1 or > 32_767)
            { Status = "起始编号需介于 1 和 32767 之间。"; return; }
            var numbering = new TextNoteNumbering((TextNoteRestart)Restart, Formats[Format], start);
            var settings = document.NoteSettings ?? new();
            settings = Footnotes ? settings with { FootnoteNumbering = numbering, ShowFootnoteSeparator = Separator }
                : settings with { EndnoteNumbering = numbering };
            _owner.ActionRequested?.Invoke(_owner, new(WordNoteActionKind.Settings, _kind, Settings: settings));
        }
    }
}
