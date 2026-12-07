using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal readonly record struct ModelLookupStep(WorkbookModelRelationship Relationship, WorkbookModelField Foreign,
    WorkbookModelField Unique);

internal static class WorkbookModelTopology
{
    /// <summary>Finds an active path that resolves one lookup row from a source row.</summary>
    internal static bool TryLookupPath(WorkbookModelSchema schema, Guid from, Guid to, bool requireFilterToSource,
        out ImmutableArray<ModelLookupStep> path) =>
        TryLookupPath(schema.Model.Relationships, from, to, requireFilterToSource, out path);

    internal static bool TryLookupPath(ImmutableArray<WorkbookModelRelationship> relationships, Guid from, Guid to,
        bool requireFilterToSource, out ImmutableArray<ModelLookupStep> path)
    {
        var pending = new Queue<Guid>();
        var steps = new Dictionary<Guid, ModelLookupStep>();
        pending.Enqueue(from);
        while (pending.TryDequeue(out Guid table))
        {
            if (table == to)
            {
                var result = new List<ModelLookupStep>();
                for (Guid current = to; current != from; current = steps[current].Foreign.TableId)
                    result.Add(steps[current]);
                result.Reverse();
                path = [.. result];
                return true;
            }
            foreach (var relation in relationships)
            {
                if (!relation.Active) continue;
                bool fromIsForeign = relation.From.TableId == table &&
                    relation.Cardinality is WorkbookModelCardinality.ManyToOne or WorkbookModelCardinality.OneToOne;
                bool toIsForeign = relation.To.TableId == table &&
                    relation.Cardinality is WorkbookModelCardinality.OneToMany or WorkbookModelCardinality.OneToOne;
                if (requireFilterToSource)
                {
                    fromIsForeign &= relation.Direction is WorkbookModelFilterDirection.ToFrom or WorkbookModelFilterDirection.Both;
                    toIsForeign &= relation.Direction is WorkbookModelFilterDirection.FromTo or WorkbookModelFilterDirection.Both;
                }
                if (!fromIsForeign && !toIsForeign) continue;
                var foreign = fromIsForeign ? relation.From : relation.To;
                var unique = fromIsForeign ? relation.To : relation.From;
                if (unique.TableId != from && steps.TryAdd(unique.TableId, new(relation, foreign, unique)))
                    pending.Enqueue(unique.TableId);
            }
        }
        path = [];
        return false;
    }
}

internal sealed partial class WorkbookModelFormulas
{
    private readonly WorkbookModelSchema _schema;
    private readonly Dictionary<string, WorkbookModelTable> _tables;
    private readonly Dictionary<string, WorkbookModelMeasure> _measures;

    internal WorkbookModelFormulas(WorkbookModelSchema schema)
    {
        _schema = schema;
        _tables = schema.Model.Tables.ToDictionary(table => table.Name, StringComparer.OrdinalIgnoreCase);
        _measures = schema.Model.Measures.ToDictionary(measure => measure.Name, StringComparer.OrdinalIgnoreCase);
        var dependencies = new Dictionary<FormulaKey, HashSet<FormulaKey>>();
        foreach (var (field, column) in schema.Fields)
        {
            if (column.Expression is not { } expression) continue;
            var context = new BindingContext(field.TableId).ForRow(new(field.TableId));
            Columns.Add(field, Compile(expression, context, column.Id, schema.Label(field)));
            dependencies.Add(FormulaKey.ForColumn(field), context.Dependencies);
        }
        foreach (var measure in schema.Model.Measures)
        {
            var context = new BindingContext(measure.TableId);
            Measures.Add(measure.Id, Compile(measure.Expression, context, measure.Id, measure.Name));
            dependencies.Add(FormulaKey.ForMeasure(measure.Id), context.Dependencies);
        }
        var order = SortDependencies(dependencies, key => (key.Id, key.IsMeasure
            ? schema.Measures[key.Id].Name : schema.Label(key.Column)));
        ColumnOrder = [.. order.Where(key => !key.IsMeasure).Select(key => key.Column)];
    }

