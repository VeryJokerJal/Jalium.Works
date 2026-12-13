using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    public static ImmutableArray<WorksheetSparklineGroup> GetSparklineGroups(WorksSession session, Guid sheetId, long? revision = null) =>
        SheetForOutline(GetDocument(session, revision), sheetId).SparklineGroups;

    public static WorksheetSparklineProjection? GetSparkline(WorksSession session, Guid sheetId, CellAddress address, long? revision = null)
    {
        var calculation = ReadCalculation(session, revision);
        _ = SheetForOutline(calculation.SourceWorkbook, sheetId);
        return calculation.CalculateSparkline(sheetId, address);
    }

    public static EditResult SetSparklineGroup(WorksSession session, Guid sheetId, WorksheetSparklineGroup group, long? expectedRevision = null) =>
        ApplySparklineEdit(session, new SetWorksheetSparklineGroup(sheetId, group), expectedRevision);

    public static EditResult DeleteSparkline(WorksSession session, Guid sheetId, Guid groupId, CellAddress address, long? expectedRevision = null) =>
        ApplySparklineEdit(session, new DeleteWorksheetSparklines(sheetId, groupId, address), expectedRevision);

    public static EditResult DeleteSparklineGroup(WorksSession session, Guid sheetId, Guid groupId, long? expectedRevision = null) =>
        ApplySparklineEdit(session, new DeleteWorksheetSparklines(sheetId, groupId), expectedRevision);

    private static EditResult ApplySparklineEdit(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.sparkline", [edit]));
    }
}
