using System.Collections.Immutable;

namespace Jalium.Works.Engine;

internal sealed partial class WorkbookModelFormulas
{
    private ModelTableExpression BindTable(ModelExpression expression, BindingContext context, int depth)
    {
        if (depth > 96) throw new FormatException("表达式层次过深。");
        if (expression is ModelName { Bracketed: false } name && _tables.TryGetValue(name.Name, out var table))
            return new ModelTableScan(new(table.Id), ModelTableScanKind.Table);
        if (expression is not ModelFunctionName function) throw new FormatException("参数需要返回表的模型表达式。");

        var args = function.Arguments;
        depth++;
        switch (function.Name.ToUpperInvariant())
        {
            case "FILTER":
                CheckArgumentCount(function.Name, args.Length, 2, 2);
                var input = BindTable(args[0], context, depth);
                return new ModelTableSelection(input, Bind(args[1], context.ForRow(input.Source), depth));
            case "CALCULATETABLE":
                if (context.BooleanFilter) throw new FormatException("CALCULATE 的布尔条件不能嵌套 CALCULATETABLE。");
                CheckArgumentCount(function.Name, args.Length, 1, int.MaxValue);
                return new ModelTableCalculation(BindTable(args[0], context.AfterTransition(), depth), BindFilters(args, context, depth));
            case "VALUES":
                CheckArgumentCount(function.Name, args.Length, 1, 1);
                return new ModelTableScan(BindScope(args, context), ModelTableScanKind.Values);
            case "DISTINCT":
                CheckArgumentCount(function.Name, args.Length, 1, 1);
                var distinct = BindScope(args, context);
                if (distinct.WholeTable)
                    foreach (var column in _schema.Tables[distinct.Table].Columns) context.AddColumn(new(distinct.Table, column.Id));
                return new ModelTableScan(distinct, ModelTableScanKind.Distinct);
            case "ALL":
            case "ALLNOBLANKROW":
                CheckArgumentCount(function.Name, args.Length, 1, int.MaxValue);
                return new ModelTableScan(BindScope(args, context), function.Name.Equals("ALL", StringComparison.OrdinalIgnoreCase)
                    ? ModelTableScanKind.All : ModelTableScanKind.AllNoBlankRow);
        }
        if (Enum.TryParse<ModelDateFunction>(function.Name, true, out var date))
            return BindDateSelection(date, function.Name, args, context, depth);
        throw new FormatException($"{function.Name} 不能在此处返回模型表。");
    }

    private ModelRowSource BindScope(ImmutableArray<ModelExpression> args, BindingContext context) =>
        args.Length == 1 && args[0] is ModelName { Bracketed: false } name && _tables.TryGetValue(name.Name, out var table)
            ? new(table.Id)
            : BindColumns(args, context);

    private ModelRowSource BindColumns(IEnumerable<ModelExpression> arguments, BindingContext context)
    {
        var fields = arguments.Select(argument => ResolveArgument(argument, context.DefaultTable)).ToImmutableArray();
        if (fields.IsEmpty || fields.Any(field => field.TableId != fields[0].TableId) ||
            fields.Distinct().Count() != fields.Length)
            throw new FormatException("筛选列必须互不重复并属于同一模型表。");
        foreach (var field in fields) context.AddColumn(field);
        return new(fields[0].TableId, fields);
    }

    private ImmutableArray<ModelFilterArgument> BindFilters(ImmutableArray<ModelExpression> args,
        BindingContext context, int depth) => [.. args.Skip(1).Select(arg => BindFilterArgument(arg, context, depth))];

