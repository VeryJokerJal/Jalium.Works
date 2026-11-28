using System.Globalization;

namespace Jalium.Works.Engine;

internal static class TextTableNumbers
{
    private const NumberStyles Styles = NumberStyles.Float | NumberStyles.AllowThousands |
        NumberStyles.AllowTrailingSign | NumberStyles.AllowParentheses | NumberStyles.AllowCurrencySymbol;

    internal static bool TryRead(string input, CultureInfo culture, out double value)
    {
        var text = input.AsSpan().Trim();
        return TryRead(text, culture.NumberFormat, out value) ||
            TryRead(text, NumberFormatInfo.InvariantInfo, out value);
    }

    private static bool TryRead(ReadOnlySpan<char> text, NumberFormatInfo format, out double value)
    {
        string symbol = format.PercentSymbol;
        bool percent = symbol.Length > 0 && text.EndsWith(symbol, StringComparison.Ordinal);
        if (percent) text = text[..^symbol.Length].TrimEnd();
        if (!double.TryParse(text, Styles, format, out value) || !double.IsFinite(value)) return false;
        if (percent) value /= 100;
        return true;
    }
}
