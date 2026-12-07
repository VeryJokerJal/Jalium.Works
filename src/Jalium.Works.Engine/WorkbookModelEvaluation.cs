namespace Jalium.Works.Engine;

internal sealed partial class WorkbookModelEvaluation(WorkbookModelRuntime runtime, WorkbookModelFormulas formulas,
    WorkbookModelFilterState filters)
{
    private readonly Dictionary<Guid, WorkbookModelValue> _measures = [];
    private int _measureDepth;

    internal WorkbookModelValue Measure(Guid id, WorkbookModelRow? row = null)
    {
        if (row is { } current)
        {
            return InContext([], current).Measure(id);
        }
        if (_measures.TryGetValue(id, out var existing)) return existing;
        if (++_measureDepth > 128) throw new InvalidOperationException("度量嵌套过深。");
        try
        {
            var value = Evaluate(formulas.Measures[id], null);
            _measures.Add(id, value);
            return value;
        }
        finally { _measureDepth--; }
    }

    internal WorkbookModelValue Evaluate(ModelExpression expression, WorkbookModelRow? row) => expression switch
    {
        ModelConstant constant => constant.Value,
        ModelColumnReference column when row is { } current => runtime.Read(column.Field, current.Find(column.Field)),
        ModelRelatedReference related when row is { } current => runtime.ReadRelated(related.Field, related.Path, current.Find(related.Path[0].Foreign)),
        ModelMeasureReference measure => Measure(measure.Measure, row),
        ModelUnary unary => EvaluateUnary(unary, row),
        ModelBinary binary => EvaluateBinary(binary, row),
        ModelFunction function => EvaluateFunction(function, row),
        ModelScalarCalculation calculation => InContext(calculation.Filters, row).Evaluate(calculation.Result, null),
        _ => throw new InvalidOperationException("表达式需要行或筛选上下文。")
    };

    private WorkbookModelValue EvaluateUnary(ModelUnary unary, WorkbookModelRow? row)
    {
        var value = Evaluate(unary.Operand, row);
        if (unary.Operator == ModelToken.Not) return WorkbookModelValue.FromBoolean(!Truth(value));
        if (value.IsBlank) return default;
        RequireNumber(value);
        if (unary.Operator == ModelToken.Plus) return value;
        return value.Type == WorkbookModelType.DecimalNumber
            ? WorkbookModelValue.FromNumber(-value.GetNumber())
            : Exact(-value.GetExactNumber(), value.Type == WorkbookModelType.Currency);
    }

    private WorkbookModelValue EvaluateBinary(ModelBinary binary, WorkbookModelRow? row)
    {
        var left = Evaluate(binary.Left, row);
        if (binary.Operator == ModelToken.And && !Truth(left)) return WorkbookModelValue.FromBoolean(false);
        if (binary.Operator == ModelToken.Or && Truth(left)) return WorkbookModelValue.FromBoolean(true);
        var right = Evaluate(binary.Right, row);
        return binary.Operator switch
        {
            ModelToken.And or ModelToken.Or => WorkbookModelValue.FromBoolean(Truth(right)),
            ModelToken.Concat => WorkbookModelValue.FromText(left.ToString() + right.ToString()),
            ModelToken.Equal => WorkbookModelValue.FromBoolean(Compare(left, right, strict: false) == 0),
            ModelToken.StrictEqual => WorkbookModelValue.FromBoolean(Compare(left, right, strict: true) == 0),
            ModelToken.NotEqual => WorkbookModelValue.FromBoolean(Compare(left, right, strict: false) != 0),
            ModelToken.Less => WorkbookModelValue.FromBoolean(Compare(left, right, strict: false) < 0),
            ModelToken.LessEqual => WorkbookModelValue.FromBoolean(Compare(left, right, strict: false) <= 0),
            ModelToken.Greater => WorkbookModelValue.FromBoolean(Compare(left, right, strict: false) > 0),
            ModelToken.GreaterEqual => WorkbookModelValue.FromBoolean(Compare(left, right, strict: false) >= 0),
            _ => Arithmetic(binary.Operator, left, right)
        };
    }

    private WorkbookModelValue EvaluateFunction(ModelFunction function, WorkbookModelRow? row)
    {
        WorkbookModelValue Arg(int index) => Evaluate(function.Arguments[index], row);
        switch (function.Kind)
        {
            case ModelFunctionKind.Blank: return default;
            case ModelFunctionKind.True: return WorkbookModelValue.FromBoolean(true);
            case ModelFunctionKind.False: return WorkbookModelValue.FromBoolean(false);
            case ModelFunctionKind.CountRows:
                return Count(EvaluateTable((ModelTableExpression)function.Arguments[0], row).Count());
            case ModelFunctionKind.SumX or ModelFunctionKind.AverageX:
                var input = (ModelTableExpression)function.Arguments[0];
                return AggregateNumbers(EvaluateTable(input, row).Select(index =>
                    Evaluate(function.Arguments[1], new(input.Source, index, row))), function.Kind == ModelFunctionKind.AverageX);
            case ModelFunctionKind.HasOneValue or ModelFunctionKind.SelectedValue:
                var values = (ModelTableExpression)function.Arguments[0];
                var members = EvaluateTable(values, row).Take(2).ToArray();
                if (function.Kind == ModelFunctionKind.HasOneValue) return WorkbookModelValue.FromBoolean(members.Length == 1);
                return members.Length == 1 ? runtime.Read(values.Source.Columns[0], members[0]) :
                    function.Arguments.Length == 2 ? Arg(1) : default;
            case ModelFunctionKind.IsFiltered or ModelFunctionKind.IsCrossFiltered:
                var scope = ((ModelTableExpression)function.Arguments[0]).Source;
                return WorkbookModelValue.FromBoolean(function.Kind == ModelFunctionKind.IsFiltered
                    ? filters.IsFiltered(scope) : filters.IsCrossFiltered(scope.Table));
            case ModelFunctionKind.Sum or ModelFunctionKind.Average or ModelFunctionKind.Min or ModelFunctionKind.Max or
                ModelFunctionKind.Count or ModelFunctionKind.CountA or ModelFunctionKind.DistinctCount:
                return AggregateColumn(function.Kind, ((ModelColumnReference)function.Arguments[0]).Field);
            case ModelFunctionKind.Divide:
                var numerator = Arg(0);
                var denominator = Arg(1);
                if (denominator.IsBlank || Number(denominator) == 0)
                    return function.Arguments.Length == 3 ? Arg(2) : default;
                return Arithmetic(ModelToken.Divide, numerator, denominator);
            case ModelFunctionKind.If:
                return Truth(Arg(0)) ? Arg(1) : function.Arguments.Length == 3 ? Arg(2) : default;
            case ModelFunctionKind.Coalesce:
                foreach (var argument in function.Arguments)
                    if (Evaluate(argument, row) is { IsBlank: false } present) return present;
                return default;
            case ModelFunctionKind.Date:
                return WorkbookModelValue.FromDateTime(new DateTime(Int(Arg(0)), 1, 1)
                    .AddMonths(checked(Int(Arg(1)) - 1)).AddDays(Int(Arg(2)) - 1d));
            case ModelFunctionKind.Year or ModelFunctionKind.Month or ModelFunctionKind.Day:
                var date = Arg(0);
                if (date.IsBlank) return default;
                var time = date.GetDateTime();
                return WorkbookModelValue.FromInteger(function.Kind switch
                {
                    ModelFunctionKind.Year => time.Year, ModelFunctionKind.Month => time.Month, _ => time.Day
                });
            case ModelFunctionKind.Abs:
                var value = Arg(0);
                if (value.IsBlank) return default;
                RequireNumber(value);
                return value.Type == WorkbookModelType.DecimalNumber
                    ? WorkbookModelValue.FromNumber(Math.Abs(value.GetNumber()))
                    : Exact(Math.Abs(value.GetExactNumber()), value.Type == WorkbookModelType.Currency);
            case ModelFunctionKind.Round:
                return Round(Arg(0), Int(Arg(1)));
            case ModelFunctionKind.Len:
                return WorkbookModelValue.FromInteger(Arg(0).ToString().Length);
            case ModelFunctionKind.Upper:
                return WorkbookModelValue.FromText(Arg(0).ToString().ToUpperInvariant());
            case ModelFunctionKind.Lower:
                return WorkbookModelValue.FromText(Arg(0).ToString().ToLowerInvariant());
            case ModelFunctionKind.IsBlank:
                return WorkbookModelValue.FromBoolean(Arg(0).IsBlank);
            default: throw new InvalidOperationException("无法求值当前模型函数。");
        }
    }

    private WorkbookModelValue AggregateColumn(ModelFunctionKind kind, WorkbookModelField field)
    {
        var values = filters.Rows(field.TableId).Select(row => runtime.Read(field, row));
        return kind switch
        {
            ModelFunctionKind.Sum or ModelFunctionKind.Average => AggregateNumbers(values, kind == ModelFunctionKind.Average),
            ModelFunctionKind.Count => Count(values.Count(value => !value.IsBlank && value.Type != WorkbookModelType.Boolean)),
            ModelFunctionKind.CountA => Count(values.Count(value => !value.IsBlank)),
            ModelFunctionKind.DistinctCount => Count(values.ToHashSet(WorkbookModelValueComparer.Instance).Count),
            _ => Extremum(values, kind == ModelFunctionKind.Min)
        };
    }

    private static WorkbookModelValue Count(int count) => count == 0 ? default : WorkbookModelValue.FromInteger(count);

    private static WorkbookModelValue Extremum(IEnumerable<WorkbookModelValue> values, bool minimum)
    {
        WorkbookModelValue result = default;
        foreach (var value in values)
        {
            if (value.IsBlank) continue;
            if (result.IsBlank || (minimum ? Compare(value, result, false) < 0 : Compare(value, result, false) > 0))
                result = value;
        }
        return result;
    }

    private static WorkbookModelValue AggregateNumbers(IEnumerable<WorkbookModelValue> values, bool average)
    {
        int count = 0;
        decimal exact = 0;
        double floating = 0, compensation = 0;
        bool floatingPoint = false, currency = false;
        foreach (var value in values)
        {
            if (!value.IsNumeric) continue;
            count++;
            if (value.Type == WorkbookModelType.DecimalNumber)
            {
                if (!floatingPoint) floating = (double)exact;
                floatingPoint = true;
            }
            if (floatingPoint)
            {
                double increment = value.GetNumber() - compensation;
                double next = floating + increment;
                compensation = (next - floating) - increment;
                floating = next;
            }
            else
            {
                currency |= value.Type == WorkbookModelType.Currency;
                exact += value.GetExactNumber();
            }
        }
        if (count == 0) return default;
        if (average) return WorkbookModelValue.FromNumber((floatingPoint ? floating : (double)exact) / count);
        return floatingPoint ? WorkbookModelValue.FromNumber(floating) : Exact(exact, currency);
    }

    private static WorkbookModelValue Arithmetic(ModelToken operation, WorkbookModelValue left, WorkbookModelValue right)
    {
        if (left.IsBlank && right.IsBlank || (operation is ModelToken.Multiply or ModelToken.Divide or ModelToken.Power) &&
            (left.IsBlank || right.IsBlank)) return default;
        if (operation is ModelToken.Divide or ModelToken.Power ||
            left.Type == WorkbookModelType.DecimalNumber || right.Type == WorkbookModelType.DecimalNumber)
        {
            double lhs = Number(left), rhs = Number(right);
            if (operation == ModelToken.Divide && rhs == 0) throw new DivideByZeroException("模型表达式除数为零。");
            return WorkbookModelValue.FromNumber(operation switch
            {
                ModelToken.Plus => lhs + rhs, ModelToken.Minus => lhs - rhs,
                ModelToken.Multiply => lhs * rhs, ModelToken.Divide => lhs / rhs,
                ModelToken.Power => Math.Pow(lhs, rhs),
                _ => throw new InvalidOperationException("模型运算符无效。")
            });
        }
        decimal first = left.IsBlank ? 0 : left.GetExactNumber(), second = right.IsBlank ? 0 : right.GetExactNumber();
        return Exact(operation switch
        {
            ModelToken.Plus => first + second, ModelToken.Minus => first - second,
            ModelToken.Multiply => first * second,
            _ => throw new InvalidOperationException("模型运算符无效。")
        }, left.Type == WorkbookModelType.Currency || right.Type == WorkbookModelType.Currency);
    }

    private static WorkbookModelValue Round(WorkbookModelValue value, int digits)
    {
        if (value.IsBlank) return default;
        if (digits is < -308 or > 308) throw new ArgumentOutOfRangeException(nameof(digits), "模型舍入位数无效。");
        double number = Number(value);
        if (digits >= 0)
            return digits > 15 ? value : WorkbookModelValue.FromNumber(Math.Round(number, digits, MidpointRounding.AwayFromZero));
        double factor = Math.Pow(10, -digits);
        return WorkbookModelValue.FromNumber(Math.Round(number / factor, MidpointRounding.AwayFromZero) * factor);
    }

    private static WorkbookModelValue Exact(decimal value, bool currency)
    {
        if (currency && value >= long.MinValue / 10_000m && value <= long.MaxValue / 10_000m)
            return WorkbookModelValue.FromCurrency(value);
        if (value is >= long.MinValue and <= long.MaxValue && decimal.Truncate(value) == value)
            return WorkbookModelValue.FromInteger((long)value);
        return WorkbookModelValue.FromNumber((double)value);
    }

    private static bool Truth(WorkbookModelValue value) =>
        value.Type == WorkbookModelType.Boolean ? value.GetBoolean() : !value.IsBlank && Number(value) != 0;

    private static void RequireNumber(WorkbookModelValue value)
    {
        if (!value.IsNumeric) throw new InvalidOperationException("当前模型表达式需要数值。");
    }

    private static double Number(WorkbookModelValue value)
    {
        if (value.IsBlank) return 0;
        RequireNumber(value);
        return value.GetNumber();
    }

    private static int Int(WorkbookModelValue value) => checked((int)Number(value));

    private static int Compare(WorkbookModelValue left, WorkbookModelValue right, bool strict)
    {
        if (left.IsBlank && right.IsBlank) return 0;
        if (!strict)
        {
            if (left.IsBlank) left = EmptyOf(right.Type);
            if (right.IsBlank) right = EmptyOf(left.Type);
        }
        if (left.IsNumeric && right.IsNumeric && left.Type != WorkbookModelType.DecimalNumber &&
            right.Type != WorkbookModelType.DecimalNumber) return left.GetExactNumber().CompareTo(right.GetExactNumber());
        if (left.IsNumeric && right.IsNumeric) return left.GetNumber().CompareTo(right.GetNumber());
        if (left.Type != right.Type) return left.Type.CompareTo(right.Type);
        return left.Type == WorkbookModelType.Text
            ? StringComparer.OrdinalIgnoreCase.Compare(left.Text, right.Text)
            : left.Bits.CompareTo(right.Bits);
    }

    private static WorkbookModelValue EmptyOf(WorkbookModelType type) => type == WorkbookModelType.Text
        ? WorkbookModelValue.FromText("") : WorkbookModelValue.FromStorage(type, 0);
}