    private ModelFilterArgument BindFilterArgument(ModelExpression arg, BindingContext context, int depth)
    {
        if (arg is ModelFunctionName function)
        {
            var args = function.Arguments;
            switch (function.Name.ToUpperInvariant())
            {
                case "REMOVEFILTERS":
                case "ALL":
                    return new ModelClearFilter(args.IsEmpty ? null : BindScope(args, context));
                case "ALLEXCEPT":
                    CheckArgumentCount(function.Name, args.Length, 2, int.MaxValue);
                    var scope = BindScope([args[0]], context);
                    var except = BindColumns(args.Skip(1), context);
                    if (!scope.WholeTable || except.Table != scope.Table)
                        throw new FormatException("ALLEXCEPT 需要一张表及该表中要保留筛选的列。");
                    return new ModelClearFilter(scope, except.Columns);
                case "KEEPFILTERS":
                    CheckArgumentCount(function.Name, args.Length, 1, 1);
                    return new ModelApplyFilter(BindFilterExpression(args[0], context, depth), true);
                case "USERELATIONSHIP":
                    CheckArgumentCount(function.Name, args.Length, 2, 2);
                    return new ModelUseRelationship(BindRelationship(function, context, out _));
                case "CROSSFILTER":
                    CheckArgumentCount(function.Name, args.Length, 3, 3);
                    var relationship = BindRelationship(function, context, out bool reversed);
                    return new ModelCrossFilter(relationship, BindDirection(args[2], relationship, reversed));
            }
        }
        return new ModelApplyFilter(BindFilterExpression(arg, context, depth), false);
    }

    private ModelTableExpression BindFilterExpression(ModelExpression arg, BindingContext context, int depth)
    {
        if (arg is ModelName { Bracketed: false } table && _tables.ContainsKey(table.Name) ||
            arg is ModelFunctionName function && (function.Name.ToUpperInvariant() is
                "FILTER" or "ALL" or "ALLNOBLANKROW" or "VALUES" or "DISTINCT" or "CALCULATETABLE" ||
                Enum.TryParse<ModelDateFunction>(function.Name, true, out _)))
            return BindTable(arg, context, depth);

        var fields = new HashSet<WorkbookModelField>();
        CollectPredicateColumns(arg, context.DefaultTable, fields, depth);
        if (fields.Count == 0 || fields.Any(field => field.TableId != fields.First().TableId))
            throw new FormatException("CALCULATE 的布尔条件需要引用同一张表中的列。");
        var source = new ModelRowSource(fields.First().TableId, [.. fields]);
        var predicate = Bind(arg, context.ForRow(source, booleanFilter: true), depth);
        // The implicit ALL is the domain of the predicate. Scalar aggregates still see the original context.
        return new ModelTableSelection(new ModelTableScan(source, ModelTableScanKind.All), predicate);
    }

    private void CollectPredicateColumns(ModelExpression expression, Guid table, HashSet<WorkbookModelField> fields, int depth)
    {
        if (depth > 96) throw new FormatException("表达式层次过深。");
        switch (expression)
        {
            case ModelName { Bracketed: true } name:
                var field = ResolveField(name, table, required: false);
                if (field is { } column) fields.Add(column);
                else if (_measures.ContainsKey(name.Name)) throw new FormatException("CALCULATE 的布尔条件不能引用度量。");
                else throw new FormatException($"找不到列 {Display(name)}。");
                break;
            case ModelUnary unary:
                CollectPredicateColumns(unary.Operand, table, fields, depth + 1);
                break;
            case ModelBinary binary:
                CollectPredicateColumns(binary.Left, table, fields, depth + 1);
                CollectPredicateColumns(binary.Right, table, fields, depth + 1);
                break;
            case ModelFunctionName function:
                var call = function.Name.ToUpperInvariant();
                if (call is "CALCULATE" or "CALCULATETABLE")
                    throw new FormatException("CALCULATE 的布尔条件不能嵌套上下文转换。");
                if (call is "SUM" or "AVERAGE" or "MIN" or "MAX" or "COUNT" or "COUNTA" or "DISTINCTCOUNT" or "COUNTROWS" or
                    "SUMX" or "AVERAGEX" or "HASONEVALUE" or "SELECTEDVALUE" or "ISFILTERED" or "ISCROSSFILTERED") break;
                foreach (var argument in function.Arguments) CollectPredicateColumns(argument, table, fields, depth + 1);
                break;
        }
    }

