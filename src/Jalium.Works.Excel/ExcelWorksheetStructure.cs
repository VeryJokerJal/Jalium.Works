using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Moves consecutive rows before a zero-based boundary in the original sheet. Use RowCount to append.</summary>
    public static EditResult MoveRows(WorksSession session, Guid sheetId, int firstRow, int count, int insertBefore,
        long? expectedRevision = null)
        => MoveAxis(session, new(sheetId, WorksheetAxis.Row, firstRow, count, insertBefore), expectedRevision);

    /// <summary>Moves consecutive columns before a zero-based boundary in the original sheet. Use ColumnCount to append.</summary>
    public static EditResult MoveColumns(WorksSession session, Guid sheetId, int firstColumn, int count, int insertBefore,
        long? expectedRevision = null)
        => MoveAxis(session, new(sheetId, WorksheetAxis.Column, firstColumn, count, insertBefore), expectedRevision);

    private static EditResult MoveAxis(WorksSession session, MoveWorksheetAxis edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "excel.structure.move", [edit]));
    }
}
