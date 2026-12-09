using System.Collections.ObjectModel;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Word;

public enum WordChapterActionKind { ToggleFold, MoveUp, MoveDown, Promote, Demote }

public sealed record WordChapterAction(Guid HeadingId, WordChapterActionKind Kind);

/// <summary>A themeable heading and bookmark navigator for a Word outline.</summary>
public sealed class WordOutlinePanel : Control
{
    private readonly OutlineModel _model;

    static WordOutlinePanel() => DefaultStyleKeyProperty.OverrideMetadata(typeof(WordOutlinePanel), new FrameworkPropertyMetadata(typeof(WordOutlinePanel)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OutlineModel))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OutlineRow))]
    public WordOutlinePanel() => _model = new(this);

    public static readonly DependencyProperty OutlineProperty = DependencyProperty.Register(nameof(Outline), typeof(WordOutline),
        typeof(WordOutlinePanel), new PropertyMetadata(null, (owner, _) => ((WordOutlinePanel)owner)._model.Refresh()));
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(nameof(Status), typeof(string),
        typeof(WordOutlinePanel), new PropertyMetadata("", (owner, _) => ((WordOutlinePanel)owner)._model.RefreshStatus()));

    public WordOutline? Outline { get => (WordOutline?)GetValue(OutlineProperty); set => SetValue(OutlineProperty, value); }
    public string Status { get => (string?)GetValue(StatusProperty) ?? ""; set => SetValue(StatusProperty, value); }
    public object TemplateState => _model;

    public event EventHandler<WordOutlineEntry>? NavigationRequested;
    public event EventHandler<WordChapterAction>? ChapterRequested;
    public event EventHandler<WordOutlineEntry>? ScopedContentsRequested;
    public event EventHandler? Dismissed;

    internal void SetChapters(ImmutableArray<WordChapter> chapters, IReadOnlySet<Guid> folded, IReadOnlySet<Guid> hidden)
        => _model.SetChapters(chapters, folded, hidden);

    internal void SetChapterAvailability(bool canEdit, bool canFold) => _model.SetAvailability(canEdit, canFold);

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_OutlineSurface") is FrameworkElement surface) surface.DataContext = _model;
    }

    private sealed record OutlineRow(WordOutlineEntry Entry, WordChapter? Chapter, bool Folded, bool CanMoveUp, bool CanMoveDown)
    {
        public string Title => Entry.Title;
        public Thickness Indent => new(Math.Clamp(Entry.Level - 1, 0, 6) * 11, 0, 0, 0);
        public string Page => Entry.PageNumber > 0 ? Entry.PageLabel.ToString(CultureInfo.CurrentCulture) : "—";
        public Visibility FoldedMarkerVisibility => UiState.Visible(Folded);
        public override string ToString() => Folded ? $"{Title}，已折叠" : Title;
    }

    private sealed class OutlineModel : Bindable
    {
        private readonly WordOutlinePanel _owner;
        private Dictionary<Guid, (WordChapter Chapter, bool Before, bool After)> _chapters = [];
        private IReadOnlySet<Guid> _folded = new HashSet<Guid>();
        private IReadOnlySet<Guid> _hidden = new HashSet<Guid>();
        private OutlineRow? _selected;
        private bool _bookmarks, _refreshing, _canEdit, _canFold;

        internal OutlineModel(WordOutlinePanel owner)
        {
            _owner = owner;
            Switch = new(value =>
            {
                if (value is not string mode || !Set(ref _bookmarks, mode == "Bookmarks", nameof(ShowBookmarks))) return;
                Notify(nameof(ShowHeadings));
                Refresh();
            });
            Locate = new(Open, () => Selected is not null);
            InsertScopedContents = new(() =>
            {
                if (Selected is { Entry: var entry }) _owner.ScopedContentsRequested?.Invoke(_owner, entry);
            }, () => _canEdit && HasBookmarkRange);
            Fold = new(() => Chapter(WordChapterActionKind.ToggleFold), () => _canFold && Selected?.Chapter?.ParagraphCount > 1);
            Up = new(() => Chapter(WordChapterActionKind.MoveUp), () => _canEdit && Selected?.CanMoveUp == true);
            Down = new(() => Chapter(WordChapterActionKind.MoveDown), () => _canEdit && Selected?.CanMoveDown == true);
            Promote = new(() => Chapter(WordChapterActionKind.Promote), () => _canEdit && Selected?.Chapter?.Level > 1);
            Demote = new(() => Chapter(WordChapterActionKind.Demote), () => _canEdit && Selected?.Chapter?.DeepestLevel < 9);
            Close = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
        }

        public ObservableCollection<OutlineRow> Entries { get; } = [];
        public bool ShowBookmarks => _bookmarks;
        public bool ShowHeadings => !_bookmarks;
        public string Message => !string.IsNullOrEmpty(_owner.Status) ? _owner.Status : Entries.Count == 0
            ? ShowBookmarks ? "文档尚无书签。" : "文档尚无标题。" : "";
        public Visibility MessageVisibility => UiState.Visible(Message.Length > 0);
        public WorksCommand Switch { get; }
        public WorksCommand Locate { get; }
        public WorksCommand InsertScopedContents { get; }
        public WorksCommand Fold { get; }
        public WorksCommand Up { get; }
        public WorksCommand Down { get; }
        public WorksCommand Promote { get; }
        public WorksCommand Demote { get; }
        public WorksCommand Close { get; }
        public string FoldLabel => Selected?.Folded == true ? "展开章节" : "折叠章节";
        public Visibility ChapterToolsVisibility => UiState.Visible(ShowHeadings);
        public Visibility ScopeActionVisibility => UiState.Visible(HasBookmarkRange);
        private bool HasBookmarkRange => ShowBookmarks && Selected?.Entry is { BookmarkEnd: { } end } entry &&
            (end.ParagraphId != entry.ParagraphId || end.Offset != entry.Offset);
        public OutlineRow? Selected
        {
            get => _selected;
            set
            {
                if (!Set(ref _selected, value)) return;
                RequerySelection();
                if (!_refreshing) Open();
            }
        }

        internal void SetChapters(ImmutableArray<WordChapter> chapters, IReadOnlySet<Guid> folded, IReadOnlySet<Guid> hidden)
        {
            var siblings = chapters.GroupBy(chapter => (chapter.ParentHeadingId, chapter.Level));
            _chapters = siblings.SelectMany(siblingSet =>
            {
                var group = siblingSet.ToArray();
                return group.Select((chapter, index) => (Chapter: chapter, Before: index > 0, After: index < group.Length - 1));
            }).ToDictionary(entry => entry.Chapter.HeadingId);
            _folded = folded;
            _hidden = hidden;
        }

        internal void SetAvailability(bool canEdit, bool canFold)
        {
            if (_canEdit == canEdit && _canFold == canFold) return;
            _canEdit = canEdit;
            _canFold = canFold;
            RequerySelection();
        }

        internal void Refresh()
        {
            Guid? selected = Selected?.Entry.Id;
            _refreshing = true;
            try
            {
                Entries.Clear();
                if (_owner.Outline is { } outline)
                {
                    foreach (var entry in outline.Entries)
                    {
                        if ((entry.Kind == WordOutlineEntryKind.Bookmark) != ShowBookmarks) continue;
                        if (ShowHeadings && _hidden.Contains(entry.ParagraphId)) continue;
                        var state = _chapters.GetValueOrDefault(entry.Id);
                        Entries.Add(new(entry, state.Chapter, _folded.Contains(entry.Id), state.Before, state.After));
                    }
                }
                Selected = Entries.FirstOrDefault(item => item.Entry.Id == selected);
            }
            finally { _refreshing = false; }
            Notify(nameof(ChapterToolsVisibility));
            Notify(nameof(ScopeActionVisibility));
            RefreshStatus();
        }

        internal void RefreshStatus()
        {
            Notify(nameof(Message));
            Notify(nameof(MessageVisibility));
        }

        private void Open()
        {
            if (Selected is { } row) _owner.NavigationRequested?.Invoke(_owner, row.Entry);
        }

        private void Chapter(WordChapterActionKind kind)
        {
            if (Selected?.Chapter is { } chapter)
                _owner.ChapterRequested?.Invoke(_owner, new(chapter.HeadingId, kind));
        }

        private void RequerySelection()
        {
            foreach (var action in new[] { Locate, Fold, Up, Down, Promote, Demote, InsertScopedContents }) action.Requery();
            Notify(nameof(FoldLabel));
            Notify(nameof(ScopeActionVisibility));
        }
    }
}
