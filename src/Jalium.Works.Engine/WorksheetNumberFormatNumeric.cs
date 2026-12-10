using System.Globalization;

namespace Jalium.Works.Engine;

public static partial class WorksheetNumberFormatting
{
    private static WorksheetNumberPresentation PresentDecimal(Section section, double magnitude, bool signed, CultureInfo culture)
    {
        var tokens = section.Tokens.AsSpan();
        var format = DecimalParts.Find(tokens);
        magnitude *= Math.Pow(100, section.Tokens.Count(token => token.Kind == TokenKind.Percent)) /
            Math.Pow(1000, format.Scale);
        if (!double.IsFinite(magnitude)) return new("########", section.Color);
        var output = new FormattedText();
        RenderDecimal(output, tokens, format, Fixed(magnitude, format.Precision), signed, culture);
        return output.Finish(section.Color);
    }

    private static WorksheetNumberPresentation PresentScientific(Section section, double magnitude, bool signed, CultureInfo culture)
    {
        var items = section.Tokens;
        int separator = Array.FindIndex(items, token => token.Kind == TokenKind.Exponent);
        var mantissa = items.AsSpan(0, separator);
        var range = DecimalParts.Find(mantissa);
        magnitude *= Math.Pow(100, items.Count(token => token.Kind == TokenKind.Percent)) / Math.Pow(1000, range.Scale);
        if (!double.IsFinite(magnitude)) return new("########", section.Color);
        int places = Math.Max(1, range.IntegerDigits);
        int exponent = magnitude == 0 ? 0 : (int)Math.Floor(Math.Log10(magnitude) / places) * places;
        double value = magnitude == 0 ? 0 : ShiftPower(magnitude, exponent);
        string digits = Fixed(value, range.Precision);
        int point = digits.IndexOf('.');
        if (magnitude != 0 && (point < 0 ? digits.Length : point) > places)
        {
            exponent += places;
            digits = Fixed(ShiftPower(magnitude, exponent), range.Precision);
        }
        var result = new FormattedText();
        RenderDecimal(result, mantissa, range, digits, signed, culture);
        result.Text.Append(items[separator].Text[0]);
        if (exponent < 0) result.Text.Append(culture.NumberFormat.NegativeSign);
        else if (items[separator].Text[1] == '+') result.Text.Append(culture.NumberFormat.PositiveSign);
        int i = separator + 1;
        if (items[i].Kind == TokenKind.Digits)
        {
            AppendDigits(result, items[i].Text, Math.Abs(exponent).ToString(Invariant), tail: false);
            i++;
        }
        for (; i < items.Length; i++) AppendLiteral(result, items[i], culture);
        return result.Finish(section.Color);
    }

    private static double ShiftPower(double value, int power) => power switch
    {
        < -300 => value * 1e300 / Math.Pow(10, power + 300),
        > 300 => value / 1e300 / Math.Pow(10, power - 300),
        _ => value / Math.Pow(10, power)
    };

    private static string Fixed(double value, int precision)
    {
        string pattern = "F" + precision.ToString(Invariant);
        string normalized = value.ToString("G15", Invariant);
        if (decimal.TryParse(normalized, NumberStyles.Float, Invariant, out decimal exact) && (value == 0 || exact != 0))
            return decimal.Round(exact, Math.Min(28, precision), MidpointRounding.AwayFromZero).ToString(pattern, Invariant);
        double stable = double.Parse(normalized, NumberStyles.Float, Invariant);
        return (double.IsFinite(stable) ? stable : value).ToString(pattern, Invariant);
    }