    internal Dictionary<WorkbookModelField, ModelExpression> Columns { get; } = [];
    internal Dictionary<Guid, ModelExpression> Measures { get; } = [];
    internal ImmutableArray<WorkbookModelField> ColumnOrder { get; }

    private ModelExpression Compile(string source, BindingContext context, Guid id, string name)
    {
        try { return Bind(WorkbookModelExpressionParser.Parse(source), context, 0); }
        catch (FormatException error)
        {
            throw new WorkbookModelException(new(WorkbookModelIssueCode.InvalidExpression, $"{name} 的表达式无效。{error.Message}", id));
        }
    }

    private ModelExpression Bind(ModelExpression expression, BindingContext context, int depth)
    {
        if (depth > 96) throw new FormatException("表达式层次过深。");
        depth++;
        return expression switch
        {
            ModelConstant => expression,
            ModelName name => BindValue(name, context),
            ModelUnary unary => unary with { Operand = Bind(unary.Operand, context, depth) },
            ModelBinary binary => binary with
            {
                Left = Bind(binary.Left, context, depth),
                Right = Bind(binary.Right, context, depth)
            },
            ModelFunctionName function => BindFunction(function, context, depth),
            _ => throw new FormatException("无法绑定表达式。")
        };
    }

    private ModelExpression BindValue(ModelName name, BindingContext context)
    {
        if (!name.Bracketed)
        {
            if (name.Name.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
                return new ModelConstant(WorkbookModelValue.FromBoolean(true));
            if (name.Name.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
                return new ModelConstant(WorkbookModelValue.FromBoolean(false));
            throw new FormatException($"标量字段或度量需要方括号。{name.Name} 无法解析。");
        }
        for (BindingContext? scope = context; scope?.Row is { } source; scope = scope.Outer)
        {
            var column = ResolveField(name, source.Table, required: false);
            if (column is { } rowField && source.Exposes(rowField))
                return BindColumn(rowField, context);
        }
        if (_measures.TryGetValue(name.Name, out var measure) &&
            (name.Table is null || StringComparer.OrdinalIgnoreCase.Equals(name.Table, _schema.Tables[measure.TableId].Name)))
        {
            if (context.BooleanFilter) throw new FormatException("CALCULATE 的布尔条件不能引用度量。可在 FILTER 中使用。");
            context.Dependencies.Add(FormulaKey.ForMeasure(measure.Id));
            return new ModelMeasureReference(measure.Id);
        }
        throw new FormatException(context.Row.HasValue
            ? $"当前行未提供字段 {Display(name)}。读取活动查找表的列时可使用 RELATED。"
            : $"找不到度量 {Display(name)}。在度量表达式中请用汇总函数引用列。");
    }

    private ModelExpression BindFunction(ModelFunctionName function, BindingContext context, int depth)
    {
        var args = function.Arguments;
        if (function.Name.Equals("CALCULATE", StringComparison.OrdinalIgnoreCase))
        {
            if (context.BooleanFilter) throw new FormatException("CALCULATE 的布尔条件不能嵌套 CALCULATE。");
            CheckArgumentCount(function.Name, args.Length, 1, int.MaxValue);
            return new ModelScalarCalculation(Bind(args[0], context.AfterTransition(), depth), BindFilters(args, context, depth));
        }
        var totalPeriod = function.Name.ToUpperInvariant() switch
        {
            "TOTALYTD" => (ModelDateFunction?)ModelDateFunction.DatesYtd,
            "TOTALQTD" => ModelDateFunction.DatesQtd,
            "TOTALMTD" => ModelDateFunction.DatesMtd,
            _ => null
        };
        if (totalPeriod is { } period)
        {
            if (context.BooleanFilter) throw new FormatException("CALCULATE 的布尔条件不能嵌套上下文转换。");
            return BindTotalPeriod(period, function, context, depth);
        }
        if (function.Name.Equals("RELATED", StringComparison.OrdinalIgnoreCase))
        {
            CheckArgumentCount(function.Name, args.Length, 1, 1);
            if (context.BooleanFilter) throw new FormatException("跨表行查找应写在 FILTER 谓词中。");
            if (context.Row is not { } row)
                throw new FormatException("RELATED 需要计算列或迭代函数中的行上下文。");
            var target = ResolveArgument(args[0], row.Table);
            if (!WorkbookModelTopology.TryLookupPath(_schema, row.Table, target.TableId, false, out var path) ||
                path.IsEmpty || !row.Exposes(path[0].Foreign))
                throw new FormatException($"到 {_schema.Label(target)} 没有当前行可以使用的活动查找路径。");
            context.AddColumn(target);
            foreach (var step in path)
            {
                context.AddColumn(step.Foreign);
                context.AddColumn(step.Unique);
            }
            return new ModelRelatedReference(target, path);
        }
        if (!Enum.TryParse<ModelFunctionKind>(function.Name, true, out var kind))
            throw new FormatException($"当前模型运行时不支持函数 {function.Name}。");

        switch (kind)
        {
            case ModelFunctionKind.Blank or ModelFunctionKind.True or ModelFunctionKind.False:
                CheckArgumentCount(function.Name, args.Length, 0, 0);
                break;
            case ModelFunctionKind.Sum or ModelFunctionKind.Average or ModelFunctionKind.Min or ModelFunctionKind.Max or
                ModelFunctionKind.Count or ModelFunctionKind.CountA or ModelFunctionKind.DistinctCount:
                CheckArgumentCount(function.Name, args.Length, 1, 1);
                var field = ResolveArgument(args[0], context.HomeTable);
                if (kind is ModelFunctionKind.Sum or ModelFunctionKind.Average &&
                    _schema.Fields[field].Type is not (WorkbookModelType.WholeNumber or WorkbookModelType.DecimalNumber or WorkbookModelType.Currency))
                    throw new FormatException($"{function.Name} 需要数值列。{_schema.Label(field)} 不是数值列。");
                return new ModelFunction(kind, [BindColumn(field, context)]);
            case ModelFunctionKind.CountRows:
                CheckArgumentCount(function.Name, args.Length, 1, 1);
                return new ModelFunction(kind, [BindTable(args[0], context, depth)]);
            case ModelFunctionKind.SumX or ModelFunctionKind.AverageX:
                CheckArgumentCount(function.Name, args.Length, 2, 2);
                var table = BindTable(args[0], context, depth);
                return new ModelFunction(kind, [table, Bind(args[1], context.ForRow(table.Source), depth)]);
            case ModelFunctionKind.HasOneValue or ModelFunctionKind.SelectedValue:
                CheckArgumentCount(function.Name, args.Length, 1, kind == ModelFunctionKind.SelectedValue ? 2 : 1);
                var source = BindColumns(args.Take(1), context);
                return new ModelFunction(kind, args.Length == 1
                    ? [new ModelTableScan(source, ModelTableScanKind.Values)]
                    : [new ModelTableScan(source, ModelTableScanKind.Values), Bind(args[1], context, depth)]);
            case ModelFunctionKind.IsFiltered or ModelFunctionKind.IsCrossFiltered:
                CheckArgumentCount(function.Name, args.Length, 1, 1);
                return new ModelFunction(kind, [new ModelTableScan(BindScope(args, context), ModelTableScanKind.Table)]);
            case ModelFunctionKind.Divide or ModelFunctionKind.If:
                CheckArgumentCount(function.Name, args.Length, 2, 3);
                break;
            case ModelFunctionKind.Coalesce:
                CheckArgumentCount(function.Name, args.Length, 2, int.MaxValue);
                break;
            case ModelFunctionKind.Date:
                CheckArgumentCount(function.Name, args.Length, 3, 3);
                break;
            case ModelFunctionKind.Round:
                CheckArgumentCount(function.Name, args.Length, 2, 2);
                break;
            default:
                CheckArgumentCount(function.Name, args.Length, 1, 1);
                break;
        }
        return new ModelFunction(kind, [.. args.Select(argument => Bind(argument, context, depth))]);
    }

    private static void CheckArgumentCount(string function, int count, int min, int max)
    {
        if (count < min || count > max) throw new FormatException($"{function} 的参数数量不正确。");
    }

    private WorkbookModelField ResolveArgument(ModelExpression argument, Guid table) =>
        argument is ModelName { Bracketed: true } name ? ResolveField(name, table, required: true)!.Value :
            throw new FormatException("参数需要模型列引用。");

    private WorkbookModelField? ResolveField(ModelName name, Guid defaultTable, bool required)
    {
        var table = name.Table is null ? _schema.Tables[defaultTable] : _tables.GetValueOrDefault(name.Table);
        var column = table?.Columns.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Name, name.Name));
        if (column is not null) return new(table!.Id, column.Id);
        if (required) throw new FormatException($"找不到列 {Display(name)}。");
        return null;
    }

