using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Returns the pagination rules after applying style inheritance and document defaults.</summary>
    public static TextParagraphPagination GetEffectiveParagraphPagination(WorksSession session, Guid paragraphId, long? revision = null)
    {
        var document = GetDocument(session, revision);
        var paragraph = document.Paragraphs[DocumentValidation.IndexOf(document.Paragraphs, item => item.Id == paragraphId)];
        var styles = new TextStyleResolver(document.Styles);
        var rules = TextStyleResolver.Pagination(paragraph, styles.ForParagraph(paragraph));
        return new(rules.WidowControl != false, rules.KeepWithNext == true, rules.KeepTogether == true, rules.PageBreakBefore == true);
    }

    /// <summary>Sets pagination overrides for a body paragraph. Null restores style inheritance.</summary>
    public static EditResult SetParagraphPagination(WorksSession session, Guid paragraphId, TextParagraphPagination? pagination,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.pagination",
            [new SetTextParagraphPagination(paragraphId, pagination)]));
    }

    /// <summary>Inserts a page break at a UTF-16 offset in a body paragraph.</summary>
    public static EditResult InsertPageBreak(WorksSession session, Guid paragraphId, int offset, string author = "Word SDK",
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not TextDocument document || !document.Paragraphs.Any(paragraph => paragraph.Id == paragraphId))
            throw new ArgumentException("分页符需要正文段落。", nameof(paragraphId));
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.pagination",
            [CreateBreakEdit(paragraphId, offset, 0, TextParagraphPagination.PageBreak, author)]));
    }

    internal static ReviseText CreateBreakEdit(Guid paragraphId, int offset, int length, char marker, string author) =>
        new(paragraphId, offset, length, [new TextRun(marker.ToString())], author, DateTimeOffset.UtcNow, Guid.NewGuid());
}
