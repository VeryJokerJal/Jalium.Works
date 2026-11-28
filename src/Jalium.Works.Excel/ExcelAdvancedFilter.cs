using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    public static WorksheetAdvancedFilter? GetAdvancedFilter(WorksSession session, Guid sheetId, long? revision = null)
        => SheetForOutline(GetDocument(session, revision), sheetId).AdvancedFilter;

    /// <summary>Evaluates criteria and projected output against an immutable workbook revision.</summary>
    public static Task<WorksheetAdvancedFilterPreview> PreviewAdvancedFilterAsync(WorksSession session, ApplyWorksheetAdvancedFilter filter,
        long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(filter);
        return PreviewAdvancedFilterAsync(session.GetSnapshot(revision), filter, cancellationToken);
    }

    internal static Task<WorksheetAdvancedFilterPreview> PreviewAdvancedFilterAsync(DocumentSnapshot snapshot,
        ApplyWorksheetAdvancedFilter filter, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var workbook = snapshot.Document as WorkbookDocument ?? throw new InvalidOperationException("当前文档不是工作簿。");
        return Task.Run(() =>
        {
            var plan = new WorkbookCalculation(workbook).PlanAdvancedFilter(filter, token);
            return new WorksheetAdvancedFilterPreview(snapshot.Revision, filter.Source.Bottom - filter.Source.Top,
                plan.MatchingRows, plan.Output, plan.OccupiedCells);
        }, token);
    }

    /// <summary>Applies the filter or writes the requested extraction in one undoable transaction.</summary>
    public static EditResult ApplyAdvancedFilter(WorksSession session, ApplyWorksheetAdvancedFilter filter, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return EditAdvancedFilter(session, filter, expectedRevision);
    }

    public static EditResult ClearAdvancedFilter(WorksSession session, Guid sheetId, long? expectedRevision = null)
        => EditAdvancedFilter(session, new ClearWorksheetAdvancedFilter(sheetId), expectedRevision);

    public static EditResult ReapplyAdvancedFilter(WorksSession session, Guid sheetId, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (GetAdvancedFilter(session, sheetId, snapshot.Revision) is not { IsActive: true } current)
            throw new InvalidOperationException("当前工作表没有正在应用的高级筛选。");
        if (!WorksheetAdvancedFilters.CanReapply(current))
            throw new InvalidOperationException("源文件只保存了筛选结果。请先指定条件区域或唯一记录。");
        return ApplyAdvancedFilter(session, new(sheetId, current.Source, current.Criteria, UniqueOnly: current.UniqueOnly), snapshot.Revision);
    }

    private static EditResult EditAdvancedFilter(WorksSession session, DocumentEdit edit, long? revision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var current = session.GetSnapshot(revision);
        return session.ApplyCommands(new(current.Document.Id, current.Revision, Guid.NewGuid(), "excel.advancedFilter", [edit]));
    }
}