    private static void RenderDecimal(FormattedText output, ReadOnlySpan<Token> tokens, DecimalParts format, string fixedDigits,
        bool signed, CultureInfo culture)
    {
        var symbols = culture.NumberFormat;
        if (signed && fixedDigits.AsSpan().IndexOfAnyInRange('1', '9') >= 0)
            output.Text.Append(symbols.NegativeSign);
        int separator = fixedDigits.IndexOf('.');
        var integer = (separator < 0 ? fixedDigits.AsSpan() : fixedDigits.AsSpan(0, separator));
        if (integer.SequenceEqual("0")) integer = [];
        var fraction = separator < 0 ? ReadOnlySpan<char>.Empty : fixedDigits.AsSpan(separator + 1).TrimEnd('0');
        int firstDigit = format.IntegerDigits - integer.Length;
        int wholeSlot = 0, fractionSlot = 0;
        int totalDigits = Math.Max(integer.Length, format.IntegerDigits - format.FirstRequiredDigit);
        int written = 0;
        var groups = format.Grouped ? GroupBoundaries(totalDigits, symbols.NumberGroupSizes) : null;
        for (int index = 0; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token.Kind == TokenKind.Point)
            {
                if (format.IntegerDigits == 0)
                    output.Text.Append(integer);
                output.Text.Append(symbols.NumberDecimalSeparator);
                continue;
            }
            if (token.Kind == TokenKind.Comma) continue;
            if (token.Kind != TokenKind.Digits)
            {
                AppendLiteral(output, token, culture);
                continue;
            }
            if (index > format.Point)
            {
                foreach (char placeholder in token.Text)
                {
                    if (fractionSlot < fraction.Length) output.Text.Append(fraction[fractionSlot]);
                    else AppendEmpty(output, placeholder);
                    fractionSlot++;
                }
                continue;
            }
            if (wholeSlot == 0 && firstDigit < 0)
                foreach (char extra in integer[..(-firstDigit)])
                    AppendWhole(output, extra, groups, symbols.NumberGroupSeparator, ref written);
            foreach (char placeholder in token.Text)
            {
                int digit = wholeSlot - firstDigit;
                if (digit >= 0) AppendWhole(output, integer[digit], groups, symbols.NumberGroupSeparator, ref written);
                else if (placeholder == '0' || wholeSlot >= format.FirstRequiredDigit)
                    AppendWhole(output, '0', groups, symbols.NumberGroupSeparator, ref written);
                else AppendEmpty(output, placeholder);
                wholeSlot++;
            }
        }
    }

    private static void AppendWhole(FormattedText output, char digit, HashSet<int>? groups, string separator, ref int written)
    {
        if (groups?.Contains(written) == true) output.Text.Append(separator);
        output.Text.Append(digit);
        written++;
    }

    private static HashSet<int> GroupBoundaries(int digits, int[] sizes)
    {
        var boundaries = new HashSet<int>();
        for (int i = 0, remaining = digits; i < sizes.Length; i++)
        {
            int size = sizes[i];
            if (size == 0) break;
            do
            {
                remaining -= size;
                if (remaining > 0) boundaries.Add(remaining);
            }
            while (i == sizes.Length - 1 && remaining > size);
        }
        return boundaries;
    }

    private static void AppendDigits(FormattedText output, string mask, string digits, bool tail)
    {
        int leading = tail ? 0 : Math.Max(0, digits.Length - mask.Length);
        output.Text.Append(digits.AsSpan(0, leading));
        int firstDigit = tail ? 0 : mask.Length - digits.Length;
        for (int slot = 0; slot < mask.Length; slot++)
        {
            int digit = slot - firstDigit;
            if (digit >= 0 && digit < digits.Length) output.Text.Append(digits[digit]);
            else AppendEmpty(output, mask[slot]);
        }
    }

    private static void AppendEmpty(FormattedText output, char placeholder)
    {
        if (placeholder == '?') output.Text.Append(' ');
        else if (placeholder == '0') output.Text.Append('0');
    }

    private readonly record struct DecimalParts(int Point, int IntegerDigits, int Precision, int FirstRequiredDigit, int Scale, bool Grouped)
    {
        internal static DecimalParts Find(ReadOnlySpan<Token> tokens)
        {
            int point = tokens.Length, firstInteger = -1, lastInteger = -1, lastFraction = -1;
            int total = 0, precision = 0, mandatory = -1;
            for (int index = 0; index < tokens.Length; index++)
            {
                if (tokens[index].Kind == TokenKind.Point)
                    point = index;
                if (tokens[index].Kind != TokenKind.Digits) continue;
                if (index < point)
                {
                    if (firstInteger < 0) firstInteger = index;
                    lastInteger = index;
                    if (mandatory < 0 && tokens[index].Text.IndexOf('0') is >= 0 and var offset)
                        mandatory = total + offset;
                    total += tokens[index].Text.Length;
                }
                else
                {
                    lastFraction = index;
                    precision += tokens[index].Text.Length;
                }
            }
            int scale = 0;
            bool grouped = false;
            for (int index = 0; index < tokens.Length; index++)
            {
                if (tokens[index].Kind != TokenKind.Comma) continue;
                if (index > firstInteger && index < lastInteger) grouped = true;
                else if (lastInteger >= 0 && index > lastInteger && index < point || lastFraction >= 0 && index > lastFraction) scale++;
            }
            return new(point, total, precision, mandatory < 0 ? total : mandatory, scale, grouped);
        }
    }

    private static WorksheetNumberPresentation PresentFraction(Section section, double magnitude, bool signed, CultureInfo culture)
    {
        var tokens = section.Tokens;
        var parts = FractionParts.Find(tokens)!.Value;
        bool mixed = tokens.Take(parts.Numerator).Any(token => token.Kind == TokenKind.Digits);
        var (whole, numer, denominator) = FractionValue(tokens, parts, magnitude);
        if (mixed && numer == denominator)
        {
            whole++;
            numer = 0;
        }
        double numerator = mixed ? numer : whole * denominator + numer;
        string first = numerator == 0 && mixed ? "" : Fixed(numerator, 0);
        string second = denominator.ToString(Invariant);
        bool hide = mixed && numerator == 0 && !tokens[parts.Numerator].Text.Contains('0');
        var output = new FormattedText();
        if (signed && (whole != 0 || numer != 0)) output.Text.Append(culture.NumberFormat.NegativeSign);
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (i == parts.Numerator)
                AppendDigits(output, token.Text, first, tail: false);
            else if (i == parts.Slash)
                output.Text.Append(hide ? ' ' : '/');
            else if (i == parts.Denominator)
            {
                if (parts.FixedDenominator > 0) output.Text.Append(hide ? new string(' ', second.Length) : second);
                else AppendDigits(output, token.Text, hide ? "" : second, tail: true);
                i = parts.AfterDenominator - 1;
            }
            else if (token.Kind == TokenKind.Digits)
                AppendDigits(output, token.Text, whole == 0 && !hide ? "" : Fixed(whole, 0), tail: false);
            else AppendLiteral(output, token, culture);
        }
        return output.Finish(section.Color);
    }

    private static (double Whole, long Numerator, long Denominator) FractionValue(Token[] tokens, FractionParts parts, double magnitude)
    {
        double whole = Math.Floor(magnitude);
        double fraction = magnitude - whole;
        long denominator = parts.FixedDenominator;
        if (denominator != 0)
            return (whole, (long)Math.Round(fraction * denominator, MidpointRounding.AwayFromZero), denominator);
        var approximation = ApproximateFraction(fraction, (long)Math.Pow(10, tokens[parts.Denominator].Text.Length) - 1);
        return (whole, approximation.Numerator, approximation.Denominator);
    }

    private static (long Numerator, long Denominator) ApproximateFraction(double value, long limit)
    {
        long firstNumerator = 0, firstDenominator = 1, numerator = 1, denominator = 0;
        double current = value;
        for (int step = 0; step < 64; step++)
        {
            double integral = Math.Floor(current);
            if (denominator > 0 && integral > (limit - firstDenominator) / denominator) break;
            long term = (long)integral;
            (firstNumerator, numerator) = (numerator, firstNumerator + term * numerator);
            (firstDenominator, denominator) = (denominator, firstDenominator + term * denominator);
            double remainder = current - integral;
            if (remainder < 1e-15) return (numerator, denominator);
            current = 1 / remainder;
        }
        long multiple = (limit - firstDenominator) / denominator;
        long nextNumerator = firstNumerator + multiple * numerator, nextDenominator = firstDenominator + multiple * denominator;
        return Math.Abs(value - (double)numerator / denominator) <= Math.Abs(value - (double)nextNumerator / nextDenominator)
            ? (numerator, denominator) : (nextNumerator, nextDenominator);
    }

    private readonly record struct FractionParts(int Numerator, int Slash, int Denominator, int AfterDenominator, int FixedDenominator)
    {
        internal static FractionParts? Find(ReadOnlySpan<Token> tokens)
        {
            for (int i = 1; i + 1 < tokens.Length; i++)
            {
                if (tokens[i].Kind != TokenKind.Slash || tokens[i - 1].Kind != TokenKind.Digits) continue;
                if (tokens[i + 1] is { Kind: TokenKind.Digits, Text.Length: <= 9 }) return new(i - 1, i, i + 1, i + 2, 0);
                if (tokens[i + 1].Kind != TokenKind.FixedDigit) continue;
                int j = i + 1, denominator = 0;
                while (j < tokens.Length && tokens[j].Kind is TokenKind.FixedDigit or TokenKind.Digits)
                {
                    var text = tokens[j].Text;
                    if (text.Any(character => !char.IsAsciiDigit(character)) ||
                        !int.TryParse(denominator.ToString(Invariant) + text, Invariant, out denominator))
                        return null;
                    j++;
                }
                return new(i - 1, i, i + 1, j, denominator);
            }
            return null;
        }
    }
}
