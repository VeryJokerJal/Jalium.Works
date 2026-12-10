using System.Globalization;

namespace Jalium.Works.Engine;

public static partial class WorksheetNumberFormatting
{
    internal static FormulaValue ApplyDisplayedPrecision(FormulaValue value, CellStyle? style)
    {
        if (style is null || value.Kind != FormulaValueKind.Number || !double.IsFinite(value.Number)) return value;
        if (value.Number == 0) return FormulaValue.Numeric(0);
        var format = Compile(GetCode(style));
        if (!format.Supported || format.NumericSections == 0) return value;

        double magnitude = Math.Abs(value.Number);
        // Excel uses the positive, negative and zero sections for calculation precision.
        // Conditions affect which text is displayed.
        int index = value.Number < 0 && format.NumericSections >= 2 ? 1 : 0;
        var section = format.Sections[index];
        if (section.Tokens.Length == 0)
            section = format.Sections.Take(format.NumericSections).LastOrDefault(item => item.Kind is
                SectionKind.Decimal or SectionKind.Scientific or SectionKind.Fraction) ?? section;
        double rounded = section.Kind switch
        {
            SectionKind.Decimal => RoundDecimal(section, magnitude),
            SectionKind.Scientific => RoundScientific(section, magnitude),
            SectionKind.Fraction => RoundFraction(section, magnitude),
            _ => magnitude
        };
        return FormulaValue.Numeric(value.Number < 0 && rounded != 0 ? -rounded : rounded);
    }

    private static double RoundDecimal(Section section, double magnitude)
    {
        var parts = DecimalParts.Find(section.Tokens);
        return RoundAtDecimalPlace(magnitude, parts.Precision + ScalePower(section, parts));
    }

    private static double RoundScientific(Section section, double magnitude)
    {
        int separator = Array.FindIndex(section.Tokens, token => token.Kind == TokenKind.Exponent);
        var parts = DecimalParts.Find(section.Tokens.AsSpan(0, separator));
        int scale = ScalePower(section, parts);
        int width = Math.Max(1, parts.IntegerDigits);
        int exponent = (int)Math.Floor((Math.Log10(magnitude) + scale) / width) * width;
        return RoundAtDecimalPlace(magnitude, parts.Precision + scale - exponent);
    }

    private static int ScalePower(Section section, DecimalParts parts) =>
        2 * section.Tokens.Count(token => token.Kind == TokenKind.Percent) - 3 * parts.Scale;

    private static double RoundFraction(Section section, double magnitude)
    {
        var parts = FractionParts.Find(section.Tokens)!.Value;
        var (whole, numerator, denominator) = FractionValue(section.Tokens, parts, magnitude);
        return whole + (double)numerator / denominator;
    }

    private static double RoundAtDecimalPlace(double magnitude, int places)
    {
        // Round the same fifteen significant digits used to present fixed-point numbers.
        // Working with a decimal mantissa covers both midpoint ties and large exponents.
        string normalized = magnitude.ToString("E14", Invariant);
        int separator = normalized.IndexOf('E');
        int exponent = int.Parse(normalized.AsSpan(separator + 1), NumberStyles.AllowLeadingSign, Invariant);
        int digits = places + exponent + 1;
        if (digits >= 15) return magnitude;
        if (digits < 0) return 0;
        decimal mantissa = decimal.Parse(normalized.AsSpan(0, separator), NumberStyles.AllowDecimalPoint, Invariant);
        decimal rounded = digits == 0 ? mantissa >= 5 ? 10 : 0 : decimal.Round(mantissa, digits - 1, MidpointRounding.AwayFromZero);
        if (rounded == 0) return 0;
        string result = FormattableString.Invariant($"{rounded}E{exponent}");
        return double.TryParse(result, NumberStyles.Float, Invariant, out double number) && double.IsFinite(number)
            ? number : magnitude;
    }
}
