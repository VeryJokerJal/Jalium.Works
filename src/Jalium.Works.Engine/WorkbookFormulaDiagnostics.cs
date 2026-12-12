using System.Globalization;

namespace Jalium.Works.Engine;

public enum WorksheetFormulaIssue
{
    MissingEquals, ExpectedOperand, UnexpectedToken, ExpectedParenthesis, ExpectedBrace, ExpectedSheetSeparator,
    ExpectedReference, InvalidReferenceStyle, InvalidTableReference, UnclosedBracket, UnclosedString,
    UnclosedSheetName, InvalidNumber, InvalidSeparator, InvalidSpill, InvalidArrayValue, UnevenArray,
    TooManyArguments, ComplexityLimit
}

/// <summary>Zero-based UTF-16 range in the original input, including '='. A zero length marks an insertion point.</summary>
public sealed record WorksheetFormulaDiagnostic(WorksheetFormulaIssue Code, int Start, int Length)
{
    public string Message => Code switch
    {
        WorksheetFormulaIssue.MissingEquals => "请在公式开头添加等号 =",
        WorksheetFormulaIssue.ExpectedOperand => "这里需要一个值、单元格引用或函数",
        WorksheetFormulaIssue.ExpectedParenthesis => "检查参数分隔符，并用右括号 ) 结束表达式",
        WorksheetFormulaIssue.ExpectedBrace => "请用右花括号 } 结束数组",
        WorksheetFormulaIssue.ExpectedSheetSeparator => "请在工作表名称后添加 !",
        WorksheetFormulaIssue.ExpectedReference => "这里需要一个有效的引用或名称",
        WorksheetFormulaIssue.InvalidReferenceStyle => "请检查 R1C1 引用的行列标记和偏移量",
        WorksheetFormulaIssue.InvalidTableReference => "请检查表格的列名和结构化引用",
        WorksheetFormulaIssue.UnclosedBracket => "请为引用补上右方括号 ]",
        WorksheetFormulaIssue.UnclosedString => "请为文本补上结束双引号",
        WorksheetFormulaIssue.UnclosedSheetName => "请为工作表名称补上结束单引号",
        WorksheetFormulaIssue.InvalidNumber => "请检查小数点或指数的写法",
        WorksheetFormulaIssue.InvalidSeparator => "请使用当前公式语言的参数分隔符",
        WorksheetFormulaIssue.InvalidSpill => "请将溢出符号 # 放在单元格引用后",
        WorksheetFormulaIssue.InvalidArrayValue => "数组常量中只能填写常量",
        WorksheetFormulaIssue.UnevenArray => "数组的每一行都需要相同的列数",
        WorksheetFormulaIssue.TooManyArguments => "函数参数不能超过 255 个",
        WorksheetFormulaIssue.ComplexityLimit => "公式过长或嵌套过深，请拆分计算",
        _ => "请检查此处是否多了符号或缺少运算符"
    };
}

public sealed partial class WorkbookCalculation
{
    private sealed class FormulaSyntaxException(WorksheetFormulaIssue code = WorksheetFormulaIssue.UnexpectedToken,
        int start = 0, int end = 0) : Exception
    {
        internal WorksheetFormulaIssue Code => code;
        internal int Start => start;
        internal int End => end;
    }

    /// <summary>Checks a formula without evaluating it or resolving names. Returns null for syntactically valid input.</summary>
    public static WorksheetFormulaDiagnostic? DiagnoseFormula(string formula,
        WorksheetFormulaLocale locale = WorksheetFormulaLocale.EnUs,
        WorkbookReferenceStyle referenceStyle = WorkbookReferenceStyle.A1, CellAddress address = default)
    {
        ValidateFormulaLocale(formula, locale);
        if (!Enum.IsDefined(referenceStyle)) throw new ArgumentOutOfRangeException(nameof(referenceStyle));
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        if (!formula.StartsWith('=')) return new(WorksheetFormulaIssue.MissingEquals, 0, 0);

        bool german = locale == WorksheetFormulaLocale.DeDe;
        string input = formula;
        WorkbookReferences.FormulaSourceMap? map = null;
        if (referenceStyle == WorkbookReferenceStyle.R1C1)
        {
            map = new();
            if (!WorkbookReferences.TryFromR1C1(formula, address, german, out input, map))
                return map.InvalidReference;
        }
        try
        {
            _ = new FormulaParser(input[1..], german).Parse();
            return null;
        }
        catch (FormulaSyntaxException error)
        {
            int start = error.Start + 1, end = error.End + 1;
            map?.RestoreRange(ref start, ref end);
            // Never select half a surrogate pair, combining sequence or joined emoji.
            if (end > start)
            {
                var elements = StringInfo.ParseCombiningCharacters(formula);
                int left = Array.BinarySearch(elements, start);
                if (left < 0) start = elements[~left - 1];
                int right = Array.BinarySearch(elements, end);
                if (right < 0) end = ~right < elements.Length ? elements[~right] : formula.Length;
            }
            return new(error.Code, start, end - start);
        }
    }
}
