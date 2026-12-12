using System.Globalization;
using static Jalium.Works.Engine.Biff;

namespace Jalium.Works.Engine;

internal static class BiffFormula
{
    internal const int MaximumWriteTokens = 1800;
    internal readonly record struct Function(ushort Code, string Name, int Minimum, int Maximum)
    {
        internal bool Fixed => Minimum == Maximum;
    }

    // Built-in worksheet functions from MS-XLS Ftab. Macro commands and external add-ins have no entry here.
    private static readonly Function[] Functions =
    [
        new(0, "COUNT", 1, 30), new(1, "IF", 1, 3), new(2, "ISNA", 1, 1), new(3, "ISERROR", 1, 1),
        new(4, "SUM", 1, 30), new(5, "AVERAGE", 1, 30), new(6, "MIN", 1, 30), new(7, "MAX", 1, 30),
        new(8, "ROW", 0, 1), new(9, "COLUMN", 0, 1), new(10, "NA", 0, 0), new(12, "STDEV", 1, 30),
        new(15, "SIN", 1, 1), new(16, "COS", 1, 1), new(17, "TAN", 1, 1), new(18, "ATAN", 1, 1),
        new(19, "PI", 0, 0), new(20, "SQRT", 1, 1), new(21, "EXP", 1, 1), new(22, "LN", 1, 1),
        new(23, "LOG10", 1, 1), new(24, "ABS", 1, 1), new(25, "INT", 1, 1), new(26, "SIGN", 1, 1),
        new(27, "ROUND", 2, 2), new(28, "LOOKUP", 2, 3), new(29, "INDEX", 2, 4), new(30, "REPT", 2, 2),
        new(31, "MID", 3, 3), new(32, "LEN", 1, 1), new(33, "VALUE", 1, 1), new(34, "TRUE", 0, 0),
        new(35, "FALSE", 0, 0), new(36, "AND", 1, 30), new(37, "OR", 1, 30), new(38, "NOT", 1, 1),
        new(39, "MOD", 2, 2), new(48, "TEXT", 2, 2), new(63, "RAND", 0, 0), new(64, "MATCH", 2, 3),
        new(65, "DATE", 3, 3), new(66, "TIME", 3, 3), new(67, "DAY", 1, 1), new(68, "MONTH", 1, 1),
        new(69, "YEAR", 1, 1), new(70, "WEEKDAY", 1, 2), new(71, "HOUR", 1, 1), new(72, "MINUTE", 1, 1),
        new(73, "SECOND", 1, 1), new(74, "NOW", 0, 0), new(75, "AREAS", 1, 1), new(76, "ROWS", 1, 1),
        new(77, "COLUMNS", 1, 1), new(78, "OFFSET", 3, 5), new(82, "SEARCH", 2, 3), new(83, "TRANSPOSE", 1, 1),
        new(86, "TYPE", 1, 1), new(97, "ATAN2", 2, 2), new(98, "ASIN", 1, 1), new(99, "ACOS", 1, 1),
        new(100, "CHOOSE", 2, 30), new(101, "HLOOKUP", 3, 4), new(102, "VLOOKUP", 3, 4),
        new(105, "ISREF", 1, 1), new(109, "LOG", 1, 2), new(111, "CHAR", 1, 1), new(112, "LOWER", 1, 1),
        new(113, "UPPER", 1, 1), new(114, "PROPER", 1, 1), new(115, "LEFT", 1, 2), new(116, "RIGHT", 1, 2),
        new(117, "EXACT", 2, 2), new(118, "TRIM", 1, 1), new(119, "REPLACE", 4, 4), new(120, "SUBSTITUTE", 3, 4),
        new(121, "CODE", 1, 1), new(124, "FIND", 2, 3), new(126, "ISERR", 1, 1), new(127, "ISTEXT", 1, 1),
        new(128, "ISNUMBER", 1, 1), new(129, "ISBLANK", 1, 1), new(130, "T", 1, 1), new(131, "N", 1, 1),
        new(140, "DATEVALUE", 1, 1), new(141, "TIMEVALUE", 1, 1), new(162, "CLEAN", 1, 1),
        new(163, "MDETERM", 1, 1), new(164, "MINVERSE", 1, 1), new(165, "MMULT", 2, 2), new(169, "COUNTA", 1, 30),
        new(183, "PRODUCT", 1, 30), new(184, "FACT", 1, 1), new(190, "ISNONTEXT", 1, 1), new(193, "STDEVP", 1, 30),
        new(194, "VARP", 1, 30), new(197, "TRUNC", 1, 2), new(198, "ISLOGICAL", 1, 1),
        new(205, "FINDB", 2, 3), new(206, "SEARCHB", 2, 3), new(207, "REPLACEB", 4, 4),
        new(208, "LEFTB", 1, 2), new(209, "RIGHTB", 1, 2), new(210, "MIDB", 3, 3), new(211, "LENB", 1, 1),
        new(212, "ROUNDUP", 2, 2),
        new(213, "ROUNDDOWN", 2, 2), new(216, "RANK", 2, 3), new(219, "ADDRESS", 2, 5),
        new(220, "DAYS360", 2, 3), new(221, "TODAY", 0, 0), new(227, "MEDIAN", 1, 30),
        new(228, "SUMPRODUCT", 1, 30), new(229, "SINH", 1, 1), new(230, "COSH", 1, 1), new(231, "TANH", 1, 1),
        new(232, "ASINH", 1, 1), new(233, "ACOSH", 1, 1), new(234, "ATANH", 1, 1), new(252, "FREQUENCY", 2, 2),
        new(261, "ERROR.TYPE", 1, 1), new(269, "AVEDEV", 1, 30), new(276, "COMBIN", 2, 2), new(279, "EVEN", 1, 1),
        new(285, "FLOOR", 2, 2), new(288, "CEILING", 2, 2), new(298, "ODD", 1, 1), new(325, "LARGE", 2, 2),
        new(326, "SMALL", 2, 2), new(328, "PERCENTILE", 2, 2), new(336, "CONCATENATE", 1, 30), new(337, "POWER", 2, 2),
        new(342, "RADIANS", 1, 1), new(343, "DEGREES", 1, 1), new(344, "SUBTOTAL", 2, 30), new(345, "SUMIF", 2, 3),
        new(346, "COUNTIF", 2, 2), new(347, "COUNTBLANK", 1, 1)
    ];