    private WorkbookModelRelationship BindRelationship(ModelFunctionName function, BindingContext context, out bool reversed)
    {
        var first = ResolveArgument(function.Arguments[0], context.DefaultTable);
        var second = ResolveArgument(function.Arguments[1], context.DefaultTable);
        var matches = _schema.Model.Relationships.Where(rel =>
            rel.From == first && rel.To == second || rel.From == second && rel.To == first).ToArray();
        if (matches.Length != 1)
            throw new FormatException($"{function.Name} 需要唯一的一条现有关系。");
        context.AddColumn(first);
        context.AddColumn(second);
        reversed = matches[0].From != first;
        return matches[0];
    }

    private static WorkbookModelFilterDirection? BindDirection(ModelExpression expression, WorkbookModelRelationship relationship,
        bool reversed)
    {
        return expression is ModelName { Bracketed: false } name ? name.Name.ToUpperInvariant() switch
        {
            "NONE" => null,
            "BOTH" => WorkbookModelFilterDirection.Both,
            "ONEWAY" when relationship.Cardinality == WorkbookModelCardinality.OneToMany => WorkbookModelFilterDirection.FromTo,
            "ONEWAY" when relationship.Cardinality == WorkbookModelCardinality.ManyToOne => WorkbookModelFilterDirection.ToFrom,
            "ONEWAY_LEFTFILTERSRIGHT" => reversed ? WorkbookModelFilterDirection.ToFrom : WorkbookModelFilterDirection.FromTo,
            "ONEWAY_RIGHTFILTERSLEFT" => reversed ? WorkbookModelFilterDirection.FromTo : WorkbookModelFilterDirection.ToFrom,
            _ => throw new FormatException("CROSSFILTER 的传播方向与关系基数不匹配。")
        } : throw new FormatException("CROSSFILTER 需要传播方向标识。");
    }

    private ModelDateSelection BindDateSelection(ModelDateFunction kind, string name, ImmutableArray<ModelExpression> args,
        BindingContext context, int depth)
    {
        int min = kind switch { ModelDateFunction.DatesBetween => 3, ModelDateFunction.DatesInPeriod => 4, ModelDateFunction.DateAdd => 3, _ => 1 };
        CheckArgumentCount(name, args.Length, min, kind == ModelDateFunction.DatesYtd ? 2 : min);
        var source = BindColumns(args.Take(1), context);
        if (_schema.Fields[source.Columns[0]].Type != WorkbookModelType.DateTime)
            throw new FormatException($"{name} 需要日期时间列作为首个参数。");

        var interval = ModelDateInterval.Day;
        if (kind is ModelDateFunction.DateAdd or ModelDateFunction.DatesInPeriod &&
            !(args[^1] is ModelName { Bracketed: false } token && Enum.TryParse(token.Name, true, out interval)))
            throw new FormatException($"{name} 的日期间隔需使用 DAY、MONTH、QUARTER 或 YEAR。");
        int count = args.Length - (kind is ModelDateFunction.DateAdd or ModelDateFunction.DatesInPeriod ? 2 : 1);
        return new(source, kind, [.. args.Skip(1).Take(count).Select(argument => Bind(argument, context, depth))], interval);
    }

    private ModelScalarCalculation BindTotalPeriod(ModelDateFunction kind, ModelFunctionName function, BindingContext context, int depth)
    {
        var args = function.Arguments;
        CheckArgumentCount(function.Name, args.Length, 2, kind == ModelDateFunction.DatesYtd ? 4 : 3);
        bool fiscal = kind == ModelDateFunction.DatesYtd && (args.Length == 4 ||
            args.Length == 3 && args[2] is ModelConstant { Value.Type: WorkbookModelType.Text });
        var date = BindDateSelection(kind, function.Name, fiscal ? [args[1], args[^1]] : [args[1]], context, depth);
        var filter = new ModelApplyFilter(date, false);
        return new(Bind(args[0], context.AfterTransition(), depth), args.Length - (fiscal ? 1 : 0) > 2
            ? [filter, BindFilterArgument(args[2], context, depth)]
            : [filter]);
    }
}
