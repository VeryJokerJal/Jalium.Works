using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public sealed record WorkbookModelFilter(WorkbookModelField Field, ImmutableArray<WorkbookModelValue> Values);

/// <summary>Groups observed rows at the specified grain, then evaluates measures in each group's filter context.</summary>
public sealed record WorkbookModelQuery(Guid GrainTableId, ImmutableArray<WorkbookModelField> GroupBy,
    ImmutableArray<Guid> Measures, ImmutableArray<WorkbookModelFilter> Filters = default, int? MaximumGroups = null);

public sealed record WorkbookModelResultRow(ImmutableArray<WorkbookModelValue> Key, ImmutableArray<WorkbookModelValue> Values);

public sealed record WorkbookModelResult(ImmutableArray<WorkbookModelResultRow> Rows, ImmutableArray<WorkbookModelValue> Totals,
    int MatchingRows, bool Truncated);

public static partial class WorkbookModels
{
    /// <summary>Resolves and materializes calculated columns atomically. The input remains unchanged on errors.</summary>
    public static WorkbookDataModel Prepare(WorkbookDataModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        RequireValid(new(SchemaIssues(model, preparing: true, cancellationToken).ToImmutable()));
        var schema = new WorkbookModelSchema(model);
        var formulas = new WorkbookModelFormulas(schema);
        var runtime = new WorkbookModelRuntime(schema, cancellationToken, preparing: true);
        var active = new HashSet<WorkbookModelField>();
        runtime.MaterializeColumn = Materialize;
        foreach (var field in formulas.ColumnOrder) Materialize(field);
        var issues = ImmutableArray.CreateBuilder<WorkbookModelIssue>();
        ValidateKeys(schema, issues, cancellationToken);
        RequireValid(new(issues.ToImmutable()));
        if (formulas.ColumnOrder.IsEmpty) return model;
        return model with
        {
            Tables = [.. model.Tables.Select(table => table.Columns.Any(column => column.Expression is not null) ? table with
            {
                Columns = [.. table.Columns.Select(column => schema.Fields[new(table.Id, column.Id)])]
            } : table)]
        };

        void Materialize(WorkbookModelField field)
        {
            if (!runtime.IsPending(field)) return;
            if (active.Count >= 128)
                throw new WorkbookModelException(new(WorkbookModelIssueCode.InvalidExpression,
                    $"计算 {schema.Label(field)} 的关系依赖层次过深。", field.ColumnId));
            if (!active.Add(field))
                throw new WorkbookModelException(new(WorkbookModelIssueCode.CircularCalculation,
                    $"计算 {schema.Label(field)} 通过筛选或关系引用自身。", field.ColumnId));
            try
            {
                var evaluator = new WorkbookModelEvaluation(runtime, formulas, new(runtime));
                var column = schema.Fields[field];
                var builder = new WorkbookModelColumnBuilder(column.Type);
                int rows = schema.Tables[field.TableId].RowCount;
                for (int row = 0; row < rows; row++)
                {
                    runtime.Check(row);
                    try
                    {
                        var value = evaluator.Evaluate(formulas.Columns[field], new(new(field.TableId), row));
                        builder.Add(ConvertColumnValue(value, column.Type));
                    }
                    catch (Exception error) when (error is ArgumentException or InvalidOperationException and not WorkbookModelException or ArithmeticException)
                    {
                        throw new WorkbookModelException(new(WorkbookModelIssueCode.InvalidExpression,
                            $"{schema.Label(field)} 的第 {row + 1} 行无法计算。{error.Message}", column.Id, row + 1));
                    }
                }
                runtime.SetCalculatedColumn(field,
                    builder.Build(column.Id, column.Name) with { Expression = column.Expression, IsKey = column.IsKey });
            }
            finally { active.Remove(field); }
        }
    }

    internal static WorkbookModelValue ConvertColumnValue(WorkbookModelValue value, WorkbookModelType target)
    {
        if (value.IsBlank || value.Type == target) return value;
        if (target == WorkbookModelType.Text) return WorkbookModelValue.FromText(value.ToString());
        if (value.IsNumeric)
            return target switch
            {
                WorkbookModelType.DecimalNumber => WorkbookModelValue.FromNumber(value.GetNumber()),
                WorkbookModelType.Currency => WorkbookModelValue.FromCurrency(value.GetExactNumber()),
                WorkbookModelType.WholeNumber => WorkbookModelValue.FromInteger(
                    checked((long)decimal.Round(value.GetExactNumber(), 0, MidpointRounding.ToEven))),
                WorkbookModelType.Boolean => WorkbookModelValue.FromBoolean(value.GetNumber() != 0),
                _ => throw new InvalidOperationException("计算结果与目标列类型不匹配。")
            };
        throw new InvalidOperationException("计算结果与目标列类型不匹配。");
    }

    public static ImmutableArray<WorkbookModelField> ExpandHierarchy(WorkbookDataModel model, Guid hierarchyId,
        int? levels = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var hierarchy = model.Hierarchies.FirstOrDefault(item => item.Id == hierarchyId) ??
            throw new ArgumentException("找不到模型层次。", nameof(hierarchyId));
        int count = levels ?? hierarchy.Levels.Length;
        if (count < 1 || count > hierarchy.Levels.Length) throw new ArgumentOutOfRangeException(nameof(levels));
        return [.. hierarchy.Levels.Take(count).Select(column => new WorkbookModelField(hierarchy.TableId, column))];
    }

    public static WorkbookModelResult Query(WorkbookDataModel model, WorkbookModelQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(query);
        RequireValid(new(SchemaIssues(model, preparing: false, cancellationToken).ToImmutable()));
        var schema = new WorkbookModelSchema(model);
        if (!schema.Tables.ContainsKey(query.GrainTableId) || query.GroupBy.IsDefault || query.Measures.IsDefaultOrEmpty ||
            query.Measures.Distinct().Count() != query.Measures.Length || query.Measures.Any(id => !schema.Measures.ContainsKey(id)) ||
            query.GroupBy.Distinct().Count() != query.GroupBy.Length || query.MaximumGroups is <= 0)
            throw new ArgumentException("分析需要有效的粒度表、分组字段和度量。", nameof(query));

        var formulas = new WorkbookModelFormulas(schema);
        var runtime = new WorkbookModelRuntime(schema, cancellationToken);
        var groups = new List<ImmutableArray<ModelLookupStep>>(query.GroupBy.Length);
        foreach (var field in query.GroupBy)
        {
            if (!schema.Fields.ContainsKey(field) ||
                !WorkbookModelTopology.TryLookupPath(schema, query.GrainTableId, field.TableId, true, out var path))
                throw new WorkbookModelException(new(WorkbookModelIssueCode.InvalidReference,
                    "分组列需要有一条能向粒度表传播筛选的活动多对一查找路径。", field.ColumnId));
            groups.Add(path);
        }
        var selection = query.Filters.IsDefault ? [] : query.Filters;
        var all = new WorkbookModelFilterState(runtime);
        all.Apply(selection);
        var totals = EvaluateMeasures(all);
        int matches = 0;
        if (query.GroupBy.IsEmpty)
            return new([new([], totals)], totals, all.Rows(query.GrainTableId).Count(), false);

        var found = GroupKeys(all, query, groups, runtime, out matches, out bool truncated);
        var rows = ImmutableArray.CreateBuilder<WorkbookModelResultRow>(found.Count);
        foreach (var key in found)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var filter = selection.ToBuilder();
            for (int i = 0; i < key.Length; i++) filter.Add(new(query.GroupBy[i], [key[i]]));
            var context = new WorkbookModelFilterState(runtime);
            context.Apply(filter.ToImmutable());
            rows.Add(new([.. key], EvaluateMeasures(context)));
        }
        return new(rows.MoveToImmutable(), totals, matches, truncated);

        ImmutableArray<WorkbookModelValue> EvaluateMeasures(WorkbookModelFilterState context)
        {
            var evaluator = new WorkbookModelEvaluation(runtime, formulas, context);
            var values = ImmutableArray.CreateBuilder<WorkbookModelValue>(query.Measures.Length);
            foreach (Guid id in query.Measures)
            {
                try { values.Add(evaluator.Measure(id)); }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException and not WorkbookModelException or ArithmeticException)
                {
                    throw new WorkbookModelException(new(WorkbookModelIssueCode.InvalidExpression,
                        $"度量 {schema.Measures[id].Name} 无法计算。{error.Message}", id));
                }
            }
            return values.MoveToImmutable();
        }
    }

    private static List<WorkbookModelValue[]> GroupKeys(WorkbookModelFilterState filters, WorkbookModelQuery query,
        List<ImmutableArray<ModelLookupStep>> paths, WorkbookModelRuntime runtime, out int matches, out bool truncated)
    {
        var keys = new HashSet<WorkbookModelValue[]>(ModelTupleComparer.Instance);
        var ordered = new List<WorkbookModelValue[]>();
        var candidate = new WorkbookModelValue[paths.Count];
        truncated = false;
        matches = 0;
        foreach (int row in filters.Rows(query.GrainTableId))
        {
            matches++;
            if (truncated) continue;
            for (int i = 0; i < paths.Count; i++)
                candidate[i] = runtime.ReadRelated(query.GroupBy[i], paths[i], row);
            if (keys.Contains(candidate)) continue;
            if (ordered.Count == query.MaximumGroups)
            {
                truncated = true;
                continue;
            }
            var copy = (WorkbookModelValue[])candidate.Clone();
            keys.Add(copy);
            ordered.Add(copy);
        }
        return ordered;
    }
}

public sealed record SetWorkbookDataModel(WorkbookDataModel? Model) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (workbook.DataModel == Model) return workbook;
        return workbook with { DataModel = Model is null || Model.IsEmpty ? null : WorkbookModels.Prepare(Model) };
    }
}