    private static readonly Dictionary<ushort, Function> ByCode = Functions.ToDictionary(item => item.Code);
    private static readonly Dictionary<string, Function> ByName = Functions.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
    internal static bool FindFunction(string name, out Function function) => ByName.TryGetValue(name, out function);

    internal static string? Read(ReadOnlySpan<byte> tokens, CellAddress origin, Func<int, string?> sheets, Func<int, string?> names,
        bool definedName = false, bool xlsb = false)
    {
        if (tokens.Length is 0 or > 8192) return null;
        var stack = new Stack<Fragment>();
        int cursor = 0;
        try
        {
            while (cursor < tokens.Length)
            {
                int code = tokens[cursor++];
                if (code >= 0x20) code = (code & 31) | 0x20;
                switch (code)
                {
                    case >= 3 and <= 0x11:
                        var (op, precedence) = Operator(code);
                        var right = Pop(stack);
                        var left = Pop(stack);
                        Add(stack, left.At(precedence) + op + right.At(precedence + 1), precedence);
                        break;
                    case 0x12: case 0x13: case 0x14:
                        var unary = Pop(stack).At(8);
                        Add(stack, code == 0x14 ? unary + "%" : (code == 0x12 ? "+" : "-") + unary, 8);
                        break;
                    case 0x15: Add(stack, "(" + Pop(stack).Text + ")"); break;
                    case 0x16: Add(stack, ""); break;
                    case 0x17:
                        int count = xlsb ? U16(tokens, cursor) : Byte(tokens, cursor);
                        bool wide = xlsb || (Byte(tokens, cursor + 1) & 1) != 0;
                        cursor += 2;
                        string raw = Unicode(tokens, cursor, count, wide);
                        cursor += count * (wide ? 2 : 1);
                        Add(stack, "\"" + raw.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"");
                        break;
                    case 0x19:
                        int options = Byte(tokens, cursor++);
                        int attribute = U16(tokens, cursor);
                        cursor += 2;
                        if (options == 0x10) Call(stack, "SUM", 1);
                        else if (options == 4) cursor += (attribute + 1) * 2;
                        else if (options is not (1 or 2 or 8 or 0x20 or 0x40 or 0x41)) return null;
                        break;
                    case 0x1c:
                        Add(stack, Error(Byte(tokens, cursor++)) ?? "#VALUE!");
                        break;
                    case 0x1d: Add(stack, Byte(tokens, cursor++) != 0 ? "TRUE" : "FALSE"); break;
                    case 0x1e: Add(stack, U16(tokens, cursor).ToString(CultureInfo.InvariantCulture)); cursor += 2; break;
                    case 0x1f:
                        double value = Double(tokens, cursor);
                        if (!double.IsFinite(value)) return null;
                        Add(stack, value.ToString("R", CultureInfo.InvariantCulture)); cursor += 8;
                        break;
                    case 0x21: case 0x22:
                        int arguments = code == 0x22 ? Byte(tokens, cursor++) : -1;
                        ushort index = U16(tokens, cursor);
                        cursor += 2;
                        if (!ByCode.TryGetValue(index, out var function)) return null;
                        if (arguments < 0)
                        {
                            if (!function.Fixed) return null;
                            arguments = function.Minimum;
                        }
                        if (arguments < function.Minimum || arguments > function.Maximum) return null;
                        Call(stack, function.Name, arguments);
                        break;
                    case 0x23:
                        uint nameIndex = U32(tokens, cursor);
                        cursor += 4;
                        if (nameIndex > int.MaxValue || names((int)nameIndex) is not { } name) return null;
                        Add(stack, name);
                        break;
                    case 0x24: case 0x2c: case 0x3a:
                        string prefix = code == 0x3a ? Sheet(tokens, ref cursor, sheets) : "";
                        int rowSize = xlsb ? 4 : 2;
                        Add(stack, prefix + ReadAddress(tokens, cursor, cursor + rowSize, origin, code == 0x2c, definedName, xlsb));
                        cursor += rowSize + 2;
                        break;
                    case 0x25: case 0x2d: case 0x3b:
                        string sheet = code == 0x3b ? Sheet(tokens, ref cursor, sheets) : "";
                        int areaRowSize = xlsb ? 4 : 2;
                        string from = ReadAddress(tokens, cursor, cursor + areaRowSize * 2, origin, code == 0x2d, definedName, xlsb);
                        string to = ReadAddress(tokens, cursor + areaRowSize, cursor + areaRowSize * 2 + 2, origin, code == 0x2d, definedName, xlsb);
                        cursor += areaRowSize * 2 + 4;
                        Add(stack, sheet + from + ":" + to);
                        break;
                    case 0x26: case 0x27: case 0x28: cursor += 6; break;
                    case 0x29: cursor += 2; break;
                    case 0x2a: case 0x2b: case 0x3c: case 0x3d:
                        int reference = xlsb ? 6 : 4;
                        cursor += (code is 0x2a or 0x3c ? reference : reference * 2) + (code is 0x3c or 0x3d ? 2 : 0);
                        Add(stack, "#REF!");
                        break;
                    default: return null;
                }
                if (cursor > tokens.Length) return null;
            }
            return stack.Count == 1 ? stack.Pop().Text : null;
        }
        catch (InvalidDataException) { return null; }
    }

