using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Gets worksheet rules in evaluation order at the requested revision.</summary>
    public static ImmutableArray<WorksheetConditionalFormat> GetConditionalFormats(WorksSession session, Guid sheetId, long? revision = null) =>
        SheetForOutline(GetDocument(session, revision), sheetId).ConditionalFormats;

    /// <summary>Reviews the destination scope and the number of rules affected by a conditional-format copy.</summary>
    public static WorksheetConditionalFormatCopyPreview PreviewConditionalFormatCopy(WorksSession session,
        CopyWorksheetConditionalFormats copy, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(copy);
        return copy.Preview(GetDocument(session, revision));
    }

    /// <summary>Applies a copy as a single undoable edit at the expected workbook revision.</summary>
    public static EditResult CopyConditionalFormats(WorksSession session, CopyWorksheetConditionalFormats copy, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(copy);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return session.ApplyCommands(new(workbook.Id, snapshot.Revision, copy.CopyId, "excel.conditionalFormats", [copy]));
    }
}
