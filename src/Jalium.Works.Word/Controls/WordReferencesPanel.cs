using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public enum WordReferenceActionKind
{
    AddCaption, Locate, InsertReference, MoveCaption, DeleteCaption, UpdateFields, InsertHeadingReference,
    SaveDirectoryMark, DeleteDirectoryMark, InsertDirectory, SaveBibliographySource, RemoveBibliographySource,
    SetBibliographyStyle, InsertBibliographyCitation, InsertBibliography
}

public sealed record WordReferenceAction(WordReferenceActionKind Kind, Guid? ObjectId = null, Guid? CaptionId = null,
    Guid? ParagraphId = null, int Start = 0, int Length = 0, string? Text = null,
    WordCrossReferenceKind ReferenceKind = WordCrossReferenceKind.FullCaption)
{
    public WordHeadingReferenceKind HeadingKind { get; init; }
    public WordDirectoryKind DirectoryKind { get; init; }
    public WordDirectoryMark? DirectoryMark { get; init; }
    public WordIndexEntry? IndexEntry { get; init; }
    public WordAuthorityCitation? Citation { get; init; }
    public WordBibliographySource? BibliographySource { get; init; }
    public WordBibliographyStyle? BibliographyStyle { get; init; }
    public WordCitationSource? BibliographyCitation { get; init; }
}

/// <summary>A lookless command and navigation pane for native Word captions and cross-references.</summary>
public sealed partial class WordReferencesPanel : Control
{
    private readonly ReferenceModel _model;

    static WordReferencesPanel() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(WordReferencesPanel), new FrameworkPropertyMetadata(typeof(WordReferencesPanel)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReferenceModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ReferenceRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(DirectoryState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(BibliographyState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(SourceRow))]
    public WordReferencesPanel() => _model = new(this);

    public static readonly DependencyProperty DocumentProperty = DependencyProperty.Register(nameof(Document), typeof(TextDocument),
        typeof(WordReferencesPanel), new PropertyMetadata(null, (owner, _) => ((WordReferencesPanel)owner)._model.Refresh()));
    public static readonly DependencyProperty CanModifyProperty = DependencyProperty.Register(nameof(CanModify), typeof(bool),
        typeof(WordReferencesPanel), new PropertyMetadata(false, (owner, _) => ((WordReferencesPanel)owner)._model.Requery()));

    public TextDocument? Document { get => (TextDocument?)GetValue(DocumentProperty); set => SetValue(DocumentProperty, value); }
    public bool CanModify { get => (bool)GetValue(CanModifyProperty)!; set => SetValue(CanModifyProperty, value); }
    public event EventHandler<WordReferenceAction>? ActionRequested;
    public event EventHandler? Dismissed;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_ReferencesSurface") is FrameworkElement surface) surface.DataContext = _model;
    }

    internal string Status { set => _model.Status = value; }
    internal void FocusCaption(Guid paragraphId)
    {
        _model.EndDraft();
        _model.Selected = _model.Rows.FirstOrDefault(row => row.Caption?.ParagraphId == paragraphId) ?? _model.Selected;
    }
    internal void Reset() => _model.Reset();
    internal void FinishDirectoryMark() => _model.Directory.EndDraft();
    internal void FinishBibliographySource() => _model.Bibliography.EndDraft();

    private sealed record ReferenceRow(string Badge, string Title, string Detail, WordCaptionInfo? Caption = null,
        WordReferenceIssue? Issue = null, WordHeadingReferenceTarget? Heading = null, WordDirectoryMark? Mark = null)
    {
        public Guid Id => Heading?.ParagraphId ?? Caption?.Id ?? Mark?.Id ?? Issue!.FieldId;
    }

    private enum ReferenceTab { Captions, Headings, Directories, Bibliography, Issues }

