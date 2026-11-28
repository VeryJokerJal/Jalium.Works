using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    public static WorksheetSortState? GetSortState(WorksSession session, Guid sheetId, Guid? tableId = null, long? revision = null)
    {
        var sheet = SheetForOutline(GetDocument(session, revision), sheetId);
        if (tableId is null) return sheet.SortState;
        var table = sheet.Tables.FirstOrDefault(item => item.Id == tableId) ??
            throw new ArgumentException("找不到要排序的结构化表格。", nameof(tableId));
        return table.SortState;
    }

    /// <summary>Sorts the records at the requested revision in one undoable edit.</summary>
    public static EditResult ApplySort(WorksSession session, SortRows sort, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sort);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "excel.sort", [sort]));
    }

    public static EditResult ReapplySort(WorksSession session, Guid sheetId, Guid? tableId = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var state = GetSortState(session, sheetId, tableId, snapshot.Revision) ??
            throw new InvalidOperationException("没有已保存的排序设置。");
        return ApplySort(session, new(sheetId, state.Range, state.Keys) { Options = state.Options }, snapshot.Revision);
    }

    /// <summary>Lists evaluated colors or icons for a sort key. The range describes data cells and excludes headings.</summary>
    public static Task<WorksheetFilterVisualOptions> GetSortVisualsAsync(WorksSession session, Guid sheetId, CellRange data, int field,
        WorksheetSortOrientation orientation, WorksheetFilterVisualKind kind, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return GetSortVisualsAsync(session.GetSnapshot(revision), sheetId, data, field, orientation, kind, cancellationToken);
    }

    internal static Task<WorksheetFilterVisualOptions> GetSortVisualsAsync(DocumentSnapshot snapshot, Guid sheetId, CellRange data,
        int field, WorksheetSortOrientation orientation, WorksheetFilterVisualKind kind, CancellationToken token)
    {
        var workbook = snapshot.Document as WorkbookDocument ?? throw new InvalidOperationException("当前文档不是工作簿。");
        return Task.Run(() => new WorkbookCalculation(workbook).GetSortVisuals(sheetId, data, field, orientation, kind, 1000, token), token);
    }
}
