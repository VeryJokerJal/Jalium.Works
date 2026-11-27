using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Sets the first or anchored section's column layout. Null restores the section's default or inheritance.</summary>
    public static EditResult SetSectionColumns(WorksSession session, TextColumnLayout? columns, Guid? afterParagraphId = null,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.columns",
            [new SetTextSectionColumns(columns, afterParagraphId)]));
    }

    /// <summary>Inserts a column break at a UTF-16 offset in a body paragraph.</summary>
    public static EditResult InsertColumnBreak(WorksSession session, Guid paragraphId, int offset, string author = "Word SDK",
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument document || !document.Paragraphs.Any(paragraph => paragraph.Id == paragraphId))
            throw new ArgumentException("分栏符需要正文段落。", nameof(paragraphId));
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.columns",
            [CreateColumnBreakEdit(paragraphId, offset, author)]));
    }

    internal static ReviseText CreateColumnBreakEdit(Guid paragraphId, int offset, string author) =>
        new(paragraphId, offset, 0, [new TextRun(TextColumnLayout.Break.ToString())], author, DateTimeOffset.UtcNow, Guid.NewGuid());
}
