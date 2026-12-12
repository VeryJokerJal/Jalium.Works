namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    internal static string ConvertArrayReferences(string formula, bool toOpenXml)
    {
        if (toOpenXml ? !formula.Contains('#') && !formula.Contains('@') &&
                !formula.Contains("LAMBDA", StringComparison.OrdinalIgnoreCase) && !formula.Contains("LET", StringComparison.OrdinalIgnoreCase)
            : !formula.Contains("_xlfn.ANCHORARRAY", StringComparison.OrdinalIgnoreCase) &&
                !formula.Contains("_xlfn.SINGLE", StringComparison.OrdinalIgnoreCase) &&
                !formula.Contains(LambdaParameterPrefix, StringComparison.OrdinalIgnoreCase))
            return formula;
        bool hasEquals = formula.StartsWith('=');
        if (ReadAuditExpression(hasEquals ? formula : "=" + formula) is not { } root) return formula;
        if (hasEquals) formula = formula[1..];
        return (hasEquals ? "=" : "") + formula[..root.Start] + Rewrite(root, null) + formula[root.End..];

        string Rewrite(Expression expression, HashSet<string>? names)
        {
            switch (expression)
            {
                case SpillReference spill:
                    var addressText = formula[spill.Reference.Start..spill.Reference.End];
                    return toOpenXml ? $"_xlfn.ANCHORARRAY({addressText})" : addressText + "#";
                case ImplicitIntersection intersection:
                    var operand = Rewrite(intersection.Operand, names);
                    if (toOpenXml) return $"_xlfn.SINGLE({operand})";
                    return intersection.Operand is Binary && !operand.StartsWith('(') ? $"@({operand})" : "@" + operand;
                case NameReference { Sheet: null } name when names?.Contains(BindingName(name.Name)) == true:
                    return RewriteName(TextOf(expression), name.NameStart - expression.Start, name.Name);
                case Function function:
                    return RewriteFunction(function, names);
                case LambdaCall call:
                    return WithChildren(call, new[] { call.Target }.Concat(call.Arguments).Select(child => (child, Rewrite(child, names))));
                case Binary binary:
                    return WithChildren(binary, [(binary.Left, Rewrite(binary.Left, names)), (binary.Right, Rewrite(binary.Right, names))]);
                case ComputedRange range:
                    return WithChildren(range, [(range.First, Rewrite(range.First, names)), (range.Last, Rewrite(range.Last, names))]);
                case ReferenceIntersection overlap:
                    return WithChildren(overlap, [(overlap.Left, Rewrite(overlap.Left, names)), (overlap.Right, Rewrite(overlap.Right, names))]);
                case ReferenceUnion union:
                    return WithChildren(union, union.Parts.Select(part => (part, Rewrite(part, names))));
                case Unary unary:
                    return WithChildren(unary, [(unary.Operand, Rewrite(unary.Operand, names))]);
                default:
                    return TextOf(expression);
            }
        }

        string RewriteFunction(Function function, HashSet<string>? names)
        {
            var arguments = function.Arguments;
            string result;
            if (function.Name is "LAMBDA" or "LET" && arguments.Count > 0)
            {
                var scope = names is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
                var children = new List<(Expression, string)>();
                bool lambda = function.Name == "LAMBDA";
                for (int index = 0; index < arguments.Count - 1; index++)
                {
                    var argument = arguments[index];
                    if (TryBindingName(argument, lambda, out var variable) && argument is NameReference declaration)
                    {
                        children.Add((declaration, RewriteName(TextOf(declaration), declaration.NameStart - declaration.Start, declaration.Name)));
                        if (!lambda && index + 1 < arguments.Count - 1)
                        {
                            var value = arguments[++index];
                            children.Add((value, Rewrite(value, scope)));
                        }
                        scope.Add(variable);
                    }
                    else children.Add((argument, Rewrite(argument, scope)));
                }
                children.Add((arguments[^1], Rewrite(arguments[^1], scope)));
                result = WithChildren(function, children);
            }
            else result = WithChildren(function, arguments.Select(child => (child, Rewrite(child, names))));
            return names?.Contains(BindingName(function.NameText)) == true
                ? RewriteName(result, function.NameStart - function.Start, function.NameText) : result;
        }

        string TextOf(Expression expression) => formula[expression.Start..expression.End];

        string WithChildren(Expression expression, IEnumerable<(Expression Child, string Text)> children)
        {
            string result = TextOf(expression);
            foreach (var (child, text) in children.Reverse())
            {
                if (child.Start == child.End) continue;
                result = string.Concat(result.AsSpan(0, child.Start - expression.Start), text,
                    result.AsSpan(child.End - expression.Start));
            }
            return result;
        }

        string RewriteName(string text, int nameStart, string name)
        {
            string normalized = BindingName(name);
            return string.Concat(text.AsSpan(0, nameStart), toOpenXml ? LambdaParameterPrefix + normalized : normalized,
                text.AsSpan(nameStart + name.Length));
        }
    }

    private sealed partial class Evaluation
    {
        internal CellAddress? Address => address;
        internal Guid SheetId => sheet.Id;

        internal AreaResult SpillArea(Reference reference)
        {
            if (Sheet(reference.Sheet) is not { } target) return AreaResult.Failure("#REF!");
            var address = reference.AddressAt(Address);
            var key = (target.Id, address);
            book._trace?.AddCell(key);
            book._auditRecorder?.BeforeRead(target.Id, address, track: true);
            if (book._evaluating.Contains(key)) return AreaResult.Failure("#CYCLE!");
            return book._spillPlan?.Anchors.GetValueOrDefault(key)?.Spill is { IsBlocked: false, Range: { } range }
                ? AreaResult.Reference(new(range, target.Name)) : AreaResult.Failure("#REF!");
        }

        internal bool ChargeArray(int count) => (book._remaining -= count) >= 0;
    }

    private abstract partial record Expression
    {
        internal virtual bool MayReturnArray => false;

        internal virtual AreaResult ArrayArea(Evaluation context)
        {
            switch (this)
            {
                case Reference reference:
                    return AreaResult.Reference(reference.AreaAt(context.Address));
                case RangeExpression range:
                    return AreaResult.Reference(range.AreaAt(context.Address));
                case ComputedRange range:
                    return range.Resolve(context);
                case StructuredTableReference table:
                    return table.Resolve(context);
                case NameReference name:
                    var result = context.ResolveName(name.Name, name.Sheet);
                    return new(result.Area, result.Value.Kind == FormulaValueKind.Error ? result.Value : default);
                case Function { ReturnsReference: true } function when !context.TryBinding(function.Name, out _):
                    var resolvedFunction = function.ResolveLookupOrReference(context);
                    return new(resolvedFunction.Area, resolvedFunction.Value.Kind == FormulaValueKind.Error ? resolvedFunction.Value : default);
                default:
                    return default;
            }
        }

        internal virtual ArrayResult EvaluateArray(Evaluation context)
        {
            var result = ArrayArea(context);
            if (result.Area is not { } area)
                return ArrayResult.One(result.Error.Kind == FormulaValueKind.Error ? result.Error : Evaluate(context));
            return ReadArrayArea(context, area);
        }
    }

    private sealed record SpillReference(Reference Reference) : Expression
    {
        internal override bool MayReturnArray => true;
        internal override AreaResult ArrayArea(Evaluation context) => context.SpillArea(Reference);

        protected override FormulaValue EvaluateCore(Evaluation context)
        {
            var area = ArrayArea(context);
            return area.Area is { } reference ? reference.At(context, 0, 0) : area.Error;
        }
    }

    private sealed record ImplicitIntersection(Expression Operand) : Expression
    {
        protected override FormulaValue EvaluateCore(Evaluation context)
        {
            if (Operand is Function { ReturnsReference: true } function && !context.TryBinding(function.Name, out _))
            {
                var resolved = function.ResolveLookupOrReference(context);
                return resolved.Area is { } selected ? context.Intersect(selected) : resolved.Result?.First ?? resolved.Value;
            }
            var reference = Operand.ArrayArea(context);
            if (reference.Area is not { } area)
                return reference.Error.Kind == FormulaValueKind.Error ? reference.Error : Operand.EvaluateArray(context).First;
            return context.Intersect(area);
        }
    }

    private sealed partial record Unary
    {
        internal override bool MayReturnArray => Operand.MayReturnArray;

        internal override ArrayResult EvaluateArray(Evaluation context)
        {
            var input = Operand.EvaluateArray(context);
            return input.Values is null ? ArrayResult.One(Apply(input.First))
                : NewArray(context, input.Rows, input.Columns, (row, column) => Apply(input.At(row, column)));
        }
    }

    private sealed partial record Binary
    {
        internal override bool MayReturnArray => Left.MayReturnArray || Right.MayReturnArray;

        internal override ArrayResult EvaluateArray(Evaluation context)
        {
            var left = Left.EvaluateArray(context);
            if (left.Values is null && left.First.Kind == FormulaValueKind.Error) return left;
            var right = Right.EvaluateArray(context);
            if (right.Values is null && right.First.Kind == FormulaValueKind.Error) return right;
            if (left.Values is null && right.Values is null) return ArrayResult.One(Apply(left.First, right.First));
            return NewArray(context, Math.Max(left.Rows, right.Rows), Math.Max(left.Columns, right.Columns), (row, column) =>
                Apply(ArrayAt(left, row, column), ArrayAt(right, row, column)));
        }
    }

    private static FormulaValue ArrayAt(ArrayResult array, int row, int column)
    {
        row = array.Rows == 1 ? 0 : row;
        column = array.Columns == 1 ? 0 : column;
        return row < array.Rows && column < array.Columns ? array.At(row, column) : FormulaValue.Error("#N/A");
    }

    private static ArrayResult ReadArrayArea(Evaluation context, CellArea area)
    {
        if (!context.HasSheet(area.Sheet)) return ArrayResult.Failure("#REF!");
        context.TrackArea(area);
        return NewArray(context, area.Rows, area.Columns, (row, column) => area.At(context, row, column, track: false));
    }

    private static ArrayResult NewArray(Evaluation context, int rows, int columns, Func<int, int, FormulaValue> valueAt)
    {
        long count = (long)rows * columns;
        if (count <= 0) return ArrayResult.Failure("#CALC!");
        if (count > RangeBudget || !context.ChargeArray((int)count)) return ArrayResult.Failure("#LIMIT!");
        var result = new FormulaValue[(int)count];
        int index = 0;
        for (int row = 0; row < rows; row++)
            for (int column = 0; column < columns; column++)
            {
                var value = valueAt(row, column);
                if (value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" or "#CYCLE!" }) return ArrayResult.One(value);
                result[index++] = value;
            }
        return ArrayResult.Grid(rows, columns, result);
    }
}
