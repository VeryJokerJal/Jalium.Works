namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private const string LambdaParameterPrefix = "_xlpm.";
    private const int LambdaDepthLimit = 64;
    private int _lambdaDepth;

    internal static string BindingName(string name) => name.StartsWith(LambdaParameterPrefix, StringComparison.OrdinalIgnoreCase)
        ? name[LambdaParameterPrefix.Length..] : name;

    private sealed record Binding(string Name, ArrayResult Value, Binding? Parent);
    private sealed record LambdaClosure(string[] Parameters, Expression Body, Worksheet Sheet, string? Formula, Binding? Bindings,
        bool WorkbookNamesOnly);

    private sealed partial class Evaluation
    {
        internal bool TryBinding(string name, out ArrayResult value)
        {
            name = BindingName(name);
            for (var scope = bindings; scope is not null; scope = scope.Parent)
            {
                if (!name.Equals(scope.Name, StringComparison.OrdinalIgnoreCase)) continue;
                value = scope.Value;
                return true;
            }
            value = default;
            return false;
        }

        internal Evaluation Bind(string name, ArrayResult value) =>
            new(book, sheet, address, formula, new(name, value, bindings), fixedArray, workbookNamesOnly);

        internal ArrayResult Capture(string[] parameters, Expression body) =>
            ArrayResult.Failure("#CALC!") with { Callable = new(parameters, body, sheet, formula, bindings, workbookNamesOnly) };

        internal ArrayResult Invoke(LambdaClosure lambda, ReadOnlySpan<ArrayResult> values)
        {
            if (values.Length != lambda.Parameters.Length) return ArrayResult.Failure("#VALUE!");
            if (book._lambdaDepth >= LambdaDepthLimit) return ArrayResult.Failure("#NUM!");
            if (!Charge()) return ArrayResult.Failure("#LIMIT!");
            var scope = lambda.Bindings;
            for (int index = 0; index < values.Length; index++)
                scope = new Binding(lambda.Parameters[index], values[index], scope);
            book._lambdaDepth++;
            try { return lambda.Body.EvaluateArray(new Evaluation(book, lambda.Sheet, address, lambda.Formula, scope, fixedArray, lambda.WorkbookNamesOnly)); }
            finally { book._lambdaDepth--; }
        }
    }

    private sealed record LambdaCall(Expression Target, IReadOnlyList<Expression> Arguments) : Expression
    {
        internal override bool MayReturnArray => true;
        protected override FormulaValue EvaluateCore(Evaluation context) => EvaluateArray(context).First;
        internal override ArrayResult EvaluateArray(Evaluation context) => InvokeLambda(context, Target.EvaluateArray(context), Arguments);
    }

    private sealed record ArrayLiteral(int Rows, int Columns, IReadOnlyList<Expression> Items) : Expression
    {
        internal override bool MayReturnArray => true;
        protected override FormulaValue EvaluateCore(Evaluation context) => EvaluateArray(context).First;
        internal override ArrayResult EvaluateArray(Evaluation context) =>
            NewArray(context, Rows, Columns, (row, column) => Items[row * Columns + column].Evaluate(context));
    }

    private static ArrayResult InvokeLambda(Evaluation context, ArrayResult target, IReadOnlyList<Expression> arguments)
    {
        if (target.Callable is not { } lambda) return target.First.Kind == FormulaValueKind.Error
            ? ArrayResult.One(target.First) : ArrayResult.Failure("#VALUE!");
        if (arguments.Count != lambda.Parameters.Length) return ArrayResult.Failure("#VALUE!");
        var values = new ArrayResult[arguments.Count];
        for (int index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            values[index] = argument is Literal { IsOmitted: true } ? ArrayResult.One(FormulaValue.Blank) with { IsOmitted = true }
                : argument.EvaluateArray(context);
            if (IsEvaluationFailure(values[index])) return values[index];
        }
        return context.Invoke(lambda, values);
    }

    private static bool IsEvaluationFailure(ArrayResult value) => value.First is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" or "#CYCLE!" };

    private static bool TryBindingName(Expression expression, bool lambda, out string name)
    {
        name = expression is NameReference { Sheet: null } reference ? BindingName(reference.Name) : "";
        return WorkbookNames.ValidName(name) && (!lambda || !name.Contains('.'));
    }

    internal static bool MayCallDefinedName(string name) => new Function(name.ToUpperInvariant(), []).IsNamedCall;

    private sealed partial record Function
    {
        internal bool IsNamedCall => !IsArrayFunction && !IsFinancialFunction && !IsExtendedDateFunction && !IsStatisticsFunction && !IsNormalDistributionFunction &&
            !IsInformationFunction && !IsTextExtractionFunction && !IsCharacterFunction && Name is not
            ("LAMBDA" or "LET" or "ISOMITTED" or "REDUCE" or "SUMPRODUCT" or "IF" or "IFERROR" or "IFNA" or
             "MATCH" or "XMATCH" or "XLOOKUP" or "VLOOKUP" or "HLOOKUP" or "LOOKUP" or "INDEX" or "OFFSET" or "INDIRECT" or
             "AREAS" or "ISREF" or "ROW" or "ROWS" or "COLUMN" or "COLUMNS" or
             "SUM" or "AVERAGE" or "MIN" or "MAX" or "COUNT" or "COUNTA" or "PRODUCT" or "SUBTOTAL" or
             "SUMIF" or "SUMIFS" or "COUNTIF" or "COUNTIFS" or "AVERAGEIF" or "AVERAGEIFS" or "AND" or "OR" or "CONCAT" or "CONCATENATE" or "TEXTJOIN" or
             "DATE" or "TIME" or "TODAY" or "NOW" or "YEAR" or "MONTH" or "DAY" or "HOUR" or "MINUTE" or "SECOND" or
             "NOT" or "ABS" or "INT" or "SQRT" or "VALUE" or
             "ROUND" or "MOD" or "POWER" or "TRUE" or "FALSE" or "NA");

        private ArrayResult CreateLambda(Evaluation context)
        {
            if (Arguments.Count is < 1 or > 254 || Arguments[^1] is Literal { IsOmitted: true })
                return ArrayResult.Failure("#VALUE!");
            var parameters = new string[Arguments.Count - 1];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < parameters.Length; index++)
            {
                if (!TryBindingName(Arguments[index], lambda: true, out string name) || !seen.Add(name))
                    return ArrayResult.Failure("#VALUE!");
                parameters[index] = name;
            }
            return context.Capture(parameters, Arguments[^1]);
        }

        private ArrayResult EvaluateLet(Evaluation context)
        {
            if (Arguments.Count < 3 || Arguments.Count % 2 == 0 || Arguments[^1] is Literal { IsOmitted: true })
                return ArrayResult.Failure("#VALUE!");
            for (int index = 0; index < Arguments.Count - 1; index += 2)
            {
                if (!TryBindingName(Arguments[index], lambda: false, out string name) || Arguments[index + 1] is Literal { IsOmitted: true })
                    return ArrayResult.Failure("#VALUE!");
                var value = Arguments[index + 1].EvaluateArray(context);
                if (IsEvaluationFailure(value)) return value;
                context = context.Bind(name, value);
            }
            return Arguments[^1].EvaluateArray(context);
        }

        private FormulaValue CheckOmitted(Evaluation context) => Arguments.Count != 1 ? FormulaValue.Error("#VALUE!")
            : FormulaValue.Boolean(Arguments[0] is Literal { IsOmitted: true } ||
                Arguments[0].EvaluateArray(context).IsOmitted);

        private ArrayResult InvokeNamed(Evaluation context)
        {
            if (context.TryCustomFunction(this, out var custom)) return custom;
            var resolved = context.ResolveName(Name, null);
            return resolved.Result is { } result ? InvokeLambda(context, result, Arguments)
                : resolved.Value.Kind == FormulaValueKind.Error ? ArrayResult.One(resolved.Value) : ArrayResult.Failure("#VALUE!");
        }

        private ArrayResult MapArray(Evaluation context)
        {
            if (Arguments.Count < 2) return ArrayResult.Failure("#VALUE!");
            var target = Arguments[^1].EvaluateArray(context);
            if (IsEvaluationFailure(target)) return target;
            if (target.Callable is not { } callback || callback.Parameters.Length != Arguments.Count - 1)
                return ArrayResult.Failure("#VALUE!");
            var inputs = new ArrayResult[Arguments.Count - 1];
            for (int index = 0; index < inputs.Length; index++)
            {
                var input = Arguments[index].EvaluateArray(context);
                if (IsEvaluationFailure(input) || input.Callable is not null || input.Values is null && input.First.Text == "#CALC!")
                    return input;
                if (index > 0 && (input.Rows != inputs[0].Rows || input.Columns != inputs[0].Columns))
                    return ArrayResult.Failure("#VALUE!");
                inputs[index] = input;
            }
            var arguments = new ArrayResult[inputs.Length];
            bool nested = false;
            var mapped = NewArray(context, inputs[0].Rows, inputs[0].Columns, (row, column) =>
            {
                for (int index = 0; index < inputs.Length; index++)
                    arguments[index] = ArrayResult.One(inputs[index].At(row, column));
                return ScalarCallback(context.Invoke(callback, arguments), ref nested);
            });
            return nested && !IsEvaluationFailure(mapped) ? ArrayResult.Failure("#CALC!") : mapped;
        }

        private ArrayResult FoldArray(Evaluation context, bool scan)
        {
            if (Arguments.Count is not (2 or 3)) return ArrayResult.Failure("#VALUE!");
            var target = Arguments[^1].EvaluateArray(context);
            if (IsEvaluationFailure(target)) return target;
            if (target.Callable is not { Parameters.Length: 2 } callback) return ArrayResult.Failure("#VALUE!");
            var input = Arguments[^2].EvaluateArray(context);
            if (IsEvaluationFailure(input) || input.Callable is not null || input.Values is null && input.First.Text == "#CALC!")
                return input;
            bool useFirst = Arguments.Count == 2 || Arguments[0] is Literal { IsOmitted: true };
            var accumulator = useFirst ? ArrayResult.One(input.First) : Arguments[0].EvaluateArray(context);
            if (IsEvaluationFailure(accumulator)) return accumulator;
            var arguments = new ArrayResult[2];

            if (scan)
            {
                bool nested = false;
                var scanned = NewArray(context, input.Rows, input.Columns, (row, column) =>
                    ScalarCallback(useFirst && row == 0 && column == 0 ? accumulator : Step(row, column), ref nested));
                return nested && !IsEvaluationFailure(scanned) ? ArrayResult.Failure("#CALC!") : scanned;
            }

            for (int index = useFirst ? 1 : 0; index < input.Rows * input.Columns; index++)
            {
                if (IsEvaluationFailure(Step(index / input.Columns, index % input.Columns))) break;
            }
            return accumulator;

            ArrayResult Step(int row, int column)
            {
                arguments[0] = accumulator;
                arguments[1] = ArrayResult.One(input.At(row, column));
                return accumulator = context.Invoke(callback, arguments);
            }
        }

        private static FormulaValue ScalarCallback(ArrayResult result, ref bool nested)
        {
            if (result.Values is null && result.Callable is null) return result.First;
            nested = true;
            return FormulaValue.Error("#CALC!");
        }
    }
}
