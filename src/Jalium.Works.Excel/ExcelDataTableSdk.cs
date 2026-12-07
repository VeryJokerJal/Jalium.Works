using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Lists what-if data tables, including their input cells and result ranges.</summary>
    public static ImmutableArray<WorksheetDataTable> GetDataTables(WorksSession session, Guid worksheetId, long? revision = null) =>
        SheetForOutline(GetDocument(session, revision), worksheetId).DataTables;

    /// <summary>Creates or updates a what-if table. The range includes the top and left headers.</summary>
    public static EditResult SetDataTable(WorksSession session, Guid worksheetId, Guid tableId, CellRange range,
        CellAddress? rowInput = null, CellAddress? columnInput = null, long? expectedRevision = null) =>
        ApplyDataTableEdit(session, new SetWorksheetDataTable(worksheetId, tableId, range, rowInput, columnInput), expectedRevision);

    /// <summary>Deletes a what-if table and retains its header cells and formatting.</summary>
    public static EditResult DeleteDataTable(WorksSession session, Guid worksheetId, Guid tableId, long? expectedRevision = null) =>
        ApplyDataTableEdit(session, new DeleteWorksheetDataTable(worksheetId, tableId), expectedRevision);

    private static EditResult ApplyDataTableEdit(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.data-table", [edit]));
    }
}
