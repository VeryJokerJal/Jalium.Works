using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using PdfSharp.Pdf;

namespace Jalium.Works.Pdf;

// Interpret exact Acrobat-generated forms as data. Importing a PDF never executes its actions.
internal sealed partial class PdfFormRule
{
    private const NumberStyles Numeric = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
    private readonly bool _product;
    private readonly decimal? _lower, _upper;
    internal ImmutableArray<string> Sources { get; }

    private PdfFormRule(decimal? lower, decimal? upper)
    {
        Sources = [];
        _lower = lower;
        _upper = upper;
    }

    private PdfFormRule(bool product, ImmutableArray<string> sources)
    {
        Sources = sources;
        _product = product;
    }

    internal static PdfFormRule? Validation(PdfItem? action)
    {
        if (ActionText(action) is not { } text) return null;
        var match = RangePattern().Match(text);
        if (!match.Success || !Number(match.Groups[2].Value, out var minimum) ||
            !Number(match.Groups[4].Value, out var maximum)) return null;
        bool lower = match.Groups[1].Value == "true", upper = match.Groups[3].Value == "true";
        if ((!lower && !upper) || (lower && upper && minimum > maximum)) return null;
        return new(lower ? minimum : null, upper ? maximum : null);
    }

    internal static PdfFormRule? Calculation(PdfItem? action)
    {
        if (ActionText(action) is not { } text) return null;
        var match = CalculationPattern().Match(text);
        if (!match.Success) return null;
        var names = NamePattern().Matches(match.Groups[2].Value).Select(field => field.Groups[1].Value).ToImmutableArray();
        if (names.Length is < 1 or > 64) return null;
        return new(match.Groups[1].Value == "PRD", names);
    }

    internal bool Accepts(string value) => Number(value, out var number) &&
        (!_lower.HasValue || number >= _lower.Value) && (!_upper.HasValue || number <= _upper.Value);

    internal string Evaluate(Func<string, string> values)
    {
        decimal result = _product ? 1 : 0;
        try
        {
            foreach (string name in Sources)
            {
                string input = values(name);
                decimal number = 0;
                if (input.Length > 0 && !Number(input, out number))
                    throw new ArgumentException($"计算使用的字段 {name} 需要标准十进制数值。");
                result = _product ? result * number : result + number;
            }
        }
        catch (OverflowException error) { throw new ArgumentException("PDF 表单计算超出数值范围。", error); }
        return result.ToString("0.############################", CultureInfo.InvariantCulture);
    }

    private static string? ActionText(PdfItem? item)
    {
        if (PdfFormFile.Dict(item) is not { } action || action.Elements.ContainsKey("/Next") ||
            PdfFormFile.Name(action.Elements["/S"]) != "JavaScript") return null;
        return PdfFormFile.String(action.Elements["/JS"]) is { Length: > 0 and <= 4096 } text ? text : null;
    }

    private static bool Number(string value, out decimal number) =>
        decimal.TryParse(value.Trim(), Numeric, CultureInfo.InvariantCulture, out number);

    [GeneratedRegex("""\A\s*AFRange_Validate\(\s*(true|false)\s*,\s*([+-]?[0-9]+(?:\.[0-9]+)?)\s*,\s*(true|false)\s*,\s*([+-]?[0-9]+(?:\.[0-9]+)?)\s*\)\s*;?\s*\z""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex RangePattern();

    [GeneratedRegex("""\A\s*AFSimple_Calculate\(\s*"(SUM|PRD)"\s*,\s*new\s+Array\(\s*("[^"\\\x00-\x1f]+"(?:\s*,\s*"[^"\\\x00-\x1f]+")*)\s*\)\s*\)\s*;?\s*\z""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CalculationPattern();

    [GeneratedRegex("\"([^\"]+)\"", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex NamePattern();
}
