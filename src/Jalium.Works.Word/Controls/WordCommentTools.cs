using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private readonly LatestUiRequest _commentLocation = new();
    private WordCommentsPanel? _comments;
    private (DocumentSnapshot Snapshot, WordTextRange Range)? _inlineCommentSelection;

    public static readonly DependencyProperty CommentVisibilityProperty = DependencyProperty.Register(nameof(CommentVisibility), typeof(Visibility),
        typeof(WordEditor), new PropertyMetadata(Visibility.Collapsed));
    public Visibility CommentVisibility { get => (Visibility)GetValue(CommentVisibilityProperty)!; private set => SetValue(CommentVisibilityProperty, value); }

    private void BindComments()
    {
        UnbindComments();
        _comments = GetTemplateChild("PART_Comments") as WordCommentsPanel;
        if (_comments is null) { CloseComments(); return; }
        _comments.Dismissed += CommentsDismissed;
        _comments.ActionRequested += CommentAction;
    }

    private void UnbindComments()
    {
        _commentLocation.Cancel();
        if (_comments is null) return;
        _comments.Dismissed -= CommentsDismissed;
        _comments.ActionRequested -= CommentAction;
        _comments = null;
    }

    /// <summary>Show the exact review message and its original range when the anchor still exists.</summary>
    public bool SelectCommentSearchResult(RemoteSearchNavigation navigation)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        if (_comments is null || Session?.Snapshot is not { Document: TextDocument text } snapshot ||
            navigation.ResolveComment(text) is not { } hit || !TryCommitPendingInput() ||
            !ReferenceEquals(Session?.Snapshot, snapshot)) return false;
        if (CommentVisibility != Visibility.Visible) ToggleComments();
        if (!_comments.RevealSearchMessage(hit.ThreadId, hit.MessageId)) return false;
        CommentAction(this, new(WordCommentActionKind.Locate, hit.ThreadId, "", ""));
        return true;
    }

    private void ToggleComments()
    {
        if (CommentVisibility == Visibility.Visible) { CloseComments(); return; }
        if (_comments is null || Session?.Snapshot.Document is not TextDocument document) return;
        CloseProofing();
        _tools.Figures.Close();
        CloseRevisions();
        CloseDecorations();
        CloseNotes();
        CloseReferences();
        CommentVisibility = Visibility.Visible;
        RefreshComments(document);
    }

    private void CloseComments()
    {
        _commentLocation.Cancel();
        _pageView?.ClearLocatedComment();
        CommentVisibility = Visibility.Collapsed;
        if (_comments is not { } panel) return;
        panel.Threads = null;
        panel.CanModify = false;
        panel.Message = "";
        panel.ClearDraft();
    }

    private void RefreshComments(TextDocument document)
    {
        if (CommentVisibility != Visibility.Visible || _comments is not { } panel) return;
        panel.Threads = document.CommentThreads;
        panel.CanModify = Session is { IsReadOnly: false } && !(IsPageViewOpen && _showingMergePreview);
    }

    private void CommentsDismissed(object? sender, EventArgs args) => CloseComments();

    private void CommentAction(object? sender, WordCommentAction action)
    {
        if (_comments is not { } panel || Session is not { } session || session.Snapshot is not { Document: TextDocument document } snapshot) return;
        if (action.Kind == WordCommentActionKind.Locate && action.ThreadId is { } locatedThread)
        {
            _commentLocation.Cancel();
            panel.Message = "";
            if (document.CommentThreads.FirstOrDefault(item => item.Id == locatedThread)?.Anchor is not { CanLocate: true } anchor) return;
            if (IsPageViewOpen || !document.Paragraphs.Any(paragraph => paragraph.Id == anchor.StartPoint.ParagraphId) ||
                !document.Paragraphs.Any(paragraph => paragraph.Id == anchor.EndPoint.ParagraphId) ||
                !NavigateTo(anchor.StartPoint, anchor.EndPoint))
                _ = LocateCommentPageAsync(snapshot, locatedThread);
            return;
        }
        if (!panel.CanModify) return;
        panel.Message = "";
        Guid newId = Guid.Empty;
        DocumentEdit? edit = action.Kind switch
        {
            WordCommentActionKind.Add when ReadCommentSelection(snapshot, document) is { } range =>
                new AddTextComment(newId = Guid.NewGuid(), range.Start.ParagraphId, range.Start.Offset, 0,
                    WordSdk.CreateCommentMessage(action.Author, action.Body)) { End = range.End },
            WordCommentActionKind.Reply when action.ThreadId is { } target =>
                new ReplyToTextComment(target, WordSdk.CreateCommentMessage(action.Author, action.Body)),
            WordCommentActionKind.Resolve or WordCommentActionKind.Reopen when action.ThreadId is { } target =>
                new SetTextCommentResolved(target, new(Guid.NewGuid(), action.Author.Trim(), DateTimeOffset.UtcNow, action.Kind == WordCommentActionKind.Resolve)),
            WordCommentActionKind.Reanchor when action.ThreadId is { } target && ReadCommentSelection(snapshot, document) is { } range =>
                new ReanchorTextComment(target, range.Start.ParagraphId, range.Start.Offset, 0) { End = range.End },
            _ => null
        };
        if (edit is null) { panel.Message = "请在正文或表格中选中连续文字，或放置光标。"; return; }
        if (!ReferenceEquals(session.Snapshot, snapshot)) { panel.Message = "文档已有变更，请重新选择。"; return; }
        try
        {
            if (!session.Execute(new EditCommand(Guid.NewGuid(), document.Id, snapshot.Revision, "Word", edit, "Desktop")).Changed) return;
            if (action.Kind is WordCommentActionKind.Add or WordCommentActionKind.Reply) panel.ClearDraft();
            if (newId != Guid.Empty) panel.Select(newId);
        }
        catch (Exception error) { panel.Message = error.Message; }
    }

    private WordTextRange? ReadCommentSelection(DocumentSnapshot snapshot, TextDocument document)
    {
        if (IsPageViewOpen)
        {
            if (_pageView?.CurrentTextSelection(snapshot) is { IsEmpty: false } selection)
                return selection.Ranges.Length == 1 ? selection.Ranges[0] : null;
            return _pageView?.TextSelection(snapshot) is { } point ? new(point.Start, point.End) : null;
        }
        if (_inlineCellDraft is null && _selectedBodyCell is not null)
            return _inlineCommentSelection is { } saved && ReferenceEquals(saved.Snapshot, snapshot) ? saved.Range : null;
        return ReadNavigationSelection(document, includeCells: true) is { } range
            ? new(new(range.First.Id, range.Start), new(range.Last.Id, range.End)) : null;
    }

    private async Task LocateCommentPageAsync(DocumentSnapshot snapshot, Guid id)
    {
        using var request = _commentLocation.Begin();
        if (request is null) return;
        try
        {
            var location = await WordSdk.LocateCommentAsync(snapshot, id, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (_comments is null || Session?.Snapshot != snapshot) return;
                if (location is null) { _comments.Message = "无法在当前版式定位批注。"; return; }
                _tools.Search.Close(restoreFocus: false);
                if (!IsPageViewOpen && !ShowPageView(focus: true)) return;
                _pageView?.ShowSearchRange(snapshot, new(location.Anchor.StartPoint, location.Anchor.EndPoint),
                    location.PageNumber, includePoint: true);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (_comments is { } panel) panel.Message = error.Message;
            }).ConfigureAwait(false);
        }
    }
}
