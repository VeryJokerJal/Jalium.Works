using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Locates a range or a name in the reference style stored for the requested revision.</summary>
    public static WorksheetLocation LocateCellReference(WorksSession session, Guid contextSheetId, string address,
        CellAddress anchor, long? revision = null)
    {
        var workbook = GetDocument(session, revision);
        return new WorkbookCalculation(workbook).LocateWorksheetSelection(contextSheetId, address, anchor, workbook.ReferenceStyle);
    }

    public static WorksheetLocation LocateWorksheetSelection(WorksSession session, Guid contextSheetId, string address,
        long? revision = null) => new WorkbookCalculation(GetDocument(session, revision)).LocateWorksheetSelection(contextSheetId, address);

    public static WorksheetLocation LocateWorksheetSelection(WorksSession session, Guid contextSheetId, string address,
        CellAddress anchor, long? revision = null) =>
        new WorkbookCalculation(GetDocument(session, revision)).LocateWorksheetSelection(contextSheetId, address, anchor);

    public static WorkbookDefinedNameInspection InspectDefinedName(WorksSession session, Guid definitionId, Guid contextSheetId,
        CellAddress anchor, long? revision = null) =>
        new WorkbookCalculation(GetDocument(session, revision)).InspectDefinedName(definitionId, contextSheetId, anchor);

    /// <summary>Renames a defined name and updates workbook references in one undoable edit.</summary>
    public static EditResult RenameDefinedName(WorksSession session, Guid definitionId, string name, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.ApplyCommands(new(session.DocumentId, expectedRevision ?? session.GetSnapshot().Revision,
            Guid.NewGuid(), "excel.defined-names", [new RenameWorkbookName(definitionId, name)]));
    }

    public static WorksheetSelection SelectSpecialCells(WorksSession session, Guid sheetId, WorksheetSelection selection,
        CellAddress anchor, WorksheetSelectionCriterion criterion, long? revision = null, CancellationToken cancellationToken = default) =>
        new WorkbookCalculation(GetDocument(session, revision)).SelectSpecialCells(sheetId, selection, anchor, criterion, cancellationToken);

    public static WorksheetSelectionSummary SummarizeWorksheetSelection(WorksSession session, Guid sheetId, WorksheetSelection selection,
        bool includeHidden = false, long? revision = null, CancellationToken cancellationToken = default) =>
        new WorkbookCalculation(GetDocument(session, revision)).SummarizeSelection(sheetId, selection, includeHidden, cancellationToken);

    /// <summary>Finds the next data boundary in a visible row or column, following Control+Arrow navigation.</summary>
    public static CellAddress NavigateWorksheetData(WorksSession session, Guid sheetId, CellAddress start, WorksheetAxis axis,
        bool forward, long? revision = null)
    {
        if (!start.IsValid) throw new ArgumentOutOfRangeException(nameof(start));
        if (!Enum.IsDefined(axis)) throw new ArgumentOutOfRangeException(nameof(axis));
        var calculation = new WorkbookCalculation(GetDocument(session, revision));
        int direction = forward ? 1 : -1;
        return axis == WorksheetAxis.Row
            ? calculation.NavigateDataEdge(sheetId, start, axis, direction, calculation.GetRowVisibility(sheetId), CellAddress.RowCount)
            : calculation.NavigateDataEdge(sheetId, start, axis, direction, calculation.GetColumnVisibility(sheetId), CellAddress.ColumnCount);
    }
}
