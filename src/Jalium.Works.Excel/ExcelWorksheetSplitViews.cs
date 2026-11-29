using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Reads the current split layout, including scrolling, active pane and each pane's selection.</summary>
    public static WorksheetSplitView? GetWorksheetSplitView(WorksSession session, Guid sheetId)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.GetEditorSession().GetWorksheetSplitView(sheetId);
    }

    /// <summary>Creates, resizes or clears a split in one undoable edit. A split replaces frozen panes.</summary>
    public static EditResult SetWorksheetSplit(WorksSession session, Guid sheetId, WorksheetSplitView? view, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(),
            "excel.splitView", [new SetWorksheetSplitView(sheetId, view)]));
    }

    /// <summary>Updates pane scrolling and selection without changing the document revision or undo history.</summary>
    public static void UpdateWorksheetSplitViewport(WorksSession session, Guid sheetId, WorksheetSplitView view)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(view);
        session.GetEditorSession().UpdateWorksheetSplitViewport(sheetId, view);
    }
}
