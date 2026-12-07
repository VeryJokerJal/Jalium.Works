using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    public static WorkbookDataModel GetDataModel(WorksSession session, long? revision = null) =>
        GetDocument(session, revision).DataModel ?? WorkbookDataModel.Empty;

    /// <summary>Validates and commits a complete model edit in one undoable transaction.</summary>
    public static EditResult SetDataModel(WorksSession session, WorkbookDataModel? model, long? expectedRevision = null) =>
        EditModel(session, expectedRevision, _ => model);

    public static EditResult SetModelTable(WorksSession session, WorkbookModelTable table, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        return EditModel(session, expectedRevision, model => model with
        {
            Tables = ReplaceItem(model.Tables, table, item => item.Id == table.Id)
        });
    }

    public static EditResult RemoveModelTable(WorksSession session, Guid tableId, long? expectedRevision = null) =>
        EditModel(session, expectedRevision, model => model with
        {
            Tables = model.Tables.RemoveAll(table => table.Id == tableId),
            Relationships = model.Relationships.RemoveAll(relation => relation.From.TableId == tableId || relation.To.TableId == tableId),
            Measures = model.Measures.RemoveAll(measure => measure.TableId == tableId),
            Hierarchies = model.Hierarchies.RemoveAll(hierarchy => hierarchy.TableId == tableId)
        });

    public static EditResult SetModelRelationship(WorksSession session, Guid id, WorkbookModelRelationship? relationship,
        long? expectedRevision = null) =>
        EditModel(session, expectedRevision, model => model with
        {
            Relationships = ReplaceItem(model.Relationships, relationship is null ? null : relationship with { Id = id }, item => item.Id == id)
        });

    public static EditResult SetModelMeasure(WorksSession session, Guid id, WorkbookModelMeasure? measure, long? expectedRevision = null) =>
        EditModel(session, expectedRevision, model => model with
        {
            Measures = ReplaceItem(model.Measures, measure is null ? null : measure with { Id = id }, item => item.Id == id)
        });

    public static EditResult SetModelHierarchy(WorksSession session, Guid id, WorkbookModelHierarchy? hierarchy,
        long? expectedRevision = null) =>
        EditModel(session, expectedRevision, model => model with
        {
            Hierarchies = ReplaceItem(model.Hierarchies, hierarchy is null ? null : hierarchy with { Id = id }, item => item.Id == id)
        });

    public static EditResult SetModelCalculatedColumn(WorksSession session, Guid tableId, Guid columnId, string name,
        WorkbookModelType type, string expression, long? expectedRevision = null) =>
        EditModel(session, expectedRevision, model =>
        {
            var table = model.Tables.FirstOrDefault(item => item.Id == tableId) ?? throw new ArgumentException("找不到模型表。", nameof(tableId));
            var existing = table.Columns.FirstOrDefault(item => item.Id == columnId);
            if (existing is { Expression: null })
                throw new ArgumentException("计算列无法覆盖数据列。", nameof(columnId));
            var column = new WorkbookModelColumn(columnId, name, type, []) { Expression = expression, IsKey = existing?.IsKey == true };
            return model with
            {
                Tables = model.Tables.Replace(table, table with { Columns = ReplaceItem(table.Columns, column, item => item.Id == columnId) })
            };
        });

    public static WorkbookModelTable ReadModelRange(WorksSession session, Guid sheetId, CellRange source, string name,
        long? revision = null, CancellationToken cancellationToken = default) =>
        WorkbookModels.ImportRange(GetDocument(session, revision), sheetId, source, name, cancellationToken);

    public static WorkbookModelResult QueryDataModel(WorksSession session, WorkbookModelQuery query, long? revision = null,
        CancellationToken cancellationToken = default) =>
        WorkbookModels.Query(GetDataModel(session, revision), query, cancellationToken);

    private static EditResult EditModel(WorksSession session, long? revision, Func<WorkbookDataModel, WorkbookDataModel?> edit)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        var workbook = snapshot.Document as WorkbookDocument ?? throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var model = edit(workbook.DataModel ?? WorkbookDataModel.Empty);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.data-model",
            [new SetWorkbookDataModel(model)]));
    }

    private static ImmutableArray<T> ReplaceItem<T>(ImmutableArray<T> items, T? item, Predicate<T> match) where T : class
    {
        for (int index = 0; index < items.Length; index++)
        {
            if (!match(items[index])) continue;
            return item is null ? items.RemoveAt(index) : items.SetItem(index, item);
        }
        return item is null ? items : items.Add(item);
    }
}
