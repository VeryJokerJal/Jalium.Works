using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    public static ImmutableArray<WorkbookPivotTable> GetPivotTables(WorksSession session, Guid sheetId, long? revision = null) =>
        SheetForOutline(GetDocument(session, revision), sheetId).PivotTables;

    public static WorkbookPivotCache ReadPivotSource(WorksSession session, WorkbookPivotSource source, long? revision = null) =>
        WorkbookPivots.ReadSource(GetDocument(session, revision), source);

    public static WorkbookPivotProjection PreviewPivot(WorksSession session, Guid sheetId, WorkbookPivotDefinition definition, long? revision = null)
    {
        var workbook = GetDocument(session, revision);
        var existing = SheetForOutline(workbook, sheetId).PivotTables.FirstOrDefault(item => item.Definition.Id == definition.Id);
        var source = existing?.Definition.Source == definition.Source ? existing.Cache : WorkbookPivots.ReadSource(workbook, definition.Source);
        return WorkbookPivots.Preview(definition, source, existing);
    }

    public static EditResult SetPivot(WorksSession session, Guid sheetId, WorkbookPivotDefinition definition, long? expectedRevision = null) =>
        ApplyPivotEdit(session, new SetWorksheetPivot(sheetId, definition), expectedRevision);

    public static EditResult SetPivotFieldLayout(WorksSession session, Guid sheetId, Guid pivotId, PivotFieldLayout layout,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(layout);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var pivot = WorkbookPivots.Find(workbook, sheetId, pivotId);
        return SetPivot(session, sheetId, layout.ApplyTo(pivot.Definition, pivot.Cache), snapshot.Revision);
    }

    /// <summary>Reformats an existing pivot against its saved cache in one worksheet edit.</summary>
    public static EditResult SetPivotReportLayout(WorksSession session, Guid sheetId, Guid pivotId, WorkbookPivotReportLayout? layout,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var pivot = WorkbookPivots.Find(workbook, sheetId, pivotId);
        return SetPivot(session, sheetId, pivot.Definition with { ReportLayout = layout }, snapshot.Revision);
    }

    /// <summary>Changes one displayed calculation against the saved pivot cache in one worksheet edit.</summary>
    public static EditResult SetPivotValueDisplay(WorksSession session, Guid sheetId, Guid pivotId, int measureIndex,
        WorkbookPivotValueDisplay display, int? baseField = null, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var pivot = WorkbookPivots.Find(workbook, sheetId, pivotId);
        var values = PivotFieldLayout.From(pivot.Definition).ShowValuesAs(measureIndex, display, baseField).Values;
        return SetPivot(session, sheetId, pivot.Definition with { Measures = values }, snapshot.Revision);
    }

    /// <summary>Returns the layout indices for source fields, date groups and calculated fields.</summary>
    public static WorkbookPivotCache GetPivotFieldCache(WorksSession session, Guid sheetId, Guid pivotId, long? revision = null)
    {
        var pivot = WorkbookPivots.Find(GetDocument(session, revision), sheetId, pivotId);
        return WorkbookPivots.LayoutCache(pivot.Definition, pivot.Cache);
    }

    /// <summary>Changes date grouping in one undoable edit of a pivot. Pass null to ungroup the source column.</summary>
    public static EditResult SetPivotDateGrouping(WorksSession session, Guid sheetId, Guid pivotId, int sourceField,
        WorkbookPivotDateGrouping? grouping, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var pivot = WorkbookPivots.Find(workbook, sheetId, pivotId);
        var definition = WorkbookPivots.ConfigureDateGrouping(pivot.Definition, pivot.Cache, sourceField, grouping);
        return SetPivot(session, sheetId, definition, snapshot.Revision);
    }

    /// <summary>Creates or updates a calculated field in one revision. Pass a null formula to remove it.</summary>
    public static EditResult SetPivotCalculatedField(WorksSession session, Guid sheetId, Guid pivotId, string name,
        string? formula, bool addToValues = true, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var pivot = WorkbookPivots.Find(workbook, sheetId, pivotId);
        var definition = WorkbookPivots.ConfigureCalculatedField(pivot.Definition, pivot.Cache, name, formula, addToValues);
        return SetPivot(session, sheetId, definition, snapshot.Revision);
    }

    /// <summary>Creates, edits or removes an item formula for a source field in one revision.</summary>
    public static EditResult SetPivotCalculatedItem(WorksSession session, Guid sheetId, Guid pivotId, int field, string name,
        string? formula, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var pivot = WorkbookPivots.Find(workbook, sheetId, pivotId);
        var definition = WorkbookPivots.ConfigureCalculatedItem(pivot.Definition, pivot.Cache, field, name, formula);
        return SetPivot(session, sheetId, definition, snapshot.Revision);
    }

    /// <summary>Moves a calculated item to a zero-based solve position across the entire pivot.</summary>
    public static EditResult MovePivotCalculatedItem(WorksSession session, Guid sheetId, Guid pivotId,
        int index, int destination, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var pivot = WorkbookPivots.Find(workbook, sheetId, pivotId);
        var items = pivot.Definition.CalculatedItems;
        if ((uint)index >= (uint)items.Length || (uint)destination >= (uint)items.Length)
            throw new WorksheetPivotException("请选择有效的计算项求解顺序。");
        var moved = index == destination ? items : items.RemoveAt(index).Insert(destination, items[index]);
        return SetPivot(session, sheetId, pivot.Definition with { CalculatedItems = moved }, snapshot.Revision);
    }

    /// <summary>Sets member retention for the next refresh and the row or column fields that display missing entries.</summary>
    public static EditResult SetPivotMissingItems(WorksSession session, Guid sheetId, Guid pivotId, int? retainPerField,
        ImmutableArray<int> showItemsWithoutData, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var pivot = WorkbookPivots.Find(workbook, sheetId, pivotId);
        var revised = WorkbookPivots.ConfigureMissingItems(pivot.Definition, retainPerField, showItemsWithoutData);
        return SetPivot(session, sheetId, revised, snapshot.Revision);
    }

    /// <summary>Replaces the row and column sort, filter and item display settings in one revision.</summary>
    public static EditResult SetPivotAxisOptions(WorksSession session, Guid sheetId, Guid pivotId, WorkbookPivotAxisOptions? options,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var pivot = WorkbookPivots.Find(workbook, sheetId, pivotId);
        return SetPivot(session, sheetId, pivot.Definition with { AxisOptions = options }, snapshot.Revision);
    }

    public static EditResult RefreshPivot(WorksSession session, Guid sheetId, Guid pivotId, long? expectedRevision = null) =>
        ApplyPivotEdit(session, new RefreshWorksheetPivot(sheetId, pivotId), expectedRevision);

    public static ImmutableArray<WorkbookPivotBranch> GetPivotBranches(WorksSession session, Guid sheetId, Guid pivotId, long? revision = null) =>
        WorkbookPivots.Branches(WorkbookPivots.Find(GetDocument(session, revision), sheetId, pivotId));

    public static EditResult SetPivotMemberDetails(WorksSession session, Guid sheetId, Guid pivotId, int field, FormulaValue member,
        bool expanded, long? expectedRevision = null) =>
        ApplyPivotEdit(session, new SetWorksheetPivotDetails(sheetId, pivotId, field, member, expanded), expectedRevision);

    public static EditResult SetPivotFieldDetails(WorksSession session, Guid sheetId, Guid pivotId, int field, bool expanded,
        long? expectedRevision = null) =>
        ApplyPivotEdit(session, new SetWorksheetPivotDetails(sheetId, pivotId, field, null, expanded), expectedRevision);

    public static EditResult DeletePivot(WorksSession session, Guid sheetId, Guid pivotId, long? expectedRevision = null) =>
        ApplyPivotEdit(session, new DeleteWorksheetPivot(sheetId, pivotId), expectedRevision);

    public static WorkbookPivotDrilldown DrillDownPivot(WorksSession session, Guid sheetId, Guid pivotId, CellAddress address, long? revision = null) =>
        WorkbookPivots.DrillDown(GetDocument(session, revision), sheetId, pivotId, address);

    private static EditResult ApplyPivotEdit(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.pivot", [edit]));
    }
}
