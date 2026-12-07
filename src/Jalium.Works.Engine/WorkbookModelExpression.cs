using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

internal abstract record ModelExpression;
internal sealed record ModelConstant(WorkbookModelValue Value) : ModelExpression;
internal sealed record ModelName(string? Table, string Name, bool Bracketed) : ModelExpression;
internal sealed record ModelUnary(ModelToken Operator, ModelExpression Operand) : ModelExpression;
internal sealed record ModelBinary(ModelToken Operator, ModelExpression Left, ModelExpression Right) : ModelExpression;
internal sealed record ModelFunctionName(string Name, ImmutableArray<ModelExpression> Arguments) : ModelExpression;

internal sealed record ModelColumnReference(WorkbookModelField Field) : ModelExpression;
internal sealed record ModelMeasureReference(Guid Measure) : ModelExpression;
internal sealed record ModelRelatedReference(WorkbookModelField Field, ImmutableArray<ModelLookupStep> Path) : ModelExpression;
internal sealed record ModelFunction(ModelFunctionKind Kind, ImmutableArray<ModelExpression> Arguments) : ModelExpression;
internal sealed record ModelScalarCalculation(ModelExpression Result, ImmutableArray<ModelFilterArgument> Filters) : ModelExpression;

// Default columns represent an entire model row, including its many-to-one lookups when used as a filter.
internal readonly record struct ModelRowSource(Guid Table, ImmutableArray<WorkbookModelField> Columns = default)
{
    internal bool WholeTable => Columns.IsDefault;
    internal bool Exposes(WorkbookModelField field) => field.TableId == Table && (WholeTable || Columns.Contains(field));
}

internal abstract record ModelTableExpression(ModelRowSource Source) : ModelExpression;
internal sealed record ModelTableScan(ModelRowSource Rows, ModelTableScanKind Kind) : ModelTableExpression(Rows);
internal sealed record ModelTableSelection(ModelTableExpression Input, ModelExpression Predicate) : ModelTableExpression(Input.Source);
internal sealed record ModelTableCalculation(ModelTableExpression Result, ImmutableArray<ModelFilterArgument> Filters)
    : ModelTableExpression(Result.Source);
internal sealed record ModelDateSelection(ModelRowSource Rows, ModelDateFunction Kind, ImmutableArray<ModelExpression> Arguments,
    ModelDateInterval Interval = ModelDateInterval.Day) : ModelTableExpression(Rows);

internal enum ModelTableScanKind { Table, Values, Distinct, All, AllNoBlankRow }
internal enum ModelDateFunction { DatesBetween, DatesInPeriod, DateAdd, SamePeriodLastYear, DatesYtd, DatesQtd, DatesMtd }
internal enum ModelDateInterval { Day, Month, Quarter, Year }

internal abstract record ModelFilterArgument;
internal sealed record ModelApplyFilter(ModelTableExpression Expression, bool Keep) : ModelFilterArgument;
internal sealed record ModelClearFilter(ModelRowSource? Source, ImmutableArray<WorkbookModelField> Except = default) : ModelFilterArgument;
internal sealed record ModelUseRelationship(WorkbookModelRelationship Relationship) : ModelFilterArgument;
internal sealed record ModelCrossFilter(WorkbookModelRelationship Relationship, WorkbookModelFilterDirection? Direction) : ModelFilterArgument;

internal enum ModelFunctionKind
{
    Blank, True, False, Sum, Average, Min, Max, Count, CountA, DistinctCount, CountRows, SumX, AverageX,
    Divide, If, Coalesce, Date, Year, Month, Day, Abs, Round, Len, Upper, Lower, IsBlank,
    HasOneValue, SelectedValue, IsFiltered, IsCrossFiltered
}

internal enum ModelToken
{
    End, Number, Text, Name, Column, LeftParen, RightParen, Comma,
    Plus, Minus, Multiply, Divide, Power, Concat, Equal, StrictEqual, NotEqual, Less, LessEqual,
    Greater, GreaterEqual, And, Or, Not
}

internal sealed class WorkbookModelExpressionParser
{
    private readonly string _source;
    private int _position;
    private int _depth;
    private ModelToken _token;
    private string _text = "";

    private WorkbookModelExpressionParser(string source) => _source = source;

    internal static ModelExpression Parse(string source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > 16_384)
            throw new FormatException("表达式为空或超出长度限制。");
        var parser = new WorkbookModelExpressionParser(source.Trim());
        parser.Next();
        if (parser._token == ModelToken.Equal) parser.Next();
        var expression = parser.ReadExpression(0);
        if (parser._token != ModelToken.End) throw parser.Error("表达式末尾有未识别内容");
        return expression;
    }

    private ModelExpression ReadExpression(int minimumPrecedence)
    {
        if (++_depth > 96) throw Error("括号或表达式嵌套过深");
        var expression = ReadOperand();
        while (Precedence(_token) is var precedence && precedence >= minimumPrecedence)
        {
            var operation = _token;
            Next();
            expression = new ModelBinary(operation, expression,
                ReadExpression(precedence + (operation == ModelToken.Power ? 0 : 1)));
        }
        _depth--;
        return expression;
    }

    private ModelExpression ReadOperand()
    {
        var token = _token;
        var text = _text;
        Next();
        switch (token)
        {
            case ModelToken.Number:
                if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long integer))
                    return new ModelConstant(WorkbookModelValue.FromInteger(integer));
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number))
                    return new ModelConstant(WorkbookModelValue.FromNumber(number));
                throw Error("数字无效");
            case ModelToken.Text:
                return new ModelConstant(WorkbookModelValue.FromText(text));
            case ModelToken.Column:
                return new ModelName(null, text, true);
            case ModelToken.Name:
                if (_token == ModelToken.LeftParen)
                    return new ModelFunctionName(text, ReadArguments());
                if (_token == ModelToken.Column)
                {
                    var name = new ModelName(text, _text, true);
                    Next();
                    return name;
                }
                return new ModelName(null, text, false);
            case ModelToken.LeftParen:
                var expression = ReadExpression(0);
                Expect(ModelToken.RightParen, "缺少右括号");
                return expression;
            case ModelToken.Plus or ModelToken.Minus or ModelToken.Not:
                return new ModelUnary(token, ReadExpression(7));
            default:
                throw Error("缺少值、字段或函数");
        }
    }

    private ImmutableArray<ModelExpression> ReadArguments()
    {
        Next();
        var arguments = ImmutableArray.CreateBuilder<ModelExpression>();
        if (_token != ModelToken.RightParen)
        {
            arguments.Add(ReadExpression(0));
            while (_token == ModelToken.Comma)
            {
                Next();
                arguments.Add(ReadExpression(0));
            }
        }
        Expect(ModelToken.RightParen, "函数缺少右括号");
        return arguments.DrainToImmutable();
    }

    private void Expect(ModelToken token, string message)
    {
        if (_token != token) throw Error(message);
        Next();
    }

    private static int Precedence(ModelToken token) => token switch
    {
        ModelToken.Or => 0,
        ModelToken.And => 1,
        ModelToken.Equal or ModelToken.StrictEqual or ModelToken.NotEqual or
        ModelToken.Less or ModelToken.LessEqual or ModelToken.Greater or ModelToken.GreaterEqual => 2,
        ModelToken.Concat => 3,
        ModelToken.Plus or ModelToken.Minus => 4,
        ModelToken.Multiply or ModelToken.Divide => 5,
        ModelToken.Power => 7,
        _ => -1
    };

    private void Next()
    {
        while (_position < _source.Length && char.IsWhiteSpace(_source[_position])) _position++;
        if (_position == _source.Length)
        {
            _token = ModelToken.End;
            return;
        }

        char ch = _source[_position++];
        _token = ch switch
        {
            '+' => ModelToken.Plus, '-' => ModelToken.Minus, '*' => ModelToken.Multiply, '/' => ModelToken.Divide,
            '^' => ModelToken.Power, '(' => ModelToken.LeftParen, ')' => ModelToken.RightParen, ',' => ModelToken.Comma,
            '&' => Take('&') ? ModelToken.And : ModelToken.Concat,
            '|' when Take('|') => ModelToken.Or,
            '=' => Take('=') ? ModelToken.StrictEqual : ModelToken.Equal,
            '<' => Take('=') ? ModelToken.LessEqual : Take('>') ? ModelToken.NotEqual : ModelToken.Less,
            '>' => Take('=') ? ModelToken.GreaterEqual : ModelToken.Greater,
            '!' => ModelToken.Not,
            '"' => ReadDelimited('"', ModelToken.Text),
            '\'' => ReadDelimited('\'', ModelToken.Name),
            '[' => ReadDelimited(']', ModelToken.Column),
            _ when char.IsAsciiDigit(ch) || ch == '.' && _position < _source.Length && char.IsAsciiDigit(_source[_position]) => ReadNumber(),
            _ when char.IsLetter(ch) || ch == '_' => ReadName(),
            _ => throw Error($"无法识别字符 {ch}")
        };
    }

    private ModelToken ReadDelimited(char end, ModelToken token)
    {
        var text = new System.Text.StringBuilder();
        while (_position < _source.Length)
        {
            char ch = _source[_position++];
            if (ch == end && !Take(end))
            {
                _text = text.ToString();
                return token;
            }
            text.Append(ch);
        }
        throw Error($"缺少结束符 {end}");
    }

    private ModelToken ReadName()
    {
        int start = _position - 1;
        while (_position < _source.Length && (char.IsLetterOrDigit(_source[_position]) || _source[_position] == '_')) _position++;
        _text = _source[start.._position];
        return ModelToken.Name;
    }

    private ModelToken ReadNumber()
    {
        int start = _position - 1;
        bool decimalPoint = _source[start] == '.';
        while (_position < _source.Length && char.IsAsciiDigit(_source[_position])) _position++;
        if (!decimalPoint && Take('.'))
            while (_position < _source.Length && char.IsAsciiDigit(_source[_position])) _position++;
        if (Take('e') || Take('E'))
        {
            if (!Take('+')) _ = Take('-');
            while (_position < _source.Length && char.IsAsciiDigit(_source[_position])) _position++;
        }
        _text = _source[start.._position];
        return ModelToken.Number;
    }

    private bool Take(char ch)
    {
        if (_position >= _source.Length || _source[_position] != ch) return false;
        _position++;
        return true;
    }

    private FormatException Error(string message) => new($"{message}（位置 {_position + 1}）。");
}
