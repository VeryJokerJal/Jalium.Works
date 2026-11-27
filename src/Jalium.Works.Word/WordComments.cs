using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed record WordCommentLocation(Guid ThreadId, TextCommentAnchor Anchor, int PageNumber, int PageLabel, double Top);

public static partial class WordSdk
{
    public static ImmutableArray<TextCommentThread> GetCommentThreads(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).CommentThreads;

    public static Guid AddComment(WorksSession session, Guid paragraphId, int start, int length, string author, string body,
        DateTimeOffset? at = null, long? expectedRevision = null)
    {
        var id = Guid.NewGuid();
        ApplyComment(session, new AddTextComment(id, paragraphId, start, length, CreateCommentMessage(author, body, at)), expectedRevision);
        return id;
    }

    public static Guid ReplyToComment(WorksSession session, Guid threadId, string author, string body,
        DateTimeOffset? at = null, Guid? replyTo = null, long? expectedRevision = null)
    {
        var message = CreateCommentMessage(author, body, at) with { ReplyTo = replyTo };
        ApplyComment(session, new ReplyToTextComment(threadId, message), expectedRevision);
        return message.Id;
    }

    public static EditResult SetCommentResolved(WorksSession session, Guid threadId, bool resolved, string author,
        DateTimeOffset? at = null, long? expectedRevision = null) => ApplyComment(session,
        new SetTextCommentResolved(threadId, new(Guid.NewGuid(), author.Trim(), at ?? DateTimeOffset.UtcNow, resolved)), expectedRevision);

    public static EditResult ReanchorComment(WorksSession session, Guid threadId, Guid paragraphId, int start, int length,
        long? expectedRevision = null) => ApplyComment(session, new ReanchorTextComment(threadId, paragraphId, start, length), expectedRevision);

    public static Task<WordCommentLocation?> LocateCommentAsync(WorksSession session, Guid threadId, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return LocateCommentAsync(session.GetSnapshot(revision), threadId, cancellationToken);
    }

    internal static async Task<WordCommentLocation?> LocateCommentAsync(DocumentSnapshot snapshot, Guid threadId, CancellationToken token)
    {
        if (snapshot.Document is not TextDocument document) throw new ArgumentException("仅文字文档支持批注。", nameof(snapshot));
        var thread = document.CommentThreads.FirstOrDefault(item => item.Id == threadId) ??
            throw new ArgumentException("批注线程不存在。", nameof(threadId));
        var anchor = thread.Anchor;
        if (!anchor.CanLocate) return null;
        var key = new WordLayoutAnchor(anchor.ParagraphId, anchor.Start);
        var layout = await DocumentOutput.LocateWordAnchorsAsync(snapshot, [key], token).ConfigureAwait(false);
        return layout.Locations.TryGetValue(key, out var page) ? new(threadId, anchor, page.Page, page.PageLabel, page.Top) : null;
    }

    internal static TextCommentMessage CreateCommentMessage(string author, string body, DateTimeOffset? at = null)
    {
        ArgumentNullException.ThrowIfNull(author);
        ArgumentNullException.ThrowIfNull(body);
        string content = body.ReplaceLineEndings("\n").Trim();
        return new TextCommentMessage(Guid.NewGuid(), author.Trim(), content, at ?? DateTimeOffset.UtcNow)
        {
            Mentions = TextComments.FindMentions(content)
        };
    }

    private static EditResult ApplyComment(WorksSession session, DocumentEdit edit, long? revision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not TextDocument) throw new ArgumentException("仅文字文档支持批注。", nameof(session));
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.comments", [edit]));
    }
}
