using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Gets a table's own filter scope and conditions at the requested revision.</summary>
    public static WorksheetFilter? GetTableFilter(WorksSession session, Guid sheetId, Guid tableId, long? revision = null)
    {
        var table = SheetForOutline(GetDocument(session, revision), sheetId).Tables.FirstOrDefault(table => table.Id == tableId)
            ?? throw new ArgumentException("找不到结构化表格。", nameof(tableId));
        return table.ShowFilterButtons ? new(table.FilterRange, table.FilterColumns) : null;
    }

    /// <summary>Applies a table's filter columns. Empty columns clear the table filter in one undoable transaction.</summary>
    public static EditResult SetTableFilter(WorksSession session, Guid sheetId, Guid tableId, ImmutableArray<WorksheetFilterColumn> columns,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "excel.table.filter",
            [new SetWorkbookTableFilter(sheetId, tableId, columns)]));
    }

    /// <summary>Finds date groups for the specified column in a fixed workbook revision.</summary>
    public static Task<WorksheetFilterDateOptions> GetFilterDatesAsync(WorksSession session, Guid sheetId, CellRange range,
        int absoluteColumn, WorksheetFilterDateLevel level, int maximumGroups = 1000, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var workbook = GetDocument(session, revision);
        return Task.Run(() => new WorkbookCalculation(workbook).GetFilterDates(sheetId, range, absoluteColumn, level,
            maximumGroups, cancellationToken), cancellationToken);
    }

    /// <summary>Finds available filter colors or icons in one column at the requested revision.</summary>
    public static Task<WorksheetFilterVisualOptions> GetFilterVisualsAsync(WorksSession session, Guid sheetId, CellRange range,
        int absoluteColumn, WorksheetFilterVisualKind kind, int maximumChoices = 1000, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var workbook = GetDocument(session, revision);
        return Task.Run(() => new WorkbookCalculation(workbook).GetFilterVisuals(sheetId, range, absoluteColumn, kind,
            maximumChoices, cancellationToken), cancellationToken);
    }
}
