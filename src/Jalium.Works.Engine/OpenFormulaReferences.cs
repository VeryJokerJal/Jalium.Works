using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    // Mark the actual reference operators before the export scanner discards whitespace.
    // Offsets include the leading '=' and target the comma or the first token after a space.
    internal static HashSet<int>? ReferenceOperatorPositions(string formula)
    {
        var positions = new HashSet<int>();
        try { _ = new FormulaParser(formula[1..], definedName: true, referenceOperators: positions).Parse(); }
        catch (FormulaSyntaxException) { return null; }
        return positions;
    }

    internal static string? NormalizeOpenReferences(string formula)
    {
        var operators = new HashSet<int>();
        var unions = new List<ReferenceUnion>();
        try { _ = new FormulaParser(formula[1..], referenceOperators: operators, openUnions: unions).Parse(); }
        catch (FormulaSyntaxException) { return null; }
        if (unions.Count == 0) return formula;

        // In a function argument an ungrouped comma would change the number of arguments.
        var groups = unions.Where(union => union.Start == union.Parts[0].Start).ToArray();
        if (formula.Length + groups.Length * 2 > WorkbookNames.MaximumFormulaLength) return null;
        var starts = groups.Select(group => group.Start + 1).ToHashSet();
        var ends = groups.Select(group => group.End).ToHashSet();
        var result = new StringBuilder(formula.Length + groups.Length * 2);
        for (int i = 0; i < formula.Length; i++)
        {
            if (starts.Contains(i)) result.Append('(');
            result.Append(formula[i] == '~' && operators.Contains(i) ? ',' : formula[i]);
            if (ends.Contains(i)) result.Append(')');
        }
        return result.ToString();
    }
}