    private static string Sheet(ReadOnlySpan<byte> tokens, ref int cursor, Func<int, string?> sheets)
    {
        var index = U16(tokens, cursor);
        cursor += 2;
        var name = sheets(index) ?? throw Invalid("公式的工作表引用");
        return name.Length == 0 ? "" : QuoteSheet(name);
    }

    internal static string QuoteSheet(string name) => "'" + name.Replace("'", "''", StringComparison.Ordinal) + "'!";

    private static string ReadAddress(ReadOnlySpan<byte> tokens, int rowOffset, int columnOffset,
        CellAddress origin, bool relative, bool definedName, bool xlsb)
    {
        int column = U16(tokens, columnOffset);
        if (!xlsb) return Address(U16(tokens, rowOffset), column, origin, relative, definedName);
        uint storedRow = U32(tokens, rowOffset);
        if (storedRow >= CellAddress.RowCount) throw Invalid("公式的单元格行");
        bool absoluteRow = (column & 0x8000) == 0, absoluteColumn = (column & 0x4000) == 0;
        column &= CellAddress.ColumnCount - 1;
        int row = (int)storedRow;
        if (relative && !definedName)
        {
            if (!absoluteRow) row = (origin.Row + row) & (CellAddress.RowCount - 1);
            if (!absoluteColumn) column = (origin.Column + column) & (CellAddress.ColumnCount - 1);
        }
        return (absoluteColumn ? "$" : "") + CellAddress.ColumnLabel(column) + (absoluteRow ? "$" : "") +
            (row + 1).ToString(CultureInfo.InvariantCulture);
    }

