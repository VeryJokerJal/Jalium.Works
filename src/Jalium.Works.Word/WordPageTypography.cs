using System.Collections.Immutable;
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

    /// <summary>
    /// Changes the selected body paragraphs' East Asian typography and optionally document-wide punctuation compression.
    /// Use an empty selection to change compression alone. Default clears an explicit setting, and Unchanged keeps its current value.
    /// </summary>
    public static EditResult SetEastAsianTypography(WorksSession session, ImmutableArray<Guid> paragraphIds,
        TextTypographyChange useKinsoku = TextTypographyChange.Unchanged,
        TextTypographyChange spaceLatin = TextTypographyChange.Unchanged,
        TextTypographyChange spaceDigits = TextTypographyChange.Unchanged,
        TextPunctuationCompressionChange punctuationCompression = TextPunctuationCompressionChange.Unchanged,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (paragraphIds.IsDefault)
            throw WorksSdk.Error("INVALID_ARGUMENT", "word.page-typography", "未提供段落范围。", "只修改标点压缩时，请传入空集合。");
        var edit = new SetTextEastAsianTypography(paragraphIds, useKinsoku, spaceLatin, spaceDigits, punctuationCompression);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, expectedRevision ?? session.GetSnapshot().Revision,
            Guid.NewGuid(), "word.page-typography", [edit]));
    }

    private static EditResult ApplyPageTypography(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.page-typography", [edit]));
    }
}
