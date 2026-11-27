using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Sets line numbering and the document grid for the first or anchored section. Null disables a feature in that section.</summary>
    public static EditResult SetSectionTypography(WorksSession session, TextLineNumbering? lineNumbering, TextDocumentGrid? grid,
        Guid? afterParagraphId = null, long? expectedRevision = null) =>
        ApplyPageTypography(session, new SetTextSectionTypography(lineNumbering, grid, afterParagraphId), expectedRevision);

    /// <summary>Sets a paragraph's direct grid and line number overrides. A null grid setting follows the section's grid.</summary>
    public static EditResult SetParagraphGrid(WorksSession session, Guid paragraphId, bool suppressLineNumbering, bool? snapToGrid = null,
        long? expectedRevision = null) =>
        ApplyPageTypography(session, new SetTextParagraphGrid(paragraphId, suppressLineNumbering, snapToGrid), expectedRevision);

    private static EditResult ApplyPageTypography(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.page-typography", [edit]));
    }
}
