using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    public static ImmutableArray<WorksheetArrayFormula> GetArrayFormulas(WorksSession session, Guid sheetId, long? revision = null) =>
        SheetForOutline(GetDocument(session, revision), sheetId).ArrayFormulas;

    public static EditResult SetArrayFormula(WorksSession session, Guid sheetId, Guid arrayId, CellRange range, string formula,
        long? expectedRevision = null) => ApplyArrayEdit(session, new SetWorksheetArrayFormula(sheetId, arrayId, range, formula), expectedRevision);

    public static EditResult DeleteArrayFormula(WorksSession session, Guid sheetId, Guid arrayId, long? expectedRevision = null) =>
        ApplyArrayEdit(session, new DeleteWorksheetArrayFormula(sheetId, arrayId), expectedRevision);

    public static EditResult SetLegacyImplicitIntersection(WorksSession session, bool enabled, long? expectedRevision = null) =>
        ApplyArrayEdit(session, new SetWorkbookLegacyIntersection(enabled), expectedRevision);

    private static EditResult ApplyArrayEdit(WorksSession session, DocumentEdit operation, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.fixed-array", [operation]));
    }
}