    private sealed class ReferenceModel : Bindable
    {
        private readonly WordReferencesPanel _owner;
        private WordCaptionObject[] _objects = [];
        private ReferenceRow? _selected;
        private bool _draftOpen, _refreshing;
        private ReferenceTab _tab;
        private WordHeadingReferenceKind _headingKind;
        private int _objectIndex = -1, _kind = 1, _issueCount;
        private string _draft = "", _status = "";

        internal ReferenceModel(WordReferencesPanel owner)
        {
            _owner = owner;
            Directory = new(this);
            Bibliography = new(this);
            Close = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
            Switch = new(value =>
            {
                if (value is not string tab || !Enum.TryParse<ReferenceTab>(tab, out var choice) || choice == _tab) return;
                _tab = choice;
                EndDraft();
                Directory.EndDraft();
                Bibliography.EndDraft();
                Refresh();
            });
            New = new(() =>
            {
                _draftOpen = true;
                ObjectIndex = _objects.Length > 0 ? 0 : -1;
                Draft = "";
                Status = "";
                Requery();
            }, () => CanModify && CaptionsActive && _objects.Length > 0);
            CancelDraft = new(EndDraft);
            Add = new(() => Request(new(WordReferenceActionKind.AddCaption, ObjectId: _objects[ObjectIndex].Id, Text: Draft)),
                () => CanModify && _draftOpen && ObjectIndex >= 0 && ObjectIndex < _objects.Length);
            Insert = new(() => Request(new(WordReferenceActionKind.InsertReference, CaptionId: Selected!.Id, ReferenceKind: (WordCrossReferenceKind)Kind)),
                () => CanModify && !_draftOpen && Selected?.Caption is not null && Kind is >= 0 and <= 2);
            ChooseHeadingKind = new(value =>
            {
                if (value is string name && Enum.TryParse<WordHeadingReferenceKind>(name, out var kind)) SetHeadingKind(kind);
            }, value => CanModify && (value is "Text" or "Page" || value is "Number" && CanReferenceHeadingNumber));
            InsertHeading = new(() => Request(new(WordReferenceActionKind.InsertHeadingReference, ParagraphId: Selected!.Id)
                { HeadingKind = _headingKind }),
                () => CanModify && Selected?.Heading is not null &&
                    (_headingKind != WordHeadingReferenceKind.Number || CanReferenceHeadingNumber));
            Move = new(() => Request(new(WordReferenceActionKind.MoveCaption, CaptionId: Selected!.Id)),
                () => CanModify && !_draftOpen && Selected?.Caption?.ObjectId is not null);
            Delete = new(() => Request(new(WordReferenceActionKind.DeleteCaption, CaptionId: Selected!.Id)),
                () => CanModify && !_draftOpen && Selected?.Caption is not null);
            Locate = new(() =>
            {
                if (Selected?.Issue is { } issue)
                    Request(new(WordReferenceActionKind.Locate, ParagraphId: issue.ParagraphId, Start: issue.Start, Length: issue.Length));
                else if (Selected?.Caption is { } caption)
                    Request(new(WordReferenceActionKind.Locate, ParagraphId: caption.ParagraphId, Length: caption.Text.Length));
                else if (Selected?.Heading is { } heading)
                    Request(new(WordReferenceActionKind.Locate, ParagraphId: heading.ParagraphId));
                else if (Selected?.Mark is { } mark)
                    Request(new(WordReferenceActionKind.Locate, ParagraphId: mark.Position.ParagraphId, Start: mark.Position.Offset));
            }, () => Selected is not null);
            Update = new(() => Request(new(WordReferenceActionKind.UpdateFields)), () => CanModify);
        }

