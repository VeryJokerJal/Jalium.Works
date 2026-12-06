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

    /// <summary>Checks both workbook revisions and reports the cells and objects that would be replaced.</summary>
    public static WorksheetRangeMovePreview PreviewMoveCells(WorksSession source, WorksSession destination, MoveWorkbookRange move,
        long sourceRevision, long destinationRevision)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(move);
        return WorksSession.WithEditSessions(source, destination,
            (from, to) => move.Preview(from, to, sourceRevision, destinationRevision));
    }

    /// <summary>Moves a range between two workbooks as one undoable operation at the supplied revisions.</summary>
    public static WorkbookRangeMoveResult MoveCells(WorksSession source, WorksSession destination, MoveWorkbookRange move,
        long sourceRevision, long destinationRevision)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(move);
        try
        {
            return WorksSession.WithEditSessions(source, destination,
                (from, to) => move.Apply(from, to, sourceRevision, destinationRevision));
        }
        catch (Exception error) when (error is not (WorksSdkException or OutOfMemoryException))
        {
            throw WorksSdk.Fault(error, "excel.range.move");
        }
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
