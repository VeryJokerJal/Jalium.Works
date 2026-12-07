using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    public static ImmutableArray<WorkbookSlicer> GetSlicers(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).Slicers;

    public static WorkbookSlicerState GetSlicerState(WorksSession session, Guid slicerId, long? revision = null) =>
        WorkbookSlicers.State(GetDocument(session, revision), slicerId);

    public static ImmutableArray<string> GetSlicerFields(WorksSession session, WorkbookSlicerConnection connection,
        WorkbookSlicerKind kind, long? revision = null) => WorkbookSlicers.SourceFields(GetDocument(session, revision), connection, kind);

    public static ImmutableArray<WorkbookSlicerConnection> GetCompatibleSlicerConnections(WorksSession session, WorkbookSlicerConnection source,
        string field, WorkbookSlicerKind kind, long? revision = null) =>
        WorkbookSlicers.CompatibleConnections(GetDocument(session, revision), source, field, kind);

    public static EditResult SetSlicer(WorksSession session, WorkbookSlicer slicer, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(slicer);
        return ApplyPivotEdit(session, new SetWorkbookSlicer(slicer.Id, slicer), expectedRevision);
    }

    /// <summary>Replaces the selection. Pass an empty array to include every member.</summary>
    public static EditResult SelectSlicerMembers(WorksSession session, Guid id, ImmutableArray<FormulaValue> selected,
        long? expectedRevision = null) => ChangeSlicer(session, id, expectedRevision, slicer =>
    {
        if (slicer.Kind != WorkbookSlicerKind.Members) throw new WorksheetPivotException("请选择成员切片器。");
        return slicer with { SelectedItems = selected };
    });

    /// <summary>Selects inclusive dates. Pass null to clear the timeline.</summary>
    public static EditResult SelectTimelineDates(WorksSession session, Guid id, WorkbookTimelineRange? range,
        long? expectedRevision = null) => ChangeSlicer(session, id, expectedRevision, slicer =>
    {
        if (slicer.Kind != WorkbookSlicerKind.Timeline) throw new WorksheetPivotException("请选择时间线。");
        return slicer with { DateRange = range };
    });

    public static EditResult ClearSlicer(WorksSession session, Guid id, long? expectedRevision = null) =>
        ChangeSlicer(session, id, expectedRevision, slicer => slicer with { SelectedItems = [], DateRange = null });

    public static EditResult SetSlicerConnections(WorksSession session, Guid id, ImmutableArray<WorkbookSlicerConnection> connections,
        long? expectedRevision = null) => ChangeSlicer(session, id, expectedRevision, slicer => slicer with { Connections = connections });

    public static EditResult RefreshSlicer(WorksSession session, Guid id, long? expectedRevision = null) =>
        ApplyPivotEdit(session, new RefreshWorkbookSlicer(id), expectedRevision);

    public static EditResult DeleteSlicer(WorksSession session, Guid id, long? expectedRevision = null) =>
        ApplyPivotEdit(session, new SetWorkbookSlicer(id, null), expectedRevision);

    private static EditResult ChangeSlicer(WorksSession session, Guid id, long? expectedRevision, Func<WorkbookSlicer, WorkbookSlicer> edit)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return SetSlicer(session, edit(WorkbookSlicers.Find(workbook, id)), snapshot.Revision);
    }
}
