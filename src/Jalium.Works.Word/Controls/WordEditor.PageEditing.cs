using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordEditor
{
    internal string PageRevisionAuthor => CurrentRevisionAuthor;

    internal bool CanEditFixedPage(DocumentSnapshot snapshot) =>
        IsPageViewOpen && !_showingMergePreview && Session is { IsReadOnly: false } session &&
        ReferenceEquals(session.Snapshot, snapshot) && snapshot.Document is TextDocument doc &&
        (doc.EditingProtection is not { IsActive: true } protection ||
            protection.Mode is TextEditingMode.None or TextEditingMode.TrackedChanges ||
            protection.Mode == TextEditingMode.ReadOnly && doc.EditableRanges.Any(range => range.GrantsEveryone));

    internal bool ApplyFixedPageEdit(DocumentSnapshot snapshot, DocumentEdit edit, string? undoGroup)
    {
        if (!CanEditFixedPage(snapshot) || Session is not { } session)
            throw new EditConflictException("页面已更新，请在当前修订中重新选择文字。");
        return session.Execute(EditCommand.Create(snapshot, edit, "Desktop", undoGroup)).Changed;
    }

    internal void MoveFixedPageHistory(bool redo)
    {
        if (Session is not { IsReadOnly: false } session) return;
        try
        {
            if (redo) session.Redo();
            else session.Undo();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Report?.Invoke(error.Message);
        }
    }
}
