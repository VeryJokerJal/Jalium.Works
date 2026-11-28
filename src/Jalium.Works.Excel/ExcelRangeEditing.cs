using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Fills a rectangle along one axis against the expected workbook revision.</summary>
    public static EditResult AutoFill(WorksSession session, AutoFillWorksheetRange fill, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(fill);
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "excel.range.fill", [fill]));
    }

    /// <summary>Checks the destination geometry and reports data and objects that the move would replace.</summary>
    public static WorksheetRangeMovePreview PreviewMoveCells(WorksSession session, MoveWorksheetRange move, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(move);
        return move.Preview(GetDocument(session, revision));
    }

    /// <summary>Moves one range with its references in a single undoable, revision-checked edit.</summary>
    public static EditResult MoveCells(WorksSession session, MoveWorksheetRange move, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(move);
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot();
        return session.ApplyCommands(new(snapshot.Document.Id, expectedRevision ?? snapshot.Revision, move.MoveId, "excel.range.move", [move]));
    }
}
