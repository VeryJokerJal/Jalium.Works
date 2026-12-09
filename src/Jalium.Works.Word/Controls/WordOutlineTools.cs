using System.Collections.Immutable;
using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private readonly LatestUiRequest _outlineRequest = new();
    private readonly LatestUiRequest _chapterRequest = new();
    private readonly HashSet<Guid> _foldedChapters = [];
    private ImmutableArray<TextParagraph> _chapterParagraphs;
    private ImmutableArray<WordChapter> _chapters = [];
    private Dictionary<Guid, Guid> _chapterOwners = [];
    private WordOutlinePanel? _outline;
    private DocumentSnapshot? _outlineSnapshot;
    private bool _workingChapter;

    public static readonly DependencyProperty OutlineVisibilityProperty = DependencyProperty.Register(nameof(OutlineVisibility), typeof(Visibility),
        typeof(WordEditor), new PropertyMetadata(Visibility.Collapsed));
    public Visibility OutlineVisibility { get => (Visibility)GetValue(OutlineVisibilityProperty)!; private set => SetValue(OutlineVisibilityProperty, value); }

    private void BindOutline()
    {
        if (_outline is not null)
        {
            _outline.Dismissed -= OutlineDismissed;
            _outline.NavigationRequested -= NavigateOutline;
            _outline.ChapterRequested -= RunChapterAction;
            _outline.ScopedContentsRequested -= InsertScopedContents;
        }
        _outline = GetTemplateChild("PART_Outline") as WordOutlinePanel;
        _outlineSnapshot = null;
        if (_outline is null)
        {
            ResetChapters();
            CloseOutline();
            return;
        }
        _outline.Dismissed += OutlineDismissed;
        _outline.NavigationRequested += NavigateOutline;
        _outline.ChapterRequested += RunChapterAction;
        _outline.ScopedContentsRequested += InsertScopedContents;
    }

    private void ToggleOutline()
    {
        if (OutlineVisibility == Visibility.Visible)
        {
            CloseOutline();
            return;
        }
        if (_outline is null || Session is not { } session) return;
        _tools.Search.Close(restoreFocus: false);
        OutlineVisibility = Visibility.Visible;
        if (session.Snapshot.Document is TextDocument document) RefreshChapterState(document);
        UpdateOutline(session.Snapshot);
    }

    private void CloseOutline()
    {
        _outlineRequest.Cancel();
        _chapterRequest.Cancel();
        _workingChapter = false;
        _outlineSnapshot = null;
        OutlineVisibility = Visibility.Collapsed;
        if (_outline is not { } outline) return;
        outline.Outline = null;
        outline.Status = "";
    }

    private void UpdateOutline(DocumentSnapshot snapshot)
    {
        if (OutlineVisibility != Visibility.Visible || _outline is null || _outlineSnapshot == snapshot) return;
        _outlineSnapshot = snapshot;
        _outlineRequest.Cancel();
        if (snapshot.Document is not TextDocument document) return;
        var hidden = _chapterOwners.Keys.ToHashSet();
        foreach (var table in document.Tables)
            if (table.AfterParagraphId is { } anchor && (_foldedChapters.Contains(anchor) || hidden.Contains(anchor)))
                foreach (var paragraph in table.Rows.SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs))
                    hidden.Add(paragraph.Id);
        _outline.SetChapters(_chapters, _foldedChapters, hidden);
        UpdateChapterAvailability();
        var entries = WordSdk.OutlineEntries(document);
        _outline.Outline = new WordOutline(document.Id, snapshot.Revision, 0, entries);
        _outline.Status = entries.IsEmpty ? "" : "正在更新页码…";
        if (!entries.IsEmpty) _ = LoadOutlineAsync(snapshot);
    }

    private async Task LoadOutlineAsync(DocumentSnapshot snapshot)
    {
        using var request = _outlineRequest.Begin();
        if (request is null) return;
        try
        {
            await Task.Delay(150, request.Token).ConfigureAwait(false);
            var result = await WordSdk.BuildOutlineAsync(snapshot, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (_outline is not { } outline) return;
                outline.Outline = result;
                outline.Status = "";
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (_outline is { } outline) outline.Status = $"无法更新页码。{error.Message}";
            }).ConfigureAwait(false);
        }
    }

    private void OutlineDismissed(object? sender, EventArgs args) => CloseOutline();

    private void InsertScopedContents(object? sender, WordOutlineEntry entry) =>
        _ = RunFieldCommandAsync(new WordTableOfContentsOptions(Bookmark: entry.Title));

    private void NavigateOutline(object? sender, WordOutlineEntry entry)
    {
        if (!IsPageViewOpen && NavigateTo(entry.ParagraphId, entry.Offset, entry.Length)) return;
        if (entry.PageNumber <= 0) return;
        if (!IsPageViewOpen) OpenPageView();
        _pageView?.NavigateOutlinePage(entry.PageNumber);
    }

    private void RefreshChapterState(TextDocument document, bool foldsChanged = false)
    {
        if (OutlineVisibility != Visibility.Visible && _foldedChapters.Count == 0) return;
        if (_chapterParagraphs != document.Paragraphs)
        {
            _chapterParagraphs = document.Paragraphs;
            _chapters = WordSdk.ChapterRanges(document);
            var headings = _chapters.Select(chapter => chapter.HeadingId).ToHashSet();
            _foldedChapters.IntersectWith(headings);
            foldsChanged = true;
        }
        if (foldsChanged) _chapterOwners = WordChapterFolds.Owners(document.Paragraphs, _chapters, _foldedChapters);
    }

    private void UpdateChapterAvailability() =>
        _outline?.SetChapterAvailability(CanEdit && !_workingChapter, _editor is not null && !IsPageViewOpen && !_workingChapter);

    private void ResetChapters()
    {
        _foldedChapters.Clear();
        _chapterParagraphs = default;
        _chapterOwners = [];
        _chapters = [];
    }

    private void RefreshFolds()
    {
        if (Session is not { Snapshot.Document: TextDocument document } session) return;
        // A fold is private view state and never participates in the edit history or output.
        RefreshChapterState(document, foldsChanged: true);
        _outlineSnapshot = null;
        _displayed = null;
        Refresh(session.Snapshot);
    }

    private void RevealChapterParagraph(Guid paragraphId)
    {
        if (!_chapterOwners.ContainsKey(paragraphId)) return;
        UnfoldForVisibleParagraphs([paragraphId]);
        RefreshFolds();
    }

    private void RevealAllChapters()
    {
        if (_foldedChapters.Count == 0) return;
        _foldedChapters.Clear();
        _chapterOwners = [];
        RefreshFolds();
    }

    private bool UnfoldForVisibleParagraphs(IEnumerable<Guid> paragraphs)
    {
        var ids = paragraphs.ToHashSet();
        bool unfolded = false;
        if (Session?.Snapshot.Document is not TextDocument document) return false;
        while (_chapterOwners.Any(entry => ids.Contains(entry.Key)))
        {
            foreach (var owner in _chapterOwners.Where(entry => ids.Contains(entry.Key)).Select(entry => entry.Value).ToArray())
                _foldedChapters.Remove(owner);
            _chapterOwners = WordChapterFolds.Owners(document.Paragraphs, _chapters, _foldedChapters);
            unfolded = true;
        }
        return unfolded;
    }

    private void RunChapterAction(object? sender, WordChapterAction action)
    {
        if (_workingChapter || Session is not { } session || IsPageViewOpen ||
            _chapters.FirstOrDefault(item => item.HeadingId == action.HeadingId) is not { } selected) return;
        if (action.Kind == WordChapterActionKind.ToggleFold)
        {
            if (!_foldedChapters.Remove(selected.HeadingId)) _foldedChapters.Add(selected.HeadingId);
            _chapterOwners = [];
            RefreshFolds();
            NavigateTo(selected.HeadingId, 0, 0);
            return;
        }
        if (!CanEdit) return;
        _ = EditChapterAsync(session, selected, action.Kind);
    }

    private async Task EditChapterAsync(DocumentSession session, WordChapter selected, WordChapterActionKind kind)
    {
        var siblings = _chapters.Where(chapter => chapter.Level == selected.Level && chapter.ParentHeadingId == selected.ParentHeadingId);
        var target = kind switch
        {
            WordChapterActionKind.MoveUp => siblings.LastOrDefault(chapter => chapter.FirstParagraphIndex < selected.FirstParagraphIndex),
            WordChapterActionKind.MoveDown => siblings.FirstOrDefault(chapter => chapter.FirstParagraphIndex > selected.FirstParagraphIndex),
            _ => null
        };
        if (target is null && kind is WordChapterActionKind.MoveUp or WordChapterActionKind.MoveDown) return;
        CommitPendingInput();
        var snapshot = session.Snapshot;
        using var request = _chapterRequest.Begin();
        if (request is null) return;
        _workingChapter = true;
        UpdateChapterAvailability();
        try
        {
            var planned = await WordSdk.PrepareStructureEditAsync(snapshot, source => target is { } sibling
                ? WordSdk.MoveChapter(source, selected.HeadingId, sibling.HeadingId, kind == WordChapterActionKind.MoveUp)
                : WordSdk.ChangeChapterLevel(source, selected.HeadingId, selected.Level + (kind == WordChapterActionKind.Promote ? -1 : 1)),
                request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (!ReferenceEquals(session, Session) || planned.Edit is null) return;
                session.Execute(new EditCommand(Guid.NewGuid(), snapshot.Document.Id, snapshot.Revision, "Word", planned.Edit, "Desktop"));
                NavigateTo(selected.HeadingId, 0, 0);
                SetStatus(target is null ? "已调整章节及其下级标题的层级。" : "已移动章节及其正文和对象。");
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () => SetStatus($"无法修改章节。{error.Message}")).ConfigureAwait(false);
        }
        finally
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                _workingChapter = false;
                UpdateChapterAvailability();
            }).ConfigureAwait(false);
        }
    }

    private void DisposeOutline()
    {
        if (_outline is not null)
        {
            _outline.Dismissed -= OutlineDismissed;
            _outline.NavigationRequested -= NavigateOutline;
            _outline.ChapterRequested -= RunChapterAction;
            _outline.ScopedContentsRequested -= InsertScopedContents;
        }
        CloseOutline();
        _outline = null;
        _outlineRequest.Dispose();
        ResetChapters();
        _chapterRequest.Dispose();
    }
}
