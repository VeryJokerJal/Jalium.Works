using System.Globalization;

namespace Jalium.Works.Visio;

/// <summary>A bounded scalar language. A cell reference is the only operation allowed to leave the expression.</summary>
internal ref struct DiagramExpression(ReadOnlySpan<char> text, Func<string, double> cell)
{
    private readonly ReadOnlySpan<char> _input = text;
    private int _offset;
    private int _depth;

    internal double Evaluate()
    {
        Take('=');
        double value = Sum();
        Skip();
        if (_offset != _input.Length || !double.IsFinite(value)) throw Error();
        return value;
    }

    private double Sum()
    {
        if (++_depth > 24) throw Error();
        double value = Product();
        while (true)
        {
            if (Take('+')) value = Number(value + Product());
            else if (Take('-')) value = Number(value - Product());
            else break;
        }
        _depth--;
        return value;
    }

    private double Product()
    {
        double value = Power();
        while (true)
        {
            if (Take('*')) value = Number(value * Power());
            else if (Take('/')) value = Number(value / Power());
            else return value;
        }
    }

    private double Power()
    {
        if (++_depth > 24) throw Error();
        bool negative = false;
        while (Take('-') || Take('+'))
            if (_input[_offset - 1] == '-') negative = !negative;
        double value = Primary();
        if (Take('^')) value = Number(Math.Pow(value, Power()));
        _depth--;
        return negative ? -value : value;
    }

    private double Primary()
    {
        if (Take('('))
        {
            double result = Sum();
            Require(')');
            return result;
        }
        if (_offset == _input.Length) throw Error();
        int start = _offset;
        if (char.IsAsciiDigit(_input[_offset]) || _input[_offset] == '.')
        {
            while (_offset < _input.Length && (char.IsAsciiDigit(_input[_offset]) || _input[_offset] == '.')) _offset++;
            if (_offset < _input.Length && _input[_offset] is 'e' or 'E')
            {
                _offset++;
                if (_offset < _input.Length && _input[_offset] is '+' or '-') _offset++;
                while (_offset < _input.Length && char.IsAsciiDigit(_input[_offset])) _offset++;
            }
            if (!double.TryParse(_input[start.._offset], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) throw Error();
            Skip();
            start = _offset;
            while (_offset < _input.Length && char.IsAsciiLetter(_input[_offset])) _offset++;
            return Number(_input[start.._offset].ToString().ToUpperInvariant() switch
            {
                "" or "PT" => value, "IN" => value * 72, "MM" => value * 72 / 25.4, "CM" => value * 72 / 2.54,
                _ => throw Error()
            });
        }
        while (_offset < _input.Length && (char.IsLetterOrDigit(_input[_offset]) || _input[_offset] is '_' or '.' or '!')) _offset++;
        if (_offset == start) throw Error();
        var name = _input[start.._offset].ToString();
        if (!Take('(')) return Number(cell(name));
        var function = name.ToUpperInvariant();
        if (function is not ("MIN" or "MAX" or "ABS" or "SQRT" or "ROUND")) throw Error();
        double a = Sum();
        if (function is "MIN" or "MAX")
        {
            while (Take(',')) a = function == "MIN" ? Math.Min(a, Sum()) : Math.Max(a, Sum());
        }
        else if (function == "ABS") a = Math.Abs(a);
        else if (function == "SQRT") a = Math.Sqrt(a);
        else
        {
            double digits = Take(',') ? Sum() : 0;
            if (digits < 0 || digits > 12 || digits != Math.Truncate(digits)) throw Error();
            a = Math.Round(a, (int)digits, MidpointRounding.AwayFromZero);
        }
        Require(')');
        return Number(a);
    }

    private static double Number(double value) => double.IsFinite(value) ? value : throw Error();
    private static DiagramFormulaException Error() => new("FORMULA_UNSUPPORTED", "公式或计算结果不受支持，已保留原值。");

    private void Require(char value)
    {
        if (!Take(value)) throw Error();
    }
    private bool Take(char value)
    {
        Skip();
        if (_offset == _input.Length || _input[_offset] != value) return false;
        _offset++;
        return true;
    }
    private void Skip()
    {
        while (_offset < _input.Length && char.IsWhiteSpace(_input[_offset])) _offset++;
    }
}

internal sealed class DiagramFormulaException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}
