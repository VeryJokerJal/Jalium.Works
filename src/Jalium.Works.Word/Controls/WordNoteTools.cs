using Jalium.UI;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private WordNotesPanel? _notes;
    private readonly LatestUiRequest _noteLocation = new();

    public static readonly DependencyProperty NotesVisibilityProperty = DependencyProperty.Register(nameof(NotesVisibility), typeof(Visibility),
        typeof(WordEditor), new PropertyMetadata(Visibility.Collapsed));
    public Visibility NotesVisibility { get => (Visibility)GetValue(NotesVisibilityProperty)!; private set => SetValue(NotesVisibilityProperty, value); }

    private void BindNotes()
    {
        UnbindNotes();
        _notes = GetTemplateChild("PART_Notes") as WordNotesPanel;
        if (_notes is null) { CloseNotes(); return; }
        _notes.ActionRequested += NoteAction;
        _notes.Dismissed += NoteDismissed;
    }

    private void UnbindNotes()
    {
        _noteLocation.Cancel();
        if (_notes is null) return;
        _notes.ActionRequested -= NoteAction;
        _notes.Dismissed -= NoteDismissed;
        _notes = null;
    }

    private void ToggleNotes()
    {
        if (NotesVisibility == Visibility.Visible) { CloseNotes(); return; }
        if (_notes is null || Session?.Snapshot.Document is not TextDocument document || !_tools.PageBands.Close() || !_tools.Pictures.Close()) return;
        _tools.Sections.Close();
        CloseProofing();
        _tools.Figures.Close();
        _tools.Navigation.Close();
        _tools.TablesVisible = false;
        CloseComments();
        CloseRevisions();
        CloseDecorations();
        CloseReferences();
        NotesVisibility = Visibility.Visible;
        RefreshNotes(document);
    }

    private void CloseNotes()
    {
        _noteLocation.Cancel();
        NotesVisibility = Visibility.Collapsed;
        if (_notes is { } panel) { panel.Document = null; panel.CanModify = false; panel.Status = ""; }
    }

    private void RefreshNotes(TextDocument document)
    {
        if (NotesVisibility != Visibility.Visible || _notes is not { } panel) return;
        panel.Document = document;
        panel.CanModify = !IsPageViewOpen && Session is { IsReadOnly: false };
    }

    private void NoteDismissed(object? sender, EventArgs e) => CloseNotes();

    private void NoteAction(object? sender, WordNoteAction action)
    {
        if (_notes is not { } panel || Session is not { } session || session.Snapshot is not { Document: TextDocument document } snapshot) return;
        panel.Status = "";
        var selected = action.NoteId is { } id ? document.Notes.FirstOrDefault(note => note.Id == id) : null;
        if (action.Kind is WordNoteActionKind.LocateReference or WordNoteActionKind.LocateBody)
        {
            if (selected is null) return;
            _noteLocation.Cancel();
            bool reference = action.Kind == WordNoteActionKind.LocateReference;
            if (!reference || IsPageViewOpen || !NavigateTo(selected.ParagraphId, selected.Offset, 0))
                _ = LocateNotePageAsync(snapshot, selected.Id, reference);
            return;
        }
        if (!panel.CanModify || !ReferenceEquals(panel.Document, document)) return;
        var source = action.Kind == WordNoteActionKind.Add ? ReadNavigationRange(document) : null;
        var created = Guid.NewGuid();
        DocumentEdit? edit = action.Kind switch
        {
            WordNoteActionKind.Add when source is { } range => new SetTextNote(new(created, action.NoteKind,
                range.ParagraphId, range.Start + range.Length, action.Body!.ReplaceLineEndings("\n"))),
            WordNoteActionKind.Update when selected is not null => new SetTextNote(selected with { Body = action.Body!.ReplaceLineEndings("\n") }),
            WordNoteActionKind.Delete when selected is not null => new DeleteTextNote(selected.Id),
            WordNoteActionKind.Settings => new SetTextNoteSettings(action.Settings),
            _ => null
        };
        if (edit is null) { panel.Status = "请将光标放在一个正文段落中。"; return; }
        try
        {
            if (!session.Execute(new EditCommand(Guid.NewGuid(), document.Id, snapshot.Revision, "Word", edit, "Desktop")).Changed) return;
            if (action.Kind == WordNoteActionKind.Add) panel.Select(created);
        }
        catch (Exception error) { panel.Status = error.Message; }
    }

    private async Task LocateNotePageAsync(DocumentSnapshot snapshot, Guid id, bool reference)
    {
        using var request = _noteLocation.Begin();
        if (request is null) return;
        try
        {
            var location = await WordSdk.LocateNoteAsync(snapshot, id, request.Token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (_notes is not { } panel || Session?.Snapshot != snapshot) return;
                if (location is null) { panel.Status = "无法在当前版式定位注释。"; return; }
                if (!IsPageViewOpen) OpenPageView();
                _pageView?.NavigateOutlinePage(reference ? location.ReferencePage : location.NotePage);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            await UiState.PublishAsync(Dispatcher, request, () => { if (_notes is { } panel) panel.Status = error.Message; }).ConfigureAwait(false);
        }
    }
}
