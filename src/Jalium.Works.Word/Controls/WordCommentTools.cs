using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private readonly LatestUiRequest _commentLocation = new();
    private WordCommentsPanel? _comments;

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
        panel.CanModify = Session is { IsReadOnly: false } && !IsPageViewOpen;
    }

    private void CommentsDismissed(object? sender, EventArgs args) => CloseComments();

    private void CommentAction(object? sender, WordCommentAction action)
    {
        if (_comments is not { } panel || Session is not { } session || session.Snapshot.Document is not TextDocument document) return;
        if (action.Kind == WordCommentActionKind.Locate && action.ThreadId is { } locatedThread)
        {
            _commentLocation.Cancel();
            panel.Message = "";
            if (document.CommentThreads.FirstOrDefault(item => item.Id == locatedThread)?.Anchor is not { CanLocate: true } anchor) return;
            if (IsPageViewOpen || !NavigateTo(anchor.ParagraphId, anchor.Start, anchor.Length))
                _ = LocateCommentPageAsync(session.Snapshot, locatedThread);
            return;
        }
        if (!panel.CanModify) return;
        panel.Message = "";
        Guid newId = Guid.Empty;
        DocumentEdit? edit = action.Kind switch
        {
            WordCommentActionKind.Add when ReadNavigationRange(document) is { } range =>
                new AddTextComment(newId = Guid.NewGuid(), range.ParagraphId, range.Start, range.Length, WordSdk.CreateCommentMessage(action.Author, action.Body)),
            WordCommentActionKind.Reply when action.ThreadId is { } target =>
                new ReplyToTextComment(target, WordSdk.CreateCommentMessage(action.Author, action.Body)),
            WordCommentActionKind.Resolve or WordCommentActionKind.Reopen when action.ThreadId is { } target =>
                new SetTextCommentResolved(target, new(Guid.NewGuid(), action.Author.Trim(), DateTimeOffset.UtcNow, action.Kind == WordCommentActionKind.Resolve)),
            WordCommentActionKind.Reanchor when action.ThreadId is { } target && ReadNavigationRange(document) is { } range =>
                new ReanchorTextComment(target, range.ParagraphId, range.Start, range.Length),
            _ => null
        };
        if (edit is null) { panel.Message = "请将光标放在一个正文段落内或选中该段文字。"; return; }
        var snapshot = session.Snapshot;
        if (!ReferenceEquals(snapshot.Document, document)) { panel.Message = "文档已有变更，请重新选择。"; return; }
        try
        {
            if (!session.Execute(new EditCommand(Guid.NewGuid(), document.Id, snapshot.Revision, "Word", edit, "Desktop")).Changed) return;
            if (action.Kind is WordCommentActionKind.Add or WordCommentActionKind.Reply) panel.ClearDraft();
            if (newId != Guid.Empty) panel.Select(newId);
        }
        catch (Exception error) { panel.Message = error.Message; }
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
                if (!IsPageViewOpen) OpenPageView();
                _pageView?.NavigateOutlinePage(location.PageNumber);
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