        public DirectoryState Directory { get; }
        public BibliographyState Bibliography { get; }
        public WorksCommand Close { get; }
        public WorksCommand Switch { get; }
        public WorksCommand New { get; }
        public WorksCommand CancelDraft { get; }
        public WorksCommand Add { get; }
        public WorksCommand Insert { get; }
        public WorksCommand ChooseHeadingKind { get; }
        public WorksCommand InsertHeading { get; }
        public WorksCommand Move { get; }
        public WorksCommand Delete { get; }
        public WorksCommand Locate { get; }
        public WorksCommand Update { get; }
        public ObservableCollection<ReferenceRow> Rows { get; } = [];
        public IReadOnlyList<string> ObjectNames { get; private set; } = [];
        public IReadOnlyList<string> Kinds { get; } = ["标签和编号", "完整题注", "页码"];
        public bool CanModify => _owner.CanModify;
        public bool CaptionsActive => _tab == ReferenceTab.Captions;
        public bool HeadingsActive => _tab == ReferenceTab.Headings;
        public bool IssuesActive => _tab == ReferenceTab.Issues;
        public bool DirectoriesActive => _tab == ReferenceTab.Directories;
        public Visibility DirectoriesVisibility => UiState.Visible(DirectoriesActive);
        public bool BibliographyActive => _tab == ReferenceTab.Bibliography;
        public Visibility BibliographyVisibility => UiState.Visible(BibliographyActive);
        public Visibility ReferenceRowsVisibility => UiState.Visible(!BibliographyActive);
        public Visibility CaptionsVisibility => UiState.Visible(CaptionsActive);
        public string IssueTab => _issueCount == 0 ? "引用问题" : $"引用问题 ({_issueCount})";
        public string EmptyText => _tab switch
        {
            ReferenceTab.Headings => "先为正文应用标题样式，即可引用该标题。",
            ReferenceTab.Issues => "当前没有发现引用问题。",
            ReferenceTab.Directories => Directory.IsIndex ? "此文档还没有索引标记。" : "此文档还没有引文标记。",
            _ => "此文档还没有图片或表格题注。"
        };
        public Visibility EmptyVisibility => UiState.Visible(!BibliographyActive && Rows.Count == 0);
        public Visibility DraftVisibility => UiState.Visible(_draftOpen);
        public Visibility SelectedCaptionVisibility => UiState.Visible(!_draftOpen && Selected?.Caption is not null);
        public Visibility SelectedHeadingVisibility => UiState.Visible(Selected?.Heading is not null);
        public Visibility SelectedIssueVisibility => UiState.Visible(Selected?.Issue is not null);
        public Visibility StatusVisibility => UiState.Visible(Status.Length > 0);
        public int ObjectIndex { get => _objectIndex; set { if (Set(ref _objectIndex, value)) Add.Requery(); } }
        public int Kind { get => _kind; set { if (Set(ref _kind, value)) Insert.Requery(); } }
        public bool HeadingTextActive => _headingKind == WordHeadingReferenceKind.Text;
        public bool HeadingNumberActive => _headingKind == WordHeadingReferenceKind.Number;
        public bool HeadingPageActive => _headingKind == WordHeadingReferenceKind.Page;
        private bool CanReferenceHeadingNumber => Selected?.Heading?.Number is not null;
        public string Draft { get => _draft; set => Set(ref _draft, value); }
        public string Status
        {
            get => _status;
            set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); }
        }

        public ReferenceRow? Selected
        {
            get => _selected;
            set
            {
                if (_refreshing || !Set(ref _selected, value)) return;
                EnsureHeadingKind();
                Status = "";
                Requery();
            }
        }

        internal void Refresh()
        {
            Guid? selectedId = Selected?.Id;
            Guid? selectedObject = ObjectIndex >= 0 && ObjectIndex < _objects.Length ? _objects[ObjectIndex].Id : null;
            _refreshing = true;
            try
            {
                Rows.Clear();
                var document = _owner.Document;
                Bibliography.Refresh(document);
                var captions = document is null ? [] : WordSdk.Captions(document);
                var issues = document is null ? [] : WordSdk.ReferenceIssues(document);
                _issueCount = issues.Length;
                var occupied = captions.Select(caption => caption.ObjectId).OfType<Guid>().ToHashSet();
                _objects = document is null ? [] : [.. WordSdk.CaptionObjects(document).Where(item => !occupied.Contains(item.Id))];
                ObjectNames = [.. _objects.Select(item => item.Name)];
                if (IssuesActive)
                {
                    foreach (var issue in issues) Rows.Add(new("!", issue.Message, $"目标 {issue.Target}", Issue: issue));
                }
                else if (CaptionsActive)
                {
                    foreach (var caption in captions)
                    {
                        string badge = caption.Sequence.Equals("Figure", StringComparison.OrdinalIgnoreCase) ? "图" :
                            caption.Sequence.Equals("Table", StringComparison.OrdinalIgnoreCase) ? "表" : "域";
                        Rows.Add(new(badge, caption.LabelAndNumber, caption.Text[caption.LabelAndNumber.Length..].TrimStart(), Caption: caption));
                    }
                }
                else if (DirectoriesActive && document is not null)
                {
                    foreach (var row in Directory.Read(document)) Rows.Add(row);
                }
                else if (HeadingsActive && document is not null)
                {
                    foreach (var heading in WordSdk.HeadingReferenceTargets(document))
                        Rows.Add(new("标题", heading.Number is { } number ? $"{number}  {heading.Title}" : heading.Title,
                            $"{heading.Level} 级标题", Heading: heading));
                }
                _selected = Rows.FirstOrDefault(row => row.Id == selectedId) ?? Rows.FirstOrDefault();
                EnsureHeadingKind();
                ObjectIndex = selectedObject is { } id ? Array.FindIndex(_objects, item => item.Id == id) : _objects.Length == 0 ? -1 : 0;
            }
            finally { _refreshing = false; }
            Notify(nameof(ObjectNames)); Notify(nameof(Selected)); Notify(nameof(EmptyVisibility)); Notify(nameof(EmptyText));
            Notify(nameof(CaptionsActive)); Notify(nameof(HeadingsActive)); Notify(nameof(IssuesActive)); Notify(nameof(CaptionsVisibility)); Notify(nameof(IssueTab));
            Notify(nameof(DirectoriesActive)); Notify(nameof(DirectoriesVisibility));
            Notify(nameof(BibliographyActive)); Notify(nameof(BibliographyVisibility)); Notify(nameof(ReferenceRowsVisibility));
            Requery();
        }

        internal void Reset()
        {
            _tab = ReferenceTab.Captions;
            Directory.EndDraft();
            Bibliography.EndDraft();
            SetHeadingKind(WordHeadingReferenceKind.Text);
            EndDraft();
            Refresh();
        }

        internal void EndDraft()
        {
            _draftOpen = false;
            Status = "";
            Requery();
        }

        internal void Requery()
        {
            New.Requery(); Add.Requery(); Insert.Requery(); ChooseHeadingKind.Requery(); InsertHeading.Requery();
            Move.Requery(); Delete.Requery(); Locate.Requery(); Update.Requery();
            Directory.Requery();
            Bibliography.Requery();
            Notify(nameof(CanModify)); Notify(nameof(DraftVisibility)); Notify(nameof(SelectedCaptionVisibility));
            Notify(nameof(SelectedHeadingVisibility)); Notify(nameof(SelectedIssueVisibility));
        }

        private void EnsureHeadingKind()
        {
            if (HeadingsActive && HeadingNumberActive && !CanReferenceHeadingNumber)
                SetHeadingKind(WordHeadingReferenceKind.Text);
        }

        private void SetHeadingKind(WordHeadingReferenceKind kind)
        {
            if (_headingKind == kind) return;
            _headingKind = kind;
            Notify(nameof(HeadingTextActive)); Notify(nameof(HeadingNumberActive)); Notify(nameof(HeadingPageActive));
            InsertHeading.Requery();
        }

        internal void Request(WordReferenceAction action) => _owner.ActionRequested?.Invoke(_owner, action);
    }
}
