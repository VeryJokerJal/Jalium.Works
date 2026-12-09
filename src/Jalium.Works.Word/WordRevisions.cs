using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public sealed record WordRevisionLocation(TextRevision Revision, int PageNumber, int PageLabel, double Top);
public sealed record WordStructureRevisionLocation(TextStructureRevision Revision, int PageNumber, int PageLabel, double Top);

public static partial class WordSdk
{
    public static ImmutableArray<TextRevision> GetRevisions(WorksSession session, long? revision = null) => GetDocument(session, revision).Revisions;
    public static ImmutableArray<TextStructureRevision> GetStructureRevisions(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).StructureRevisions;

    public static EditResult SetRevisionTracking(WorksSession session, bool enabled, long? expectedRevision = null) =>
        ApplyRevision(session, new SetTextRevisionTracking(enabled), expectedRevision);

    /// <summary>Sets the section break following a body paragraph, with tracking when enabled.</summary>
    public static EditResult SetSectionBreak(WorksSession session, TextSectionBreak section, string? author = null,
        DateTimeOffset? at = null, long? expectedRevision = null) => ApplyRevision(session,
        new SetTextSectionBreak(section) { RevisionAuthor = author, RevisionTime = at }, expectedRevision);

    /// <summary>Inserts a section at a UTF-16 position in the body, keeping both sides of the text.</summary>
    public static EditResult InsertSectionBreak(WorksSession session, Guid paragraphId, int offset,
        TextSectionStart start = TextSectionStart.NextPage, string? author = null, DateTimeOffset? at = null, long? expectedRevision = null) =>
        ApplyRevision(session, new InsertTextSectionBreak(paragraphId, offset, Guid.NewGuid(), start)
            { RevisionAuthor = author, RevisionTime = at }, expectedRevision);

    /// <summary>Removes the section break after a body paragraph and follows the next section's layout.</summary>
    public static EditResult RemoveSectionBreak(WorksSession session, Guid afterParagraphId, string? author = null,
        DateTimeOffset? at = null, long? expectedRevision = null) => ApplyRevision(session,
        new RemoveTextSectionBreak(afterParagraphId) { RevisionAuthor = author, RevisionTime = at }, expectedRevision);

    /// <summary>Records an explicit text replacement or a formatting change to a paragraph's UTF-16 range.</summary>
    public static EditResult ReviseText(WorksSession session, Guid paragraphId, int start, int length, ImmutableArray<TextRun> replacement,
        string author, DateTimeOffset? at = null, long? expectedRevision = null) => ApplyRevision(session,
        new ReviseText(paragraphId, start, length, replacement, author.Trim(), at ?? DateTimeOffset.UtcNow, Guid.NewGuid()), expectedRevision);

    /// <summary>Records one move between text offsets in the current document.</summary>
    public static EditResult MoveText(WorksSession session, Guid source, int start, int length, Guid target, int destination,
        string author, DateTimeOffset? at = null, long? expectedRevision = null) => ApplyRevision(session,
        new MoveTextWithRevision(source, start, length, target, destination, author.Trim(), at ?? DateTimeOffset.UtcNow, Guid.NewGuid()), expectedRevision);

    /// <summary>Reviews inline and structural revisions in one undoable edit. Either half of a move selects the entire move.</summary>
    public static EditResult ReviewRevisions(WorksSession session, ImmutableArray<Guid> revisionIds, bool accept, long? expectedRevision = null) =>
        ApplyRevision(session, new ReviewTextRevisions(revisionIds, accept), expectedRevision);

    public static Task<WordRevisionLocation?> LocateRevisionAsync(WorksSession session, Guid revisionId, long? revision = null,
        CancellationToken cancellationToken = default) => LocateRevisionAsync(session.GetSnapshot(revision), revisionId, cancellationToken);

    public static async Task<WordStructureRevisionLocation?> LocateStructureRevisionAsync(WorksSession session, Guid revisionId,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        var snapshot = session.GetSnapshot(revision);
        var item = (snapshot.Document as TextDocument)?.StructureRevisions.FirstOrDefault(item => item.Id == revisionId) ??
            throw new ArgumentException("结构修订不存在。", nameof(revisionId));
        var page = await LocateRevisionPageAsync(snapshot, revisionId, cancellationToken).ConfigureAwait(false);
        return page is { } found ? new(item, found.Page, found.PageLabel, found.Top) : null;
    }

    internal static async Task<WordRevisionLocation?> LocateRevisionAsync(DocumentSnapshot snapshot, Guid id, CancellationToken token)
    {
        var item = (snapshot.Document as TextDocument)?.Revisions.FirstOrDefault(item => item.Id == id) ??
            throw new ArgumentException("修订不存在。", nameof(id));
        var page = await LocateRevisionPageAsync(snapshot, id, token).ConfigureAwait(false);
        return page is { } found ? new(item, found.Page, found.PageLabel, found.Top) : null;
    }

    internal static (Guid ParagraphId, int Start, int Length)? RevisionTarget(TextDocument document, Guid id)
    {
        if (document.Revisions.FirstOrDefault(item => item.Id == id) is { } text)
            return (text.ParagraphId, text.Start, text.Length);
        var structure = document.StructureRevisions.FirstOrDefault(item => item.Id == id);
        if (structure is TextBoundaryRevision mark && TextParagraphBoundaries.Anchor(document, mark) is { } anchor)
            return (anchor.ParagraphId, anchor.Offset, 0);
        if (structure is TextParagraphFormatRevision format && TextParagraphBoundaries.ParagraphPosition(document, format.ParagraphId) is { } location)
            return (location.ParagraphId, location.Offset, 0);
        if (structure is TextSectionFormatRevision section)
        {
            var boundary = section.AfterParagraphId is { } end
                ? document.StructureRevisions.OfType<TextSectionBreakRevision>().FirstOrDefault(item => item.PhysicalEnd == end && item.IsDeletion)
                : null;
            if (boundary is not null && TextParagraphBoundaries.Anchor(document, boundary) is { } archive)
                return (archive.ParagraphId, archive.Offset, 0);
            if (TextSectionFormatRevisions.Anchor(document, section.AfterParagraphId) is { } start) return (start.Id, 0, 0);
        }
        if (structure is TextTableRowRevision row && TextStructureRevisions.Anchor(document, row) is { } paragraph) return (paragraph.Id, 0, 0);
        return null;
    }

    internal static async Task<WordAnchorPage?> LocateRevisionPageAsync(DocumentSnapshot snapshot, Guid id, CancellationToken token)
    {
        if (snapshot.Document is not TextDocument document || RevisionTarget(document, id) is not { } target) return null;
        var key = new WordLayoutAnchor(target.ParagraphId, target.Start);
        var layout = await DocumentOutput.LocateWordAnchorsAsync(snapshot, [key], token).ConfigureAwait(false);
        return layout.Locations.TryGetValue(key, out var page) ? page : null;
    }

    private static EditResult ApplyRevision(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument) throw new ArgumentException("仅文字文档支持修订。", nameof(session));
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.revisions", [edit]));
    }
}