    private static string Address(int row, int encodedColumn, CellAddress origin, bool relativeEncoding, bool definedName)
    {
        bool absoluteRow = (encodedColumn & 0x8000) == 0, absoluteColumn = (encodedColumn & 0x4000) == 0;
        int column = encodedColumn & 255;
        if (definedName)
        {
            if (!absoluteRow) row = (CellAddress.RowCount + unchecked((short)row)) % CellAddress.RowCount;
            if (!absoluteColumn) column = (CellAddress.ColumnCount + unchecked((sbyte)column)) % CellAddress.ColumnCount;
        }
        else if (relativeEncoding)
        {
            if (!absoluteRow) row = (origin.Row + unchecked((short)row)) & 0xffff;
            if (!absoluteColumn) column = (origin.Column + unchecked((sbyte)column)) & 255;
        }
        return (absoluteColumn ? "$" : "") + CellAddress.ColumnLabel(column) + (absoluteRow ? "$" : "") +
            (row + 1).ToString(CultureInfo.InvariantCulture);
    }

    private static (string Operator, int Rank) Operator(int code) => code switch
    {
        3 => ("+", 4), 4 => ("-", 4), 5 => ("*", 5), 6 => ("/", 5), 7 => ("^", 6), 8 => ("&", 3),
        9 => ("<", 2), 10 => ("<=", 2), 11 => ("=", 2), 12 => (">=", 2), 13 => (">", 2), 14 => ("<>", 2),
        15 => (" ", 9), 16 => (",", 1), _ => (":", 10)
    };

    internal static int BinaryCode(string operation) => operation switch
    {
        "+" => 3, "-" => 4, "*" => 5, "/" => 6, "^" => 7, "&" => 8,
        "<" => 9, "<=" => 10, "=" => 11, ">=" => 12, ">" => 13, "<>" => 14,
        " " => 15, "," => 16, ":" => 17, _ => 0
    };

    private static void Call(Stack<Fragment> stack, string name, int count)
    {
        if (count > stack.Count) throw Invalid("公式参数");
        var arguments = new string[count];
        for (int i = count - 1; i >= 0; i--) arguments[i] = stack.Pop().At(2);
        Add(stack, name + "(" + string.Join(',', arguments) + ")");
    }

    private static Fragment Pop(Stack<Fragment> stack) => stack.TryPop(out var value) ? value : throw Invalid("公式栈");

    private static void Add(Stack<Fragment> stack, string value, int precedence = 11)
    {
        if (value.Length > 8192 || stack.Count >= 256) throw Invalid("公式容量");
        stack.Push(new(value, precedence));
    }

    private readonly record struct Fragment(string Text, int Precedence)
    {
        internal string At(int precedence) => Precedence < precedence ? "(" + Text + ")" : Text;
    }
}
