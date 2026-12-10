using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Returns editable worksheet drawings at the requested revision.</summary>
    public static ImmutableArray<WorksheetDrawing> GetDrawings(WorksSession session, Guid sheetId, long? revision = null) =>
        SheetForOutline(GetDocument(session, revision), sheetId).Drawings;

    /// <summary>Inserts, replaces or deletes a worksheet drawing in one revision-checked command.</summary>
    public static EditResult SetDrawing(WorksSession session, Guid sheetId, Guid drawingId, WorksheetDrawing? drawing,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook)
            throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        _ = SheetForOutline(workbook, sheetId);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.drawings",
            [new SetWorksheetDrawing(sheetId, drawingId, drawing)]));
    }

    /// <summary>Finds the topmost editable drawing under a point in logical worksheet pixels.</summary>
    public static WorksheetDrawing? HitTestDrawing(WorksSession session, Guid sheetId, double x, double y, long? revision = null)
    {
        var workbook = GetDocument(session, revision);
        var sheet = SheetForOutline(workbook, sheetId);
        var calculation = new WorkbookCalculation(workbook);
        var layout = DocumentOutput.CreateWorksheetGeometry(sheet, calculation, calculation.GetRowVisibility(sheetId),
            calculation.GetColumnVisibility(sheetId));
        return WorksheetDrawings.HitTest(sheet, layout, x, y);
    }
}
