using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

internal sealed record TextTableFormulaCode(string Formula, string? NumberPicture, TextTableFormulaCode.Expression Root)
{
    private const int MaximumPictureLength = 128;
    private static readonly HashSet<string> Functions = new(StringComparer.Ordinal)
    {
        "ABS", "AND", "AVERAGE", "COUNT", "DEFINED", "FALSE", "IF", "INT", "MAX", "MIN", "MOD",
        "NOT", "OR", "PRODUCT", "ROUND", "SIGN", "SUM", "TRUE"
    };

    internal static bool IsFormula(TextFieldDefinition field) => field.Code.AsSpan().TrimStart().StartsWith("=", StringComparison.Ordinal);
    internal static bool IsFunction(string name) => Functions.Contains(name);

    internal static TextTableFormulaCode? Parse(TextFieldDefinition field, CultureInfo culture)
    {
        if (!IsFormula(field) || !field.Arguments.IsEmpty || field.Code.Length > TextFields.MaximumCodeLength) return null;
        string code = field.Code;
        int switchAt = FindSwitch(code);
        string formula = (switchAt < 0 ? code : code[..switchAt]).Trim();
        if (formula.Length <= 1 || !TryReadPicture(switchAt < 0 ? "" : code[switchAt..], out string? picture)) return null;
        string expression = formula[1..];
        bool hasSemicolons = expression.Contains(';');
        char separator = hasSemicolons ? ';' : ',';
        char decimalPoint = hasSemicolons && culture.NumberFormat.NumberDecimalSeparator == "," ? ',' : '.';
        if (TryParseExpression(expression, separator, decimalPoint) is { } root) return new(formula, picture, root);
        if (!hasSemicolons && culture.NumberFormat.NumberDecimalSeparator == "," &&
            TryParseExpression(expression, ';', ',') is { } localized)
            return new(formula, picture, localized);
        return null;
    }

    internal static TextFieldDefinition Create(string formula, string? picture, CultureInfo culture, bool locked = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(formula);
        string expression = formula.Trim();
        if (expression[0] != '=') expression = "=" + expression;
        if (expression.Any(char.IsControl) || FindSwitch(expression) >= 0)
            throw new ArgumentException("请在公式框中输入算式，在数字格式框中选择格式。", nameof(formula));
        string? format = string.IsNullOrWhiteSpace(picture) ? null : picture.Trim();
        if (!IsPicture(format))
            throw new ArgumentException("数字格式应为有效的 Word 数字格式，例如 #,##0.00。", nameof(picture));
        var definition = new TextFieldDefinition(" " + expression + (format is null ? " " : " \\# \"" + format + "\" "),
            Locked: locked, Dirty: true, HasResult: false);
        if (Parse(definition, culture) is null) throw new ArgumentException("无法识别这个表格公式。", nameof(formula));
        return definition;
    }

    private static int FindSwitch(string code)
    {
        char quote = '\0';
        for (int index = 0; index < code.Length; index++)
        {
            char current = code[index];
            if (quote != '\0')
            {
                if (current == quote) quote = '\0';
            }
            else if (current is '\'' or '"') quote = current;
            else if (current == '\\') return index;
        }
        return -1;
    }

    private static bool TryReadPicture(string switches, out string? picture)
    {
        picture = null;
        if (switches.Length == 0) return true;
        var tokens = TextReferenceFields.Words(new(" = " + switches));
        if (tokens is null || tokens.Count is not (1 or 3)) return false;
        if (tokens.Count == 3)
        {
            if (tokens[1] != @"\#") return false;
            picture = tokens[2];
        }
        return IsPicture(picture);
    }

    private static bool IsPicture(string? picture)
    {
        if (picture is null) return true;
        if (picture.Length is 0 or > MaximumPictureLength) return false;
        bool quoted = false, hasDigit = false;
        int sections = 1;
        foreach (char character in picture)
        {
            if (char.IsControl(character) || character is '"' or '\\') return false;
            if (character == '\'') quoted = !quoted;
            else if (!quoted)
            {
                if (character is '0' or '#') hasDigit = true;
                else if (character == ';') sections++;
                else if (!(character is '.' or ',' or '%' or ' ' or '(' or ')' or '-' or '+' ||
                    char.GetUnicodeCategory(character) == UnicodeCategory.CurrencySymbol)) return false;
            }
        }
        return !quoted && hasDigit && sections <= 3;
    }

    internal string Format(double value, CultureInfo culture)
    {
        if (NumberPicture is not { } picture) return value.ToString("G15", culture);

        // Word treats a percent sign in a picture as a literal. A percentage is scaled only when read from a cell.
        var format = new StringBuilder(picture.Length);
        bool quoted = false;
        foreach (char character in picture)
        {
            if (character == '\'') quoted = !quoted;
            if (character == '%' && !quoted) format.Append('\\');
            format.Append(character);
        }
        return value.ToString(format.ToString(), culture);
    }

    private static Expression? TryParseExpression(string source, char separator, char decimalPoint)
    {
        try { return new Parser(source, separator, decimalPoint).Parse(); }
        catch (SyntaxError) { return null; }
    }

