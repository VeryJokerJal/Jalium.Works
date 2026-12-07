using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

/// <summary>Compiles the scalar expressions used by custom query columns.</summary>
internal sealed class WorkbookQueryExpression(string source, ImmutableArray<string> columns)
{
    private int _position, _depth, _tokens;
    private Token _token;
    private string _text = "";

    internal static Func<ImmutableArray<FormulaValue>, FormulaValue> Parse(string expression, ImmutableArray<string> columns)
    {
        var reader = new WorkbookQueryExpression(expression, columns);
        reader.Next();
        var result = reader.ReadExpression();
        reader.Expect(Token.End);
        return result;
    }

    private Func<ImmutableArray<FormulaValue>, FormulaValue> ReadExpression(int minimum = 0)
    {
        if (++_depth > 48) throw Syntax("表达式嵌套过深");
        var left = ReadOperand();
        while (Precedence(_token) is var precedence && precedence >= minimum)
        {
            var operation = _token;
            Next();
            var right = ReadExpression(operation == Token.Coalesce ? precedence : precedence + 1);
            var operand = left;
            left = row => Binary(operation, operand(row), right, row);
        }
        _depth--;
        return left;
    }

    private Func<ImmutableArray<FormulaValue>, FormulaValue> ReadOperand()
    {
        var token = _token;
        var text = _text;
        Next();
        switch (token)
        {
            case Token.Number:
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))
                    throw Syntax("数值无效");
                return _ => FormulaValue.Numeric(number);
            case Token.Text: return _ => FormulaValue.String(text);
            case Token.True: return _ => FormulaValue.Boolean(true);
            case Token.False: return _ => FormulaValue.Boolean(false);
            case Token.Null: return _ => FormulaValue.Blank;
            case Token.Column:
                int column = columns.IndexOf(text, StringComparer.OrdinalIgnoreCase);
                if (column < 0) throw Syntax($"上游来源缺少「{text}」列");
                return row => row[column];
            case Token.Plus or Token.Minus or Token.Not:
                var operand = ReadExpression(9);
                return row => Unary(token, operand(row));
            case Token.Left:
                var inner = ReadExpression();
                Expect(Token.Right);
                return inner;
            case Token.If:
                var condition = ReadExpression();
                Expect(Token.Then);
                var yes = ReadExpression();
                Expect(Token.Else);
                var no = ReadExpression();
                return row => Logical(condition(row)) ? yes(row) : no(row);
            case Token.Name:
                return ReadCall(text);
            default:
                throw Syntax("需要字段、常量或表达式");
        }
    }

    private Func<ImmutableArray<FormulaValue>, FormulaValue> ReadCall(string name)
    {
        Expect(Token.Left);
        var first = ReadExpression();
        Func<ImmutableArray<FormulaValue>, FormulaValue>? second = null;
        if (_token == Token.Comma)
        {
            Next();
            second = ReadExpression();
        }
        Expect(Token.Right);
        if (second is not null && name != "Number.Round") throw Syntax($"「{name}」需要一个参数");
        return name switch
        {
            "Text.From" => row => TextFrom(first(row)),
            "Text.Upper" => row => TextOperation(first(row), text => text.ToUpperInvariant()),
            "Text.Lower" => row => TextOperation(first(row), text => text.ToLowerInvariant()),
            "Text.Trim" => row => TextOperation(first(row), text => text.Trim()),
            "Text.Length" => row => first(row) is var value && value.Kind != FormulaValueKind.Blank
                ? FormulaValue.Numeric(Text(value).Length) : FormulaValue.Blank,
            "Number.From" => row => NumberFrom(first(row)),
            "Number.Abs" => row => first(row) is var value && value.Kind != FormulaValueKind.Blank
                ? FormulaValue.Numeric(Math.Abs(Number(value))) : FormulaValue.Blank,
            "Number.Round" => row => Round(first(row), second?.Invoke(row) ?? FormulaValue.Numeric(0)),
            "Logical.From" => row => LogicalFrom(first(row)),
            _ => throw Syntax($"不支持函数「{name}」")
        };
    }

    private static FormulaValue Unary(Token token, FormulaValue value) => value.Kind == FormulaValueKind.Blank
        ? value : token switch
        {
            Token.Plus => FormulaValue.Numeric(Number(value)),
            Token.Minus => FormulaValue.Numeric(-Number(value)),
            _ => FormulaValue.Boolean(!Logical(value))
        };

    private static FormulaValue Binary(Token token, FormulaValue left,
        Func<ImmutableArray<FormulaValue>, FormulaValue> evaluateRight, ImmutableArray<FormulaValue> row)
    {
        bool leftNull = left.Kind == FormulaValueKind.Blank;
        if (token == Token.Coalesce) return leftNull ? evaluateRight(row) : left;
        if (token is Token.And or Token.Or)
        {
            bool isOr = token == Token.Or;
            if (!leftNull && Logical(left) == isOr) return FormulaValue.Boolean(isOr);
            var rightLogical = evaluateRight(row);
            if (rightLogical.Kind == FormulaValueKind.Blank) return rightLogical;
            bool flag = Logical(rightLogical);
            return leftNull && flag != isOr ? FormulaValue.Blank : FormulaValue.Boolean(flag);
        }

        var right = evaluateRight(row);
        if (token is Token.Equal or Token.NotEqual) return FormulaValue.Boolean((left == right) == (token == Token.Equal));
        if (leftNull || right.Kind == FormulaValueKind.Blank) return FormulaValue.Blank;
        if (token == Token.Concat)
        {
            string first = Text(left), second = Text(right);
            if (first.Length + second.Length > 32_767) throw new InvalidDataException("连接文本超出单元格长度上限。");
            return FormulaValue.String(first + second);
        }
        if (token is Token.Less or Token.LessOrEqual or Token.Greater or Token.GreaterOrEqual)
        {
            if (left.Kind != right.Kind) throw new InvalidDataException("比较需要相同类型的值。");
            int comparison = left.Kind == FormulaValueKind.Text
                ? StringComparer.Ordinal.Compare(left.Text, right.Text) : left.Number.CompareTo(right.Number);
            return FormulaValue.Boolean(token switch
            {
                Token.Less => comparison < 0,
                Token.LessOrEqual => comparison <= 0,
                Token.Greater => comparison > 0,
                _ => comparison >= 0
            });
        }

        double x = Number(left), y = Number(right);
        return Finite(token switch { Token.Plus => x + y, Token.Minus => x - y, Token.Times => x * y, _ => x / y });
    }

    private static FormulaValue Round(FormulaValue value, FormulaValue precision)
    {
        if (value.Kind == FormulaValueKind.Blank || precision.Kind == FormulaValueKind.Blank) return FormulaValue.Blank;
        double places = Number(precision);
        if (places is < -15 or > 15 || Math.Truncate(places) != places)
            throw new InvalidDataException("舍入位数须为 -15 至 15 的整数。");
        double number = Number(value);
        if (places >= 0) return FormulaValue.Numeric(Math.Round(number, (int)places));
        double scale = Math.Pow(10, -places);
        return Finite(Math.Round(number / scale) * scale);
    }

    private static FormulaValue TextFrom(FormulaValue value) => value.Kind switch
    {
        FormulaValueKind.Blank or FormulaValueKind.Text => value,
        FormulaValueKind.Boolean => FormulaValue.String(value.Number == 0 ? "false" : "true"),
        FormulaValueKind.Number => FormulaValue.String(value.Number.ToString("R", CultureInfo.InvariantCulture)),
        _ => throw new InvalidDataException("此值无法转换为文本。")
    };

    private static FormulaValue NumberFrom(FormulaValue value) => value.Kind switch
    {
        FormulaValueKind.Blank or FormulaValueKind.Number => value,
        FormulaValueKind.Boolean => FormulaValue.Numeric(value.Number),
        FormulaValueKind.Text when double.TryParse(value.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
            => Finite(number),
        _ => throw new InvalidDataException("此值无法转换为数值。")
    };

    private static FormulaValue LogicalFrom(FormulaValue value) => value.Kind switch
    {
        FormulaValueKind.Blank or FormulaValueKind.Boolean => value,
        FormulaValueKind.Number => FormulaValue.Boolean(value.Number != 0),
        FormulaValueKind.Text when bool.TryParse(value.Text, out bool flag) => FormulaValue.Boolean(flag),
        _ => throw new InvalidDataException("此值无法转换为布尔值。")
    };

    private static FormulaValue TextOperation(FormulaValue value, Func<string, string> operation) =>
        value.Kind == FormulaValueKind.Blank ? value : FormulaValue.String(operation(Text(value)));
    private static double Number(FormulaValue value) => value.Kind == FormulaValueKind.Number ? value.Number :
        throw new InvalidDataException("算术需要数值。");
    private static bool Logical(FormulaValue value) => value.Kind == FormulaValueKind.Boolean ? value.Number != 0 :
        throw new InvalidDataException("条件需要布尔值。");
    private static string Text(FormulaValue value) => value.Kind == FormulaValueKind.Text ? value.Text! :
        throw new InvalidDataException("文本操作需要文本。");
    private static FormulaValue Finite(double value) => double.IsFinite(value) ? FormulaValue.Numeric(value) :
        throw new InvalidDataException("计算结果超出工作表可表示的有限数值范围。");

    private static int Precedence(Token token) => token switch
    {
        Token.Coalesce => 1, Token.Or => 2, Token.And => 3, Token.Equal or Token.NotEqual => 4,
        Token.Less or Token.LessOrEqual or Token.Greater or Token.GreaterOrEqual => 5,
        Token.Plus or Token.Minus or Token.Concat => 6, Token.Times or Token.Divide => 7,
        _ => -1
    };

    private void Expect(Token token)
    {
        if (_token != token) throw Syntax(token switch
        {
            Token.Then => "缺少 then", Token.Else => "缺少 else", Token.Left => "缺少左括号",
            Token.Right => "缺少右括号", Token.End => "表达式末尾有未识别的内容", _ => "表达式不完整"
        });
        if (token != Token.End) Next();
    }

    private void Next()
    {
        if (++_tokens > 256) throw Syntax("表达式超出可计算长度");
        while (_position < source.Length && char.IsWhiteSpace(source[_position])) _position++;
        if (_position == source.Length) { _token = Token.End; return; }
        int start = _position++;
        char character = source[start];
        _text = "";
        if (character is (>= '0' and <= '9') || character == '.' && _position < source.Length && char.IsAsciiDigit(source[_position]))
        {
            while (_position < source.Length && (char.IsAsciiDigit(source[_position]) || source[_position] == '.')) _position++;
            if (_position < source.Length && source[_position] is 'e' or 'E')
            {
                _position++;
                if (_position < source.Length && source[_position] is '+' or '-') _position++;
                while (_position < source.Length && char.IsAsciiDigit(source[_position])) _position++;
            }
            _text = source[start.._position];
            _token = Token.Number;
            return;
        }
        if (char.IsAsciiLetter(character))
        {
            while (_position < source.Length && (char.IsAsciiLetterOrDigit(source[_position]) || source[_position] is '.' or '_')) _position++;
            _text = source[start.._position];
            _token = _text switch
            {
                "if" => Token.If, "then" => Token.Then, "else" => Token.Else,
                "true" => Token.True, "false" => Token.False, "null" => Token.Null,
                "and" => Token.And, "or" => Token.Or, "not" => Token.Not, _ => Token.Name
            };
            return;
        }
        _token = character switch
        {
            '(' => Token.Left, ')' => Token.Right, ',' => Token.Comma, '+' => Token.Plus, '-' => Token.Minus,
            '*' => Token.Times, '/' => Token.Divide, '&' => Token.Concat, '=' => Token.Equal,
            '<' => Take('>') ? Token.NotEqual : Take('=') ? Token.LessOrEqual : Token.Less,
            '>' => Take('=') ? Token.GreaterOrEqual : Token.Greater,
            '?' when Take('?') => Token.Coalesce,
            '"' => ReadText(Token.Text),
            '[' => ReadColumn(),
            _ => throw Syntax("含未识别的字符")
        };
    }

    private Token ReadColumn()
    {
        int start = _position;
        if (Take('#') && Take('"'))
        {
            ReadText(Token.Column);
            if (!Take(']')) throw Syntax("字段缺少右方括号");
            return Token.Column;
        }
        _position = source.IndexOf(']', start);
        if (_position < 0) throw Syntax("字段缺少右方括号");
        _text = source[start.._position].Trim();
        _position++;
        return Token.Column;
    }

    private Token ReadText(Token type)
    {
        var value = new StringBuilder();
        while (_position < source.Length)
        {
            char character = source[_position++];
            if (character == '"')
            {
                if (!Take('"'))
                {
                    _text = value.ToString();
                    return type;
                }
            }
            else if (character == '#' && Take('('))
            {
                int end = source.IndexOf(')', _position);
                if (end < 0) throw Syntax("文本转义缺少右括号");
                foreach (var item in source[_position..end].Split(','))
                    value.Append(item switch
                    {
                        "cr" => "\r", "lf" => "\n", "tab" => "\t", "#" => "#",
                        _ when item.Length is 4 or 8 && int.TryParse(item, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code) &&
                            Rune.IsValid(code) => new Rune(code).ToString(),
                        _ => throw Syntax("文本转义无效")
                    });
                _position = end + 1;
                continue;
            }
            value.Append(character);
        }
        throw Syntax("文本缺少结束引号");
    }

    private bool Take(char expected)
    {
        if (_position >= source.Length || source[_position] != expected) return false;
        _position++;
        return true;
    }

    private FormatException Syntax(string issue) => new($"{issue}（表达式第 {Math.Clamp(_position, 1, source.Length)} 个字符）。");

    private enum Token
    {
        End, Number, Text, Column, Name, If, Then, Else, True, False, Null, Left, Right, Comma,
        Plus, Minus, Times, Divide, Concat, Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual, And, Or, Not, Coalesce
    }
}