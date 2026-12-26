using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Pdf;

/// <summary>A template-driven viewer and editor for annotations on the current PDF page.</summary>
[TemplatePart(Name = "PART_ReviewText", Type = typeof(TextBox))]
public sealed class PdfAnnotationPane : Control
{
    private readonly AnnotationTools _tools;

    static PdfAnnotationPane() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfAnnotationPane),
        new FrameworkPropertyMetadata(typeof(PdfAnnotationPane)));

    private static readonly DependencyPropertyKey TemplateStatePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(PdfAnnotationPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStatePropertyKey.DependencyProperty;
    public object TemplateState => _tools;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AnnotationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AnnotationRow))]
    public PdfAnnotationPane()
    {
        _tools = new AnnotationTools(this);
        SetValue(TemplateStatePropertyKey, _tools);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_AnnotationSurface") is FrameworkElement surface) surface.DataContext = _tools;
    }

    internal event EventHandler? Dismissed;
    internal event EventHandler<PdfAnnotationBox?>? CueChanged;
    internal event EventHandler<PdfAnnotationEdit>? SaveRequested;
    internal PdfAnnotationKind? Placement => _tools.Placement;

    internal bool IsEditing => _tools.IsEditing;
    internal void ShowPage(PdfPageAnnotations data, bool readOnlyReview = false) => _tools.ShowPage(data, readOnlyReview);
    internal void ShowMatch(PdfAnnotationMatch match, int start)
    {
        _tools.ShowMatch(match);
        Dispatcher.BeginInvoke(() =>
        {
            if (!_tools.IsShowing(match.Annotation) || GetTemplateChild("PART_ReviewText") is not TextBox { IsVisible: true } field ||
                field.Text != match.Annotation.Contents) return;
            field.Focus();
            field.Select(start, match.MatchedText.Length);
        });
    }
    internal void SetBusy(bool busy) => _tools.Busy = busy;
    internal void ShowStatus(string status) => _tools.Status = status;
    internal void Reset() => _tools.Reset();
    internal void Place(PdfAnnotationDraft draft) => _tools.Place(draft);

    private sealed class AnnotationTools : Bindable
    {
        private readonly PdfAnnotationPane _owner;
        private bool _canEdit, _busy, _composing;
        private string _status = "", _title = "", _contents = "", _author = "";
        private PdfAnnotationDraft? _draft;
        private PdfAnnotation? _selected;
        private AnnotationRow? _selectedRow;
        private bool _isReply;
        private int _pageNumber;
        private ImmutableArray<AnnotationRow> _rows = [];

        internal AnnotationTools(PdfAnnotationPane owner)
        {
            _owner = owner;
            CloseCommand = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            NoteCommand = new(() => Arm(PdfAnnotationKind.Note), CanStart);
            HighlightCommand = new(() => Arm(PdfAnnotationKind.Highlight), CanStart);
            UnderlineCommand = new(() => Arm(PdfAnnotationKind.Underline), CanStart);
            InkCommand = new(() => Arm(PdfAnnotationKind.Ink), CanStart);
            StampCommand = new(() => Arm(PdfAnnotationKind.Stamp), CanStart);
            CancelCommand = new(() =>
            {
                ClearComposition();
                Status = "";
            }, () => !_busy);
            ReplyCommand = new(() =>
            {
                _isReply = true;
                Title = "回复批注";
                Contents = "";
                Author = "";
                Requery();
            }, () => !_busy && _selected is { CanEdit: true } && !_isReply);
            RemoveCommand = new(() =>
            {
                if (_selected is { } target) RequestSave(new PdfAnnotationEdit.Remove(target.Address));
            }, () => !_busy && _selected is { CanEdit: true } && !_isReply &&
                !_rows.Any(row => row.Value.ReplyTo == _selected.Address));
            SaveCommand = new(Save, () => !_busy && (_draft is not null || _selected is { CanEdit: true }) &&
                (!(_isReply || _draft?.Kind == PdfAnnotationKind.Note) || !string.IsNullOrWhiteSpace(_contents)));
        }

        internal PdfAnnotationKind? Placement { get; private set; }
        internal bool Busy
        {
            set { if (Set(ref _busy, value)) Requery(); }
        }

        public WorksCommand CloseCommand { get; }
        public WorksCommand NoteCommand { get; }
        public WorksCommand HighlightCommand { get; }
        public WorksCommand UnderlineCommand { get; }
        public WorksCommand InkCommand { get; }
        public WorksCommand StampCommand { get; }
        public WorksCommand CancelCommand { get; }
        public WorksCommand ReplyCommand { get; }
        public WorksCommand RemoveCommand { get; }
        public WorksCommand SaveCommand { get; }
        public ImmutableArray<AnnotationRow> Rows => _rows;
        public AnnotationRow? SelectedRow
        {
            get => _selectedRow;
            set
            {
                if (_busy || !Set(ref _selectedRow, value) || value is null) return;
                Select(value.Value);
            }
        }
        internal bool IsEditing => _busy || _draft is not null || _selected is { CanEdit: true };
        internal bool IsShowing(PdfAnnotation annotation) => ReferenceEquals(_selected, annotation);
        public Visibility ComposeVisibility => UiState.Visible(_composing && !TextIsReadOnly);
        public Visibility ReviewVisibility => UiState.Visible(_composing && TextIsReadOnly);
        public Visibility QuoteVisibility => UiState.Visible(Quote.Length != 0);
        public string Quote { get; private set; } = "";
        public string ReviewAuthor => string.IsNullOrWhiteSpace(_author) ? "未署名" : _author;
        public string AuthorInitial => System.Globalization.StringInfo.GetNextTextElement(ReviewAuthor.TrimStart());
        public Visibility ReadVisibility => UiState.Visible(!_composing);
        public Visibility StatusVisibility => UiState.Visible(_status.Length > 0);
        public Visibility ToolbarVisibility => UiState.Visible(_canEdit);
        public Visibility ExistingVisibility => UiState.Visible(_selected is { CanEdit: true } && !_isReply);
        public bool TextIsReadOnly => _selected is { CanEdit: false };
        public string IdHint { get; private set; } = "";
        public string Status
        {
            get => _status;
            set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); }
        }
        public string Title { get => _title; private set => Set(ref _title, value); }
        public string Contents
        {
            get => _contents;
            set { if (Set(ref _contents, value)) SaveCommand.Requery(); }
        }
        public string Author { get => _author; set => Set(ref _author, value); }

        private bool CanStart() => _canEdit && !_busy;

        internal void ShowPage(PdfPageAnnotations page, bool readOnlyReview)
        {
            ClearComposition();
            _pageNumber = page.PageNumber;
            _canEdit = page.CanEdit;
            _rows = page.Annotations.Select(item => new AnnotationRow(item)).ToImmutableArray();
            IdHint = $"第 {page.PageNumber} 页 · {_rows.Length} 条";
            Notify(nameof(IdHint));
            Notify(nameof(Rows));
            Notify(nameof(ToolbarVisibility));
            Requery();
            Status = _rows.IsEmpty ? "本页还没有批注。" :
                !page.CanEdit && !readOnlyReview ? "当前文件的签名或认证权限保留。可以查看批注。" : "";
        }

        internal void ShowMatch(PdfAnnotationMatch match)
        {
            Select(match.Annotation, match.Root);
            Title = match.Annotation.ReplyTo.HasValue ? "匹配的回复" : "匹配的批注";
        }

        internal void Reset()
        {
            ClearComposition();
            _canEdit = false;
            _rows = [];
            IdHint = "";
            Status = "";
            Notify(nameof(IdHint));
            Notify(nameof(Rows));
            Notify(nameof(ToolbarVisibility));
            Requery();
        }

        private void Arm(PdfAnnotationKind kind)
        {
            ClearComposition();
            Placement = kind;
            Status = kind switch
            {
                PdfAnnotationKind.Note or PdfAnnotationKind.Stamp => "在页面上单击放置。",
                PdfAnnotationKind.Ink => "按住鼠标，在页面上绘制一条笔迹。",
                _ => "在页面上拖动，圈定标注范围。"
            };
        }

        internal void Place(PdfAnnotationDraft draft)
        {
            Placement = null;
            _draft = draft;
            Title = KindText(draft.Kind);
            Contents = "";
            SetComposition(true);
            Status = "";
            _owner.CueChanged?.Invoke(_owner, draft.Bounds);
        }

        private void Select(PdfAnnotation item, PdfAnnotation? root = null)
        {
            Placement = null;
            _draft = null;
            _isReply = false;
            _selected = item;
            Title = item.ReplyTo.HasValue ? "批注回复" : KindText(item.Kind);
            Contents = item.Contents;
            Author = item.Author;
            Quote = item.ReplyTo.HasValue
                ? (root ?? _rows.FirstOrDefault(row => row.Value.Address == item.ReplyTo)?.Value)?.Contents.Trim() ?? ""
                : "";
            SetComposition(true);
            Status = "";
            _owner.CueChanged?.Invoke(_owner, item.Bounds);
        }

        private void Save()
        {
            if (_selected is { } item)
            {
                RequestSave(_isReply
                    ? new PdfAnnotationEdit.Reply(item.Address, Contents, Author)
                    : new PdfAnnotationEdit.Update(item.Address, Contents, Author));
            }
            else if (_draft is { } draft)
                RequestSave(new PdfAnnotationEdit.Add(_pageNumber, draft with { Author = Author, Contents = Contents }));
        }

        private void RequestSave(PdfAnnotationEdit edit) => _owner.SaveRequested?.Invoke(_owner, edit);

        private void ClearComposition()
        {
            _draft = null;
            _selected = null;
            Quote = "";
            Set(ref _selectedRow, null, nameof(SelectedRow));
            _isReply = false;
            Placement = null;
            Contents = "";
            Author = "";
            SetComposition(false);
            _owner.CueChanged?.Invoke(_owner, null);
        }

        private void SetComposition(bool visible)
        {
            _composing = visible;
            Notify(nameof(ComposeVisibility));
            Notify(nameof(ReviewVisibility));
            Notify(nameof(QuoteVisibility));
            Notify(nameof(Quote));
            Notify(nameof(ReviewAuthor));
            Notify(nameof(AuthorInitial));
            Notify(nameof(ReadVisibility));
            Notify(nameof(TextIsReadOnly));
            Requery();
        }

        private void Requery()
        {
            Notify(nameof(ExistingVisibility));
            foreach (var command in new[] { NoteCommand, HighlightCommand, UnderlineCommand, InkCommand, StampCommand,
                CancelCommand, ReplyCommand, RemoveCommand, SaveCommand }) command.Requery();
        }
    }

    private sealed class AnnotationRow(PdfAnnotation item)
    {
        internal PdfAnnotation Value => item;
        public string Name => item.ReplyTo.HasValue ? "回复 · " + Author : KindText(item.Kind) + " · " + Author;
        public string Body => item.Contents.Length == 0 ? KindText(item.Kind) : item.Contents.Split('\n', 2)[0];
        private string Author => string.IsNullOrWhiteSpace(item.Author) ? "未署名" : item.Author;
        public override string ToString() => Name;
    }

    private static string KindText(PdfAnnotationKind kind) => kind switch
    {
        PdfAnnotationKind.Highlight => "高亮",
        PdfAnnotationKind.Underline => "下划线",
        PdfAnnotationKind.Ink => "手绘",
        PdfAnnotationKind.Stamp => "核准图章",
        _ => "便笺"
    };
}