    internal abstract record Expression;
    internal sealed record Number(double Value) : Expression;
    internal sealed record Reference(string First, string? Last = null, string? Qualifier = null) : Expression;
    internal sealed record Unary(string Operator, Expression Operand) : Expression;
    internal sealed record Binary(string Operator, Expression Left, Expression Right) : Expression;
    internal sealed record Call(string Name, Expression[] Arguments) : Expression;
    private sealed class SyntaxError : Exception;

    private enum TokenKind { End, Number, Name, Symbol }
    private readonly record struct Token(TokenKind Kind, string Value);

    private sealed class Parser
    {
        private readonly string _source;
        private readonly char _separator, _decimalPoint;
        private Token _current;
        private int _position, _tokens;

        internal Parser(string source, char separator, char decimalPoint)
        {
            _source = source;
            _separator = separator;
            _decimalPoint = decimalPoint;
            _current = Next();
        }

        internal Expression Parse()
        {
            var result = Read(0, 0);
            return _current.Kind == TokenKind.End ? result : throw new SyntaxError();
        }

        private Expression Read(int precedence, int depth)
        {
            if (depth >= 64) throw new SyntaxError();
            Expression result = _current.Value is "+" or "-"
                ? new Unary(Consume().Value, Read(5, depth + 1)) : Primary(depth);
            while (_current.Kind == TokenKind.Symbol && Priority(_current.Value) > precedence)
            {
                string op = Consume().Value;
                int binding = Priority(op);
                result = op == "%" ? new Unary(op, result) : new Binary(op, result, Read(op == "^" ? binding - 1 : binding, depth + 1));
            }
            return result;
        }

        private Expression Primary(int depth)
        {
            var token = Consume();
            if (token.Kind == TokenKind.Number)
                return double.TryParse(token.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                    ? new Number(number) : throw new SyntaxError();
            if (token.Value == "(")
            {
                var value = Read(0, depth + 1);
                Expect(")");
                return value;
            }
            if (token.Kind != TokenKind.Name) throw new SyntaxError();
            string name = token.Value.ToUpperInvariant();
            if (Take("("))
            {
                if (!IsFunction(name)) throw new SyntaxError();
                var arguments = new List<Expression>();
                if (!Take(")"))
                {
                    do
                    {
                        if (arguments.Count >= 255) throw new SyntaxError();
                        arguments.Add(Read(0, depth + 1));
                    } while (Take(","));
                    Expect(")");
                }
                return new Call(name, arguments.ToArray());
            }
            if (name is "TRUE" or "FALSE") return new Number(name == "TRUE" ? 1 : 0);
            string? qualifier = null;
            if (_current.Kind == TokenKind.Name) (qualifier, name) = (name, Consume().Value.ToUpperInvariant());
            return new Reference(name, Take(":") ? ReadName() : null, qualifier);
        }

        private string ReadName() => Consume() is { Kind: TokenKind.Name } name ? name.Value.ToUpperInvariant() : throw new SyntaxError();

        private static int Priority(string op) => op switch
        {
            "=" or "<>" or "<" or "<=" or ">" or ">=" => 1,
            "+" or "-" => 2, "*" or "/" => 3, "^" => 4, "%" => 5, _ => 0
        };

        private void Expect(string value)
        {
            if (!Take(value)) throw new SyntaxError();
        }

        private bool Take(string value)
        {
            if (_current.Kind != TokenKind.Symbol || _current.Value != value) return false;
            Consume();
            return true;
        }

        private Token Consume()
        {
            var token = _current;
            _current = Next();
            return token;
        }

        private Token Next()
        {
            if (++_tokens > 1024) throw new SyntaxError();
            while (_position < _source.Length && char.IsWhiteSpace(_source[_position])) _position++;
            if (_position == _source.Length) return new(TokenKind.End, "");
            int start = _position;
            char current = _source[_position++];
            if (char.IsAsciiDigit(current) || current == _decimalPoint && _position < _source.Length && char.IsAsciiDigit(_source[_position]))
            {
                while (_position < _source.Length && (char.IsAsciiDigit(_source[_position]) || _source[_position] == _decimalPoint)) _position++;
                if (_position < _source.Length && _source[_position] is 'e' or 'E')
                {
                    _position++;
                    if (_position < _source.Length && _source[_position] is '+' or '-') _position++;
                    while (_position < _source.Length && char.IsAsciiDigit(_source[_position])) _position++;
                }
                return new(TokenKind.Number, _source[start.._position].Replace(_decimalPoint, '.'));
            }
            if (char.IsLetter(current) || current is '_' or '$')
            {
                while (_position < _source.Length && (char.IsLetterOrDigit(_source[_position]) || _source[_position] is '_' or '$' or '.'))
                    _position++;
                return new(TokenKind.Name, _source[start.._position]);
            }
            if (current == _separator) return new(TokenKind.Symbol, ",");
            if (_position < _source.Length && (current is '<' or '>' && _source[_position] == '=' || current == '<' && _source[_position] == '>'))
                _position++;
            if (current is '+' or '-' or '*' or '/' or '^' or '%' or '=' or '<' or '>' or '(' or ')' or ':')
                return new(TokenKind.Symbol, _source[start.._position]);
            throw new SyntaxError();
        }
    }
}