    private static string Display(ModelName name) => $"{name.Table}[{name.Name}]";

    private static ModelColumnReference BindColumn(WorkbookModelField field, BindingContext context)
    {
        context.AddColumn(field);
        return new(field);
    }

    private static ImmutableArray<T> SortDependencies<T>(Dictionary<T, HashSet<T>> dependencies,
        Func<T, (Guid Id, string Name)> describe) where T : notnull
    {
        var indegrees = new Dictionary<T, int>();
        var affected = new Dictionary<T, List<T>>();
        foreach (var (field, edges) in dependencies)
        {
            int count = 0;
            foreach (var edge in edges)
            {
                if (!dependencies.ContainsKey(edge)) continue;
                if (!affected.TryGetValue(edge, out var consumers)) affected.Add(edge, consumers = []);
                consumers.Add(field);
                count++;
            }
            indegrees.Add(field, count);
        }
        var ready = new Queue<T>(indegrees.Where(item => item.Value == 0).Select(item => item.Key));
        var sorted = ImmutableArray.CreateBuilder<T>(dependencies.Count);
        while (ready.TryDequeue(out var item))
        {
            sorted.Add(item);
            if (!affected.TryGetValue(item, out var consumers)) continue;
            foreach (var consumer in consumers)
                if (--indegrees[consumer] == 0) ready.Enqueue(consumer);
        }
        if (sorted.Count != dependencies.Count)
        {
            var first = describe(indegrees.First(item => item.Value != 0).Key);
            throw new WorkbookModelException(new(WorkbookModelIssueCode.CircularCalculation,
                $"计算 {first.Name} 存在循环依赖。", first.Id));
        }
        return sorted.MoveToImmutable();
    }

