using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed record WordRevisionLocation(TextRevision Revision, int PageNumber, int PageLabel, double Top);

public static partial class WordSdk
{
    public static ImmutableArray<TextRevision> GetRevisions(WorksSession session, long? revision = null) => GetDocument(session, revision).Revisions;

    public static EditResult SetRevisionTracking(WorksSession session, bool enabled, long? expectedRevision = null) =>
        ApplyRevision(session, new SetTextRevisionTracking(enabled), expectedRevision);

    /// <summary>Records an explicit text replacement or a formatting change to a paragraph's UTF-16 range.</summary>
    public static EditResult ReviseText(WorksSession session, Guid paragraphId, int start, int length, ImmutableArray<TextRun> replacement,
        string author, DateTimeOffset? at = null, long? expectedRevision = null) => ApplyRevision(session,
        new ReviseText(paragraphId, start, length, replacement, author.Trim(), at ?? DateTimeOffset.UtcNow, Guid.NewGuid()), expectedRevision);

    /// <summary>Records one move between text offsets in the current document.</summary>
    public static EditResult MoveText(WorksSession session, Guid source, int start, int length, Guid target, int destination,
        string author, DateTimeOffset? at = null, long? expectedRevision = null) => ApplyRevision(session,
        new MoveTextWithRevision(source, start, length, target, destination, author.Trim(), at ?? DateTimeOffset.UtcNow, Guid.NewGuid()), expectedRevision);

    /// <summary>Applies one undoable review operation. Either half of a move selects the entire move.</summary>
    public static EditResult ReviewRevisions(WorksSession session, ImmutableArray<Guid> revisionIds, bool accept, long? expectedRevision = null) =>
        ApplyRevision(session, new ReviewTextRevisions(revisionIds, accept), expectedRevision);

    public static Task<WordRevisionLocation?> LocateRevisionAsync(WorksSession session, Guid revisionId, long? revision = null,
        CancellationToken cancellationToken = default) => LocateRevisionAsync(session.GetSnapshot(revision), revisionId, cancellationToken);

    internal static async Task<WordRevisionLocation?> LocateRevisionAsync(DocumentSnapshot snapshot, Guid id, CancellationToken token)
    {
        var item = (snapshot.Document as TextDocument)?.Revisions.FirstOrDefault(item => item.Id == id) ??
            throw new ArgumentException("修订不存在。", nameof(id));
        var key = new WordLayoutAnchor(item.ParagraphId, item.Start);
        var layout = await DocumentOutput.LocateWordAnchorsAsync(snapshot, [key], token).ConfigureAwait(false);
        return layout.Locations.TryGetValue(key, out var page) ? new(item, page.Page, page.PageLabel, page.Top) : null;
    }

    private static EditResult ApplyRevision(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument) throw new ArgumentException("仅文字文档支持修订。", nameof(session));
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.revisions", [edit]));
    }
}
