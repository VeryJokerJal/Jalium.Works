using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Lists the saved views of the shared workbook, including the primary view.</summary>
    public static ImmutableArray<WorkbookWindowView> GetWorkbookWindows(WorksSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.GetEditorSession().GetWorkbookWindows();
    }

    /// <summary>Copies a view for a new window. The new view does not create a separate document revision.</summary>
    public static WorkbookWindowView CreateWorkbookWindow(WorksSession session, Guid? sourceWindowId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var engine = session.GetEditorSession();
        return engine.CreateWorkbookWindow(ResolveWindow(engine, sourceWindowId));
    }

    public static void CloseWorkbookWindow(WorksSession session, Guid windowId)
    {
        ArgumentNullException.ThrowIfNull(session);
        var engine = session.GetEditorSession();
        engine.CloseWorkbookWindow(ResolveWindow(engine, windowId));
    }

    public static WorksheetTabSelection SelectWorkbookWindowTabs(WorksSession session, Guid windowId, Guid activeSheetId,
        ImmutableArray<Guid> selectedSheetIds)
    {
        ArgumentNullException.ThrowIfNull(session);
        var engine = session.GetEditorSession();
        return engine.SelectWorksheetTabs(activeSheetId, selectedSheetIds, ResolveWindow(engine, windowId));
    }

    public static WorksheetWindowState GetWorkbookWindowWorksheetView(WorksSession session, Guid windowId, Guid sheetId)
    {
        ArgumentNullException.ThrowIfNull(session);
        var engine = session.GetEditorSession();
        return engine.GetWorksheetWindowState(sheetId, ResolveWindow(engine, windowId));
    }

    /// <summary>Updates the layout and viewport of a secondary window without editing workbook cells.</summary>
    public static void SetSecondaryWorkbookWorksheetView(WorksSession session, Guid windowId, Guid sheetId, WorksheetWindowState state)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.GetEditorSession().SetAdditionalWorksheetWindowState(windowId, sheetId, state);
    }

    public static void SetWorkbookWindowViewport(WorksSession session, Guid windowId, Guid sheetId, WorksheetViewportState viewport)
    {
        ArgumentNullException.ThrowIfNull(session);
        var engine = session.GetEditorSession();
        engine.UpdateWorksheetViewport(sheetId, viewport, ResolveWindow(engine, windowId), notify: true);
    }

    public static void SetWorkbookWindowBounds(WorksSession session, Guid windowId, WorkbookWindowBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(session);
        var engine = session.GetEditorSession();
        engine.SetWorkbookWindowBounds(ResolveWindow(engine, windowId), bounds);
    }

    internal static Guid? ResolveWindow(DocumentSession session, Guid? windowId) =>
        session.Snapshot.Document is WorkbookDocument book && book.PrimaryWindowId == windowId ? null : windowId;
}
