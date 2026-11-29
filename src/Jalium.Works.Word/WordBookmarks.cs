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

    public static EditResult RemoveBookmark(WorksSession session, Guid bookmarkId, long? expectedRevision = null) =>
        ApplyBookmark(session, new(bookmarkId, null), expectedRevision);

    private static EditResult ApplyBookmark(WorksSession session, SetTextBookmark edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.bookmarks", [edit]));
    }
}
