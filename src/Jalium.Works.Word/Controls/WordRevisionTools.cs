using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Input;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private readonly LatestUiRequest _revisionLocation = new();
    private WordRevisionsPanel? _revisions;
    private (DocumentSnapshot Snapshot, Guid Paragraph, int Start, int Length)? _moveSelection;
    private RevisionInput? _revisionInput;
    private sealed record RevisionInput(TextDocument Document, Guid Paragraph, int Start, int Length);

    public static readonly DependencyProperty RevisionVisibilityProperty = DependencyProperty.Register(nameof(RevisionVisibility), typeof(Visibility),
        typeof(WordEditor), new PropertyMetadata(Visibility.Collapsed));
    public Visibility RevisionVisibility { get => (Visibility)GetValue(RevisionVisibilityProperty)!; private set => SetValue(RevisionVisibilityProperty, value); }

    private void BindRevisions()
    {
        UnbindRevisions();
        _revisions = GetTemplateChild("PART_Revisions") as WordRevisionsPanel;
        if (_revisions is null) { CloseRevisions(); return; }
        _revisions.Dismissed += RevisionsDismissed;
        _revisions.ActionRequested += RevisionAction;
    }

    private void UnbindRevisions()
    {
        _revisionLocation.Cancel();
        ClearMove();
        if (_revisions is null) return;
        _revisions.Dismissed -= RevisionsDismissed;
        _revisions.ActionRequested -= RevisionAction;
        _revisions = null;
    }

    private void ToggleRevisions()
    {
        if (RevisionVisibility == Visibility.Visible) { CloseRevisions(); return; }
        if (_revisions is null || Session?.Snapshot.Document is not TextDocument document) return;
        CloseProofing();
        _tools.Figures.Close();
        CloseComments();
        CloseDecorations();
        CloseNotes();
        CloseReferences();
        RevisionVisibility = Visibility.Visible;
        RefreshRevisions(document);
    }

    private void CloseRevisions()
    {
        CloseVersionReview();
        _revisionLocation.Cancel();
        ClearMove();
        RevisionVisibility = Visibility.Collapsed;
        if (_revisions is not { } panel) return;
        panel.Document = null;
        panel.Status = "";
        panel.CanModify = false;
    }

    private void RefreshRevisions(TextDocument document)
    {
        if (_moveSelection is { } source && source.Snapshot.Document != document) ClearMove();
        if (RevisionVisibility != Visibility.Visible || _revisions is not { } panel) return;
        panel.Document = document;
        panel.CanModify = CanEdit;
    }

    private void RevisionsDismissed(object? sender, EventArgs args) => CloseRevisions();

    private void RevisionAction(object? sender, WordRevisionAction action)
    {
        if (_revisions is not { } panel || Session is not { } session || session.Snapshot is not { Document: TextDocument document } snapshot) return;
        panel.Status = "";
        if (action.Kind == WordRevisionActionKind.Locate)
        {
            if (action.Ids.IsDefaultOrEmpty) return;
            Guid id = action.Ids[0];
            if (WordSdk.RevisionTarget(document, id) is not { } item) return;
            _revisionLocation.Cancel();
            if (IsPageViewOpen || !NavigateTo(item.ParagraphId, item.Start, item.Length)) _ = LocateRevisionPageAsync(snapshot, id);
            return;
        }
        if (!panel.CanModify) return;
        try
        {
            DocumentEdit? edit = action.Kind switch
            {
                WordRevisionActionKind.ToggleTracking => new SetTextRevisionTracking(!document.TrackTextRevisions),
                WordRevisionActionKind.Accept or WordRevisionActionKind.Reject => new ReviewTextRevisions(action.Ids, action.Kind == WordRevisionActionKind.Accept),
                WordRevisionActionKind.Move => PrepareMove(snapshot, document, panel, action.Author),
                _ => null
            };
            if (edit is null) return;
            if (!session.Execute(new EditCommand(Guid.NewGuid(), document.Id, snapshot.Revision, action.Author, edit, "Desktop")).Changed) return;
            if (action.Kind == WordRevisionActionKind.Move) { ClearMove(); panel.Status = "已记录移动。"; }
        }
        catch (Exception error) { panel.Status = error.Message; }
    }

    private DocumentEdit? PrepareMove(DocumentSnapshot snapshot, TextDocument document, WordRevisionsPanel panel, string author)
    {
        var range = ReadNavigationRange(document);
        if (_moveSelection is not { } source)
        {
            if (range is not { Length: > 0 } selected) { panel.Status = "请先选中同一正文段落中的文字。"; return null; }
            _moveSelection = (snapshot, selected.ParagraphId, selected.Start, selected.Length);
            panel.MovePending = true;
            panel.Status = "将光标放在目标位置，再选择“移到当前插入点”。";
            return null;
        }
        if (source.Snapshot.Revision != snapshot.Revision) { ClearMove(); panel.Status = "文档发生变化，请重新选择移动范围。"; return null; }
        if (range is not { Length: 0 } destination) { panel.Status = "请将光标放在目标插入点。"; return null; }
        return new MoveTextWithRevision(source.Paragraph, source.Start, source.Length, destination.ParagraphId, destination.Start,
            author, DateTimeOffset.UtcNow, Guid.NewGuid());
    }

    private void ClearMove()
    {
        _moveSelection = null;
        if (_revisions is { } panel) panel.MovePending = false;
    }

    private async Task LocateRevisionPageAsync(DocumentSnapshot snapshot, Guid id)
    {
        using var request = _revisionLocation.Begin();
        if (request is null) return;
        try
        {
            var location = await WordSdk.LocateRevisionPageAsync(snapshot, id, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (_revisions is not { } panel || Session?.Snapshot != snapshot) return;
                if (location is not { } page) { panel.Status = "无法在当前版式定位修订。"; return; }
                if (!IsPageViewOpen) OpenPageView();
                _pageView?.NavigateOutlinePage(page.Page);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () => { if (_revisions is { } panel) panel.Status = error.Message; }).ConfigureAwait(false);
        }
    }

    private string CurrentRevisionAuthor => _revisions?.Author ?? "本机用户";

    private TextSectionFormatEdit AttributeSectionEdit(TextSectionFormatEdit edit) =>
        edit with { RevisionAuthor = CurrentRevisionAuthor, RevisionTime = DateTimeOffset.UtcNow };

    private bool ExecuteSectionEdit(TextSectionFormatEdit edit) => Execute(AttributeSectionEdit(edit));

    private bool HandleTrackedParagraphKey(KeyEventArgs args, bool inCell = false)
    {
        if (args.Key is not (Key.Enter or Key.Back or Key.Delete) || Keyboard.Modifiers != ModifierKeys.None || !CanEdit ||
            Session?.Snapshot.Document is not TextDocument { TrackTextRevisions: true } document ||
            ReadNavigationSelection(document, includeCells: inCell) is not { } range) return false;
        var start = new TextRangePoint(range.First.Id, range.Start);
        var end = new TextRangePoint(range.Last.Id, range.End);
        if (args.Key != Key.Enter && start == end)
        {
            bool forward = args.Key == Key.Delete;
            if (forward ? start.Offset != range.First.Text.Length : start.Offset != 0) return false;
            if (inCell && _inlineCellDraft is { } draft)
            {
                int index = DocumentValidation.FindIndex(draft.Paragraphs, item => item.Id == start.ParagraphId);
                int next = index + (forward ? 1 : -1);
                if (index < 0 || (uint)next >= (uint)draft.Paragraphs.Length) return false;
                var adjacent = draft.Paragraphs[next];
                end = new(adjacent.Id, forward ? 0 : adjacent.Text.Length);
            }
            else
            {
                if (WordTextEditing.Adjacent(document, end, forward) is not { } other || other.ParagraphId == start.ParagraphId) return false;
                end = other;
            }
        }
        if (args.Key != Key.Enter && start.ParagraphId == end.ParagraphId) return false;
        args.Handled = true;
        ApplyTrackedParagraphReplacement(start, end, args.Key == Key.Enter ? "\n" : "", inCell);
        return true;
    }

    private void ApplyTrackedParagraphReplacement(TextRangePoint start, TextRangePoint end, string text, bool inCell = false)
    {
        if (inCell && !TryCommitInlineCell() || Session?.Snapshot.Document is not TextDocument document) return;
        _revisionInput = null;
        _typingGroup = Guid.Empty;
        try
        {
            var plan = WordTextEditing.Prepare(document, start, end, text, CurrentRevisionAuthor);
            if (plan.Edit is not { } edit || !Execute(edit)) return;
            if (inCell && Session?.Snapshot.Document is TextDocument current)
                RestorePageTextSelection(current, plan.Caret, plan.Caret, plan.Caret, 1);
            else NavigateTo(plan.Caret, plan.Caret);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Report?.Invoke(error.Message);
        }
    }

    private void RememberRevisionDelete(KeyEventArgs args)
    {
        _revisionInput = null;
        if (args.Key is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
            RememberRevisionInput(args.Key);
    }

    private void RememberRevisionInput(Key? delete = null)
    {
        _revisionInput = null;
        if (!CanEdit || Session?.Snapshot.Document is not TextDocument document ||
            ReadNavigationRange(document) is not { } range) return;
        if (!document.TrackTextRevisions && document.EditingProtection is not { IsActive: true, Mode: TextEditingMode.ReadOnly } &&
            !TextNavigation.Bookmarks(document).Any(bookmark =>
                bookmark.Start.ParagraphId == range.ParagraphId || bookmark.End.ParagraphId == range.ParagraphId))
            return;
        int start = range.Start, end = start + range.Length;
        if (delete is Key.Back && start == end && start > 0)
        {
            start--;
            if (!TextNavigation.Boundary(range.Text, start)) start--;
        }
        else if (delete is Key.Delete && start == end && end < range.Text.Length)
        {
            end++;
            if (!TextNavigation.Boundary(range.Text, end)) end++;
        }
        _revisionInput = new(document, range.ParagraphId, start, end - start);
    }

    private DocumentEdit? ExactRevisionInput(TextDocument document, ImmutableArray<TextParagraph> projected, RevisionInput? hint, DateTimeOffset now)
    {
        if (hint is null || !ReferenceEquals(hint.Document, document) || projected.Length != document.Paragraphs.Length) return null;
        TextParagraph? original = null, replacement = null;
        for (int i = 0; i < projected.Length; i++)
        {
            if (projected[i].Id == hint.Paragraph && document.Paragraphs[i].Id == hint.Paragraph)
                (original, replacement) = (document.Paragraphs[i], projected[i]);
            else if (projected[i] != document.Paragraphs[i]) return null;
        }
        if (original is null || replacement is null || original.Runs.Any(run => run.Picture is not null) || replacement.Runs.Any(run => run.Picture is not null))
            return null;
        string before = original.Text, after = replacement.Text;
        int addedLength = after.Length - before.Length + hint.Length;
        if (before == after || addedLength < 0 || !TextComments.ValidRange(after, hint.Start, addedLength) ||
            !before.AsSpan(0, hint.Start).SequenceEqual(after.AsSpan(0, hint.Start)) ||
            !before.AsSpan(hint.Start + hint.Length).SequenceEqual(after.AsSpan(hint.Start + addedLength))) return null;
        var inserted = TextRevisions.Slice(replacement.Runs, hint.Start, addedLength);
        if (inserted.Any(run => run.Equation is not null || run.ContentControl is not null) ||
            !document.TrackTextRevisions && document.EditingProtection?.IsActive != true &&
            original.Fields.Any(field => field.Start <= hint.Start + hint.Length && hint.Start <= field.Start + field.Length))
            return null;
        return new ReviseText(original.Id, hint.Start, hint.Length, inserted,
            CurrentRevisionAuthor, now, Guid.NewGuid()) { RespectTracking = true };
    }
}
