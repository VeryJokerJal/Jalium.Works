using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    public static ImmutableArray<TextBookmarkRange> GetBookmarks(WorksSession session, long? revision = null) =>
        [.. TextNavigation.Bookmarks(GetDocument(session, revision))];

    public static EditResult SetBookmark(WorksSession session, TextBookmarkRange bookmark, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(bookmark);
        return ApplyBookmark(session, new(bookmark.Id, bookmark), expectedRevision);
    }

    /// <summary>Creates or replaces a bookmark for the selected rows and columns of a Word table.</summary>
    public static EditResult SetTableColumnBookmark(WorksSession session, Guid bookmarkId, string name, Guid tableId,
        CellRange selection, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument document)
            throw new ArgumentException("创建表格书签需要文字文档会话。", nameof(session));
        var bookmark = TextNavigation.CreateTableColumnBookmark(document, bookmarkId, name, tableId, selection);
        return ApplyBookmark(session, new(bookmarkId, bookmark), snapshot);
    }

    public static EditResult RemoveBookmark(WorksSession session, Guid bookmarkId, long? expectedRevision = null) =>
        ApplyBookmark(session, new(bookmarkId, null), expectedRevision);

    private static EditResult ApplyBookmark(WorksSession session, SetTextBookmark edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        return ApplyBookmark(session, edit, session.GetSnapshot(expectedRevision));
    }

    private static EditResult ApplyBookmark(WorksSession session, SetTextBookmark edit, DocumentSnapshot snapshot) =>
        session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.bookmarks", [edit]));
}