public static partial class WorkbookReferences
{
    private const string MicrosoftFunction = "COM.MICROSOFT.";
    private static readonly HashSet<string> OpenFormulaFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ABS", "ACOS", "AND", "AREAS", "ASIN", "ATAN", "ATAN2", "AVERAGE", "AVERAGEIF", "AVERAGEIFS", "CHAR", "CHOOSE",
        "CLEAN", "CODE", "COLUMN", "COLUMNS", "CONCATENATE", "COS", "COUNT", "COUNTA", "COUNTBLANK", "COUNTIF",
        "COUNTIFS", "DATE", "DATEDIF", "DATEVALUE", "DAY", "DAYS", "DAYS360", "EDATE", "EOMONTH", "ERROR.TYPE", "EXACT", "EXP", "FALSE",
        "FIND", "HLOOKUP", "HOUR", "IF", "IFERROR", "IFNA", "INDEX", "INT", "ISBLANK", "ISERR", "ISERROR",
        "ISEVEN", "ISLOGICAL", "ISNA", "ISNONTEXT", "ISNUMBER", "ISODD", "ISTEXT", "LARGE", "LEFT", "LEN", "LN",
        "LOG", "LOG10", "LOWER", "MATCH", "MAX", "MEDIAN", "MID", "MIN", "MINUTE", "MOD", "MONTH", "N", "NA",
        "NETWORKDAYS", "NOT", "NOW", "NUMBERVALUE", "OR", "PI", "PMT", "POWER", "PRODUCT", "PROPER", "RAND", "RANDBETWEEN",
        "RANK", "REPLACE", "REPT", "RIGHT", "ROUND", "ROUNDDOWN", "ROUNDUP", "ROW", "ROWS", "SEARCH", "SECOND",
        "SIGN", "SIN", "SMALL", "SQRT", "STDEV", "STDEVP", "SUBSTITUTE", "SUBTOTAL", "SUM", "SUMIF", "SUMIFS",
        "SUMPRODUCT", "T", "TAN", "TEXT", "TIME", "TIMEVALUE", "TODAY", "TRANSPOSE", "TRIM", "TRUE", "TRUNC",
        "UNICHAR", "UNICODE", "UPPER", "VALUE", "VAR", "VARP", "VLOOKUP", "WEEKDAY", "WEEKNUM", "WORKDAY", "YEAR", "YEARFRAC"
    };
    private static readonly HashSet<string> ExcelFormulaFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "CEILING.MATH", "CEILING.PRECISE", "FLOOR.MATH", "FLOOR.PRECISE", "IFS", "MAXIFS", "MINIFS", "SWITCH",
        "NETWORKDAYS.INTL", "TEXTJOIN", "WORKDAY.INTL", "XLOOKUP", "XMATCH"
    };

    internal static string? FromOpenFormula(string formula, Func<string, string?> sheetName)
    {
        if (!formula.StartsWith('=') || formula.Length is < 2 or > WorkbookNames.MaximumFormulaLength * 2) return null;
        var tokens = Scan(formula);
        var result = new StringBuilder(formula.Length);
        int arrays = 0;
        bool referenceOperators = false;
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            string next = index + 1 < tokens.Count ? tokens[index + 1].Text : "";
            if (token.Kind == ReferenceTokenKind.Bracket)
            {
                string? reference = ReadOpenRange(token.Text[1..^1], sheetName);
                if (reference is null) return null;
                result.Append(reference);
            }
            else if (token.Text == "$$" && index + 1 < tokens.Count && tokens[index + 1].Kind == ReferenceTokenKind.Sheet)
            {
                string name = DecodeSheet(tokens[++index]);
                if (!WorkbookNames.ValidName(name)) return null;
                result.Append(name);
            }
            else if (token.Kind == ReferenceTokenKind.Word && token.Text.StartsWith("$$", StringComparison.Ordinal))
            {
                if (!WorkbookNames.ValidName(token.Text[2..])) return null;
                result.Append(token.Text.AsSpan(2));
            }
            else if (token.Kind == ReferenceTokenKind.Word && next == "(")
            {
                string name = token.Text.StartsWith(MicrosoftFunction, StringComparison.OrdinalIgnoreCase)
                    ? token.Text[MicrosoftFunction.Length..] : token.Text;
                if (!OpenFormulaFunctions.Contains(name) && !ExcelFormulaFunctions.Contains(name)) return null;
                result.Append(name);
            }
            else if (token.Text is "!" or "~" && arrays == 0)
            {
                referenceOperators = true;
                result.Append(token.Text == "!" ? " " : "~");
            }
            else if (token.Text == ";") result.Append(',');
            else if (token.Text == "|" && arrays != 0) result.Append(';');
            else if (token.Text is "{" or "}")
            {
                arrays += token.Text == "{" ? 1 : -1;
                if (arrays is < 0 or > 1) return null;
                result.Append(token.Text);
            }
            else if (token.Kind == ReferenceTokenKind.Sheet || token.Text is "~" or "!" or "@" or "|" or "[" or "]"
                or "," or "#")
                return null;
            else result.Append(token.Text);
            if (result.Length > WorkbookNames.MaximumFormulaLength) return null;
        }
        if (arrays != 0) return null;
        return referenceOperators ? WorkbookCalculation.NormalizeOpenReferences(result.ToString()) : result.ToString();
    }

    internal static string? ToOpenFormula(string formula)
    {
        if (!formula.StartsWith('=') || formula.Length is < 2 or > WorkbookNames.MaximumFormulaLength) return null;
        HashSet<int>? operators = null;
        if (formula.Contains(' ') || formula.Contains(','))
        {
            operators = WorkbookCalculation.ReferenceOperatorPositions(formula);
            if (operators is null) return null;
        }
        var tokens = Scan(formula);
        var result = new StringBuilder(formula.Length);
        int arrays = 0, parens = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            string next = index + 1 < tokens.Count ? tokens[index + 1].Text : "";
            if (operators?.Contains(token.Start) == true)
            {
                if (token.Text == ",")
                {
                    result.Append('~');
                    continue;
                }
                result.Append('!');
            }
            if (TryWriteOpenRange(tokens, index, out int end, out string? range))
            {
                result.Append('[').Append(range).Append(']');
                index = end;
            }
            else if (token.Kind == ReferenceTokenKind.Word && next == "(")
            {
                string name = token.Text.StartsWith("_xlfn.", StringComparison.OrdinalIgnoreCase) ? token.Text[6..] : token.Text;
                if (ExcelFormulaFunctions.Contains(name)) result.Append(MicrosoftFunction);
                else if (!OpenFormulaFunctions.Contains(name)) return null;
                result.Append(name);
            }
            else if (token.Text == "," && (parens > 0 || arrays > 0)) result.Append(';');
            else if (token.Text == ";" && arrays != 0) result.Append('|');
            else if (token.Text is "{" or "}" or "(" or ")")
            {
                if (token.Text is "{" or "}") arrays += token.Text == "{" ? 1 : -1;
                else parens += token.Text == "(" ? 1 : -1;
                if (arrays is < 0 or > 1 || parens < 0) return null;
                result.Append(token.Text);
            }
            else if (token.Kind is ReferenceTokenKind.Bracket or ReferenceTokenKind.Sheet || next == "!" ||
                token.Text is "!" or "@" or "[" or "]" or ":" or "|" or "~" or "#" or "," or ";")
                return null;
            else if (token.Kind == ReferenceTokenKind.Word && bool.TryParse(token.Text, out bool logical))
                result.Append(logical ? "TRUE()" : "FALSE()");
            else if (token.Kind == ReferenceTokenKind.Word && WorkbookNames.ValidName(token.Text))
                result.Append("$$").Append(token.Text);
            else if (token.Kind == ReferenceTokenKind.Word) return null;
            else result.Append(token.Text);
        }
        return arrays == 0 && parens == 0 ? result.ToString() : null;
    }

    internal static string? ReadOpenRange(string? text, Func<string, string?> sheetName, string? defaultSheet = null)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > WorkbookNames.MaximumFormulaLength) return null;
        int separator = Unquoted(text, ':');
        var first = OpenEndpoint(separator < 0 ? text : text[..separator], sheetName);
        if (first is not { } start) return null;
        string? owner = start.Sheet ?? defaultSheet;
        string prefix = owner is null ? "" : QuoteWorksheet(owner) + "!";
        if (separator < 0) return prefix + start.Address;
        var last = OpenEndpoint(text[(separator + 1)..], sheetName);
        return last is { } finish && (finish.Sheet is null ||
            string.Equals(owner, finish.Sheet, StringComparison.OrdinalIgnoreCase))
            ? prefix + start.Address + ":" + finish.Address : null;
    }

    internal static bool TryReadOpenPrintRanges(string text, Func<string, string?> sheetName, string sheet,
        out ImmutableArray<CellRange> areas)
    {
        areas = [];
        string prefix = QuoteWorksheet(sheet) + "!";
        var references = new List<string>();
        bool quoted = false;
        int start = 0;
        for (int end = 0; end <= text.Length; end++)
        {
            if (end < text.Length)
            {
                if (text[end] == '\'') quoted = !quoted;
                if (quoted || !char.IsWhiteSpace(text[end])) continue;
            }
            if (quoted) return false;
            if (end > start)
            {
                string? reference = ReadOpenRange(text[start..end], sheetName, sheet);
                if (reference is null || !reference.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
                references.Add(reference[prefix.Length..]);
            }
            start = end + 1;
        }
        return references.Count != 0 && WorksheetPrintSettings.TryParseAreas(references, out areas);
    }

    internal static string? WriteOpenRange(string? formula, string? defaultSheet = null, bool absoluteSheet = true)
    {
        if (formula is null || !formula.StartsWith('=') || formula.Length > WorkbookNames.MaximumFormulaLength) return null;
        var tokens = Scan(formula);
        if (tokens.Count < 2 || !TryWriteOpenRange(tokens, 1, out int end, out string? result, defaultSheet, absoluteSheet) ||
            end != tokens.Count - 1)
            return null;
        return result;
    }

    private static bool TryWriteOpenRange(List<ReferenceToken> tokens, int index, out int end, out string? range,
        string? defaultSheet = null, bool absoluteSheet = true)
    {
        end = index;
        range = null;
        bool qualified = index + 1 < tokens.Count && tokens[index + 1].Text == "!" &&
            tokens[index].Kind is ReferenceTokenKind.Word or ReferenceTokenKind.Sheet;
        int axis = qualified ? index + 2 : index;
        if (TryWholeAxisRange(tokens, axis, out var from, out var to))
        {
            string? sheet = qualified ? DecodeSheet(tokens[index]) : defaultSheet;
            string prefix = sheet is null ? "" : (absoluteSheet ? "$" : "") + QuoteWorksheet(sheet);
            range = from.Kind == StructureAddressKind.Column
                ? FormattableString.Invariant($"{prefix}.{from.Token.Text}$1:.{to.Token.Text}${CellAddress.RowCount}")
                : $"{prefix}.$A{from.Token.Text}:.${CellAddress.ColumnLabel(CellAddress.ColumnCount - 1)}{to.Token.Text}";
            end = axis + 2;
            return true;
        }
        var first = ExcelEndpoint(tokens, index);
        if (first is not { } start) return false;
        end = start.End;
        string? owner = start.Sheet ?? defaultSheet;
        range = (owner is null ? "" : (absoluteSheet ? "$" : "") + QuoteWorksheet(owner)) + "." + start.Address;
        if (end + 1 >= tokens.Count || tokens[end + 1].Text != ":") return true;
        var last = ExcelEndpoint(tokens, end + 2);
        if (last is not { } finish || finish.Sheet is not null && !string.Equals(owner, finish.Sheet, StringComparison.OrdinalIgnoreCase))
            return false;
        end = finish.End;
        range += ":." + finish.Address;
        return true;
    }

    private static (string? Sheet, string Address, int End)? ExcelEndpoint(List<ReferenceToken> tokens, int index)
    {
        if (index >= tokens.Count) return null;
        string? owner = null;
        if (index + 2 < tokens.Count && tokens[index + 1].Text == "!" &&
            tokens[index].Kind is ReferenceTokenKind.Word or ReferenceTokenKind.Sheet)
        {
            owner = DecodeSheet(tokens[index]);
            index += 2;
        }
        if (index + 1 < tokens.Count && tokens[index + 1].Text == "!" ||
            StartsFunctionCall(tokens, index) || !CellAddress.TryParse(tokens[index].Text, out _))
            return null;
        return (owner, tokens[index].Text, index);
    }

    private static (string? Sheet, string Address)? OpenEndpoint(string text, Func<string, string?> sheetName)
    {
        text = text.Trim();
        int dot = Unquoted(text, '.');
        string address = dot < 0 ? text : text[(dot + 1)..];
        if (!CellAddress.TryParse(address, out _)) return null;
        if (dot <= 0) return (null, address);
        string raw = text[..dot];
        if (raw.StartsWith('$')) raw = raw[1..];
        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
            raw = raw[1..^1].Replace("''", "'", StringComparison.Ordinal);
        if (raw.Length == 0 || sheetName(raw) is not { } name) return null;
        return (name, address);
    }

    private static int Unquoted(string text, char sought)
    {
        bool quoted = false;
        for (int index = 0; index < text.Length; index++)
        {
            if (text[index] == '\'') quoted = !quoted;
            else if (!quoted && text[index] == sought) return index;
        }
        return -1;
    }

    private static string QuoteWorksheet(string name) => "'" + name.Replace("'", "''", StringComparison.Ordinal) + "'";
}