    private readonly record struct FormulaKey(Guid TableId, Guid Id)
    {
        internal bool IsMeasure => TableId == Guid.Empty;
        internal WorkbookModelField Column => new(TableId, Id);
        internal static FormulaKey ForColumn(WorkbookModelField field) => new(field.TableId, field.ColumnId);
        internal static FormulaKey ForMeasure(Guid id) => new(Guid.Empty, id);
    }

    private sealed class BindingContext(Guid homeTable)
    {
        internal Guid HomeTable { get; } = homeTable;
        internal ModelRowSource? Row { get; private init; }
        internal BindingContext? Outer { get; private init; }
        internal bool BooleanFilter { get; private init; }
        internal HashSet<FormulaKey> Dependencies { get; private init; } = [];
        internal Guid DefaultTable => Row?.Table ?? HomeTable;

        internal void AddColumn(WorkbookModelField field) => Dependencies.Add(FormulaKey.ForColumn(field));

        internal BindingContext ForRow(ModelRowSource source, bool booleanFilter = false) => new(HomeTable)
        {
            Row = source, Outer = this, BooleanFilter = booleanFilter || BooleanFilter, Dependencies = Dependencies
        };

        internal BindingContext AfterTransition() => new(HomeTable) { Dependencies = Dependencies, BooleanFilter = BooleanFilter };
    }
}
