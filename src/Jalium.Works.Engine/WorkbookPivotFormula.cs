namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    /// <summary>Compiles a scalar expression whose operands are supplied by a pivot aggregation.</summary>
    internal static Func<Func<int, FormulaValue>, FormulaValue> CompilePivotFormula(string formula, Func<string, int> resolve)
        => CompilePivotFormula(formula, operand => resolve(operand.Name), itemReferences: false);

    internal readonly record struct PivotFormulaOperand(string Name, string? Member, int Start, int Length);

    internal static Func<Func<int, FormulaValue>, FormulaValue> CompilePivotFormula(string formula,
        Func<PivotFormulaOperand, int> resolve, bool itemReferences)
    {
        if (formula.Length is < 2 or > 8192 || formula[0] != '=' || formula.Any(char.IsControl))
            throw new WorksheetPivotException("请输入以等号开头的透视表公式。");
        try
        {
            var expression = new FormulaParser(formula[1..], pivotOperand: resolve, pivotItems: itemReferences).Parse();
            if (!IsPivotExpression(expression, 0)) throw new FormulaSyntaxException();
            return values => expression.Evaluate(new Evaluation(PivotFormulaContext.Book, PivotFormulaContext.Sheet,
                pivotValue: values));
        }
        catch (FormulaSyntaxException)
        {
            throw new WorksheetPivotException("透视表公式需要使用字段或项目名称、常量、运算符或受支持的标量函数。");
        }
    }

    private static bool IsPivotExpression(Expression expression, int depth) => depth < NestingBudget && expression switch
    {
        Literal or PivotOperand => true,
        Unary unary => IsPivotExpression(unary.Operand, depth + 1),
        Binary binary => IsPivotExpression(binary.Left, depth + 1) && IsPivotExpression(binary.Right, depth + 1),
        Function function => IsPivotFunction(function.Name, function.Arguments.Count) &&
            function.Arguments.All(argument => IsPivotExpression(argument, depth + 1)),
        _ => false
    };

    private static bool IsPivotFunction(string name, int count) => name switch
    {
        "TRUE" or "FALSE" or "NA" => count == 0,
        "ABS" or "INT" or "SQRT" or "NOT" or "ISNUMBER" or "ISERROR" or "ISNA" or "ISERR" or "ISLOGICAL"
            or "ISBLANK" or "ISTEXT" or "ISNONTEXT" or "LEN" or "TRIM" or "LOWER" or "UPPER" or "VALUE" => count == 1,
        "IFERROR" or "ROUND" or "MOD" or "POWER" => count == 2,
        "IF" => count is 2 or 3,
        "SUM" or "AVERAGE" or "MIN" or "MAX" or "PRODUCT" or "COUNT" or "COUNTA" or "AND" or "OR" => count > 0,
        _ => false
    };

    private sealed record PivotOperand(int Index) : Expression
    {
        protected override FormulaValue EvaluateCore(Evaluation context) => context.PivotValue(Index);
    }

    // Accepted expressions are pure and obtain every operand from the supplied aggregation.
    private static class PivotFormulaContext
    {
        internal static readonly WorkbookCalculation Book = new(new WorkbookDocument(Guid.Empty, []));
        internal static readonly Worksheet Sheet = new(Guid.Empty, "", System.Collections.Immutable.ImmutableDictionary<CellAddress, Cell>.Empty);
    }
}
