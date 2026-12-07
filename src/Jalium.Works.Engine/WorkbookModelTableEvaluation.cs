using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed record WorkbookModelRow(ModelRowSource Source, int Index, WorkbookModelRow? Outer = null)
{
    internal int Find(WorkbookModelField field)
    {
        for (WorkbookModelRow? row = this; row is not null; row = row.Outer)
            if (row.Source.Exposes(field)) return row.Index;
        throw new InvalidOperationException("表达式引用了不在当前行值中的列。");
    }
}

internal sealed partial class WorkbookModelEvaluation
{
    private IEnumerable<int> EvaluateTable(ModelTableExpression expression, WorkbookModelRow? row) => expression switch
    {
        ModelTableScan table => Scan(table),
        ModelTableSelection selection => EvaluateTable(selection.Input, row).Where(index =>
            Truth(Evaluate(selection.Predicate, new(selection.Source, index, row)))),
        ModelTableCalculation calculation => InContext(calculation.Filters, row).EvaluateTable(calculation.Result, null),
        ModelDateSelection dates => EvaluateDates(dates, row),
        _ => throw new InvalidOperationException("无法求值当前模型表表达式。")
    };

    private IEnumerable<int> Scan(ModelTableScan table)
    {
        var scan = table.Kind is ModelTableScanKind.All or ModelTableScanKind.AllNoBlankRow
            ? filters.Replace(filters.Relationships, []) : filters;
        bool unknown = table.Kind is ModelTableScanKind.Values or ModelTableScanKind.All;
        var rows = scan.Rows(table.Source.Table, unknown);
        return table.Source.WholeTable && table.Kind != ModelTableScanKind.Distinct
            ? rows : DistinctRows(rows, table.Source);
    }

    private IEnumerable<int> DistinctRows(IEnumerable<int> rows, ModelRowSource source)
    {
        var columns = source.WholeTable
            ? runtime.Schema.Tables[source.Table].Columns.Select(column => new WorkbookModelField(source.Table, column.Id)).ToImmutableArray()
            : source.Columns;
        if (columns.Length == 1)
        {
            var values = new HashSet<WorkbookModelValue>(WorkbookModelValueComparer.Instance);
            foreach (int row in rows)
                if (values.Add(runtime.Read(columns[0], row))) yield return row;
        }
        else
        {
            var keys = new HashSet<WorkbookModelValue[]>(ModelTupleComparer.Instance);
            foreach (int row in rows)
                if (keys.Add(ReadTuple(columns, row))) yield return row;
        }
    }

    private WorkbookModelEvaluation InContext(ImmutableArray<ModelFilterArgument> arguments, WorkbookModelRow? row)
    {
        var direct = filters.Direct.ToList();
        var relationships = filters.Relationships.Modify(arguments);
        var specified = new List<WorkbookModelConstraint>();
        var replace = new HashSet<WorkbookModelField>();

        // Each explicit table argument is evaluated in the original context. Its lineage
        // is kept until all modifiers have been applied and the filters can be intersected.
        foreach (var filter in arguments.OfType<ModelApplyFilter>())
        {
            var table = filter.Expression;
            var selected = EvaluateTable(table, row).ToArray();
            var constraints = Constrain(table.Source, selected, filters.Relationships);
            specified.AddRange(constraints);
            if (filter.Keep) continue;
            foreach (var constraint in constraints) replace.UnionWith(constraint.Fields);
            if (table.Source.Columns is { IsDefault: false, Length: 1 } &&
                relationships.IsDateKey(table.Source.Columns[0]))
                replace.UnionWith(FieldsInScope(new(table.Source.Table), relationships));
        }

        var contexts = new Stack<WorkbookModelRow>();
        while (row is not null)
        {
            contexts.Push(row);
            row = row.Outer;
        }
        while (contexts.TryPop(out var current))
        {
            var constraints = Constrain(current.Source, [current.Index], filters.Relationships);
            RemoveFields(direct, constraints.SelectMany(constraint => constraint.Fields).ToHashSet());
            direct.AddRange(constraints);
        }

        foreach (var modifier in arguments.OfType<ModelClearFilter>())
        {
            if (modifier.Source is not { } source) direct.Clear();
            else
            {
                var removed = FieldsInScope(source, relationships).ToHashSet();
                if (!modifier.Except.IsDefault) removed.ExceptWith(modifier.Except);
                RemoveFields(direct, removed);
            }
        }
        RemoveFields(direct, replace);
        direct.AddRange(specified);
        return new(runtime, formulas, filters.Replace(relationships, direct)) { _measureDepth = _measureDepth };
    }

    private IEnumerable<WorkbookModelField> FieldsInScope(ModelRowSource source, ModelRelationshipScope relationships) =>
        source.WholeTable ? relationships.Expanded(source.Table).SelectMany(table => runtime.ScopeColumns(new(table.Table))) : source.Columns;

    private List<WorkbookModelConstraint> Constrain(ModelRowSource source, int[] rows, ModelRelationshipScope relationships)
    {
        if (!source.WholeTable) return [ConstraintFor(source.Columns, rows)];
        var result = new List<WorkbookModelConstraint>();
        foreach (var table in relationships.Expanded(source.Table))
        {
            var columns = runtime.ScopeColumns(new(table.Table));
            var indices = table.Path.IsEmpty ? rows : rows.Select(row => runtime.LookupRow(table.Path, row));
            result.Add(ConstraintFor(columns, indices));
        }
        return result;
    }

    private WorkbookModelConstraint ConstraintFor(ImmutableArray<WorkbookModelField> columns, IEnumerable<int> indices) =>
        columns.Length == 1
            ? new(columns[0], indices.Select(row => runtime.Read(columns[0], row)))
            : new(columns, indices.Select(row => ReadTuple(columns, row)));

    private WorkbookModelValue[] ReadTuple(ImmutableArray<WorkbookModelField> columns, int row)
    {
        var values = new WorkbookModelValue[columns.Length];
        for (int index = 0; index < values.Length; index++) values[index] = runtime.Read(columns[index], row);
        return values;
    }

    private static void RemoveFields(List<WorkbookModelConstraint> direct, HashSet<WorkbookModelField> removed)
    {
        if (removed.Count == 0) return;
        for (int index = direct.Count - 1; index >= 0; index--)
        {
            var projected = direct[index].Without(removed);
            if (projected is null) direct.RemoveAt(index);
            else direct[index] = projected;
        }
    }
}
