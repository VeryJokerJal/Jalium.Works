using System.Globalization;

namespace Jalium.Works.Engine;

public static partial class WorksheetNumberFormatting
{
    private enum TokenKind
    {
        Literal, Digits, FixedDigit, Point, Comma, Percent, Slash, Text, General, Exponent, Pad, Fill,
        Year, Month, Minute, Day, Hour, Second, AmPm, ElapsedHour, ElapsedMinute, ElapsedSecond
    }

    private enum SectionKind { Literal, Decimal, Scientific, Fraction, Calendar, General, Text }

    private readonly record struct Token(TokenKind Kind, string Text);
    private readonly record struct Condition(string Operator, double Limit)
    {
        internal bool ImpliesNegative => Operator == "<" && Limit <= 0 || (Operator is "<=" or "=" && Limit < 0);
        internal bool Matches(double value) => Operator switch
        {
            "<" => value < Limit, ">" => value > Limit, "<=" => value <= Limit, ">=" => value >= Limit,
            "<>" => value != Limit, _ => value == Limit
        };
    }

    private sealed record Section(Token[] Tokens, Condition? Condition, CultureInfo? Locale, string? Color, SectionKind Kind,
        bool UsesDate, bool UsesTime);

    private sealed record Format(Section[] Sections, int NumericSections, bool HasConditions, bool Supported = true)
    {
        internal static Format Unsupported { get; } = new([], 0, false, false);
    }

    private static Format Parse(string code)
    {
        var sections = new List<Section>(4);
        int cursor = 0;
        do
        {
            if (sections.Count == 4 || ParseSection(code, ref cursor) is not { } section) return Format.Unsupported;
            sections.Add(section);
            if (cursor == code.Length) break;
            cursor++;
        }
        while (true);

        int numeric = sections.Count == 4 || sections[^1].Kind == SectionKind.Text ? sections.Count - 1 : sections.Count;
        if (sections.Take(numeric).Any(section => section.Kind == SectionKind.Text) ||
            numeric < sections.Count && sections[^1].Kind is not (SectionKind.Text or SectionKind.Literal) ||
            sections.Skip(2).Any(section => section.Condition.HasValue))
            return Format.Unsupported;
        return new([.. sections], numeric, sections.Any(section => section.Condition.HasValue));
    }

    private static Section? ParseSection(string code, ref int cursor)
    {
        var tokens = new List<Token>();
        Condition? condition = null;
        CultureInfo? locale = null;
        string? color = null;
        bool filled = false;
        while (cursor < code.Length && code[cursor] != ';')
        {
            char symbol = code[cursor];
            if (symbol == '"')
            {
                int end = code.IndexOf('"', ++cursor);
                if (end < 0) return null;
                tokens.Add(new(TokenKind.Literal, code[cursor..end]));
                cursor = end + 1;
                continue;
            }
            if (symbol is '\\' or '_' or '*')
            {
                if (++cursor >= code.Length || symbol == '*' && filled) return null;
                int length = char.IsHighSurrogate(code[cursor]) && cursor + 1 < code.Length ? 2 : 1;
                tokens.Add(new(symbol == '_' ? TokenKind.Pad : symbol == '*' ? TokenKind.Fill : TokenKind.Literal,
                    code.Substring(cursor, length)));
                filled |= symbol == '*';
                cursor += length;
                continue;
            }
            if (symbol == '[')
            {
                int end = code.IndexOf(']', ++cursor);
                if (end < 0) return null;
                string directive = code[cursor..end];
                cursor = end + 1;
                if (directive.StartsWith('$'))
                {
                    if (!ApplyLocale(directive, out locale, out var currency)) return null;
                    if (currency.Length > 0) tokens.Add(new(TokenKind.Literal, currency));
                }
                else if (ReadCondition(directive) is { } comparison && condition is null) condition = comparison;
                else if (ReadColor(directive) is { } outline && color is null) color = outline;
                else if (directive.ToLowerInvariant() is "h" or "hh" or "m" or "mm" or "s" or "ss")
                    tokens.Add(new(char.ToLowerInvariant(directive[0]) switch
                    {
                        'h' => TokenKind.ElapsedHour, 'm' => TokenKind.ElapsedMinute, _ => TokenKind.ElapsedSecond
                    }, directive));
                else return null;
                continue;
            }

            var remainder = code.AsSpan(cursor);
            var token = ReadToken(remainder);
            if (token is null) return null;
            var item = token.Value;
            tokens.Add(item);
            cursor += item.Text.Length;
        }

        var items = tokens.ToArray();
        for (int i = 0; i < items.Length; i++)
        {
            if (items[i] is not { Kind: TokenKind.Month, Text.Length: <= 2 }) continue;
            int previous = i == 0 ? -1 : Array.FindLastIndex(items, i - 1, i, item => IsCalendar(item.Kind));
            int next = Array.FindIndex(items, i + 1, item => IsCalendar(item.Kind));
            if (previous >= 0 && items[previous].Kind is TokenKind.Hour or TokenKind.ElapsedHour ||
                next >= 0 && items[next].Kind is TokenKind.Second or TokenKind.ElapsedSecond)
                items[i] = items[i] with { Kind = TokenKind.Minute };
        }
        bool date = items.Any(item => item.Kind is TokenKind.Year or TokenKind.Month or TokenKind.Day);
        bool time = items.Any(item => item.Kind is >= TokenKind.Minute and <= TokenKind.ElapsedSecond && item.Kind != TokenKind.Day);
        var kind = items.Any(item => item.Kind == TokenKind.Text) ? SectionKind.Text
            : date || time ? SectionKind.Calendar
            : items.Any(item => item.Kind == TokenKind.General) ? SectionKind.General
            : items.Any(item => item.Kind == TokenKind.Exponent) ? SectionKind.Scientific
            : FractionParts.Find(items) is not null ? SectionKind.Fraction
            : items.Any(item => item.Kind == TokenKind.Digits) ? SectionKind.Decimal : SectionKind.Literal;

        if (kind == SectionKind.Text && (date || time || items.Any(item => item.Kind is TokenKind.Digits or TokenKind.General)) ||
            kind == SectionKind.Calendar && items.Any(item => item.Kind is TokenKind.General or TokenKind.Exponent or TokenKind.Percent) ||
            kind is SectionKind.Decimal or SectionKind.Scientific && items.Count(item => item.Kind == TokenKind.Point) > 1 ||
            kind == SectionKind.Scientific && (items.Count(item => item.Kind == TokenKind.Exponent) > 1 ||
                Array.FindIndex(items, item => item.Kind == TokenKind.Digits) > Array.FindIndex(items, item => item.Kind == TokenKind.Exponent)) ||
            kind == SectionKind.General && items.Any(item => item.Kind == TokenKind.Digits))
            return null;
        if (kind == SectionKind.Calendar && items.Length > 0)
        {
            int clockDigits = ClockFraction(items);
            for (int i = 0; i < items.Length; i++)
                if (items[i].Kind == TokenKind.Digits && i != clockDigits) return null;
        }
        return new(items, condition, locale, color, kind, date, time);
    }

    private static bool IsCalendar(TokenKind kind) => kind is >= TokenKind.Year and <= TokenKind.ElapsedSecond;

    private static Token? ReadToken(ReadOnlySpan<char> value)
    {
        char symbol = value[0];
        if (symbol is '0' or '#' or '?')
        {
            int length = 1;
            while (length < value.Length && value[length] is '0' or '#' or '?') length++;
            return new(TokenKind.Digits, value[..length].ToString());
        }
        if (symbol is >= '1' and <= '9') return new(TokenKind.FixedDigit, symbol.ToString());
        if (symbol is 'a' or 'A')
        {
            if (value.StartsWith("AM/PM", StringComparison.OrdinalIgnoreCase)) return new(TokenKind.AmPm, value[..5].ToString());
            if (value.StartsWith("A/P", StringComparison.OrdinalIgnoreCase)) return new(TokenKind.AmPm, value[..3].ToString());
        }
        if (value.StartsWith("General", StringComparison.OrdinalIgnoreCase)) return new(TokenKind.General, value[..7].ToString());
        if (symbol is 'E' or 'e' && value.Length > 2 && value[1] is '+' or '-' && value[2] is '0' or '#' or '?')
            return new(TokenKind.Exponent, value[..2].ToString());
        char lower = char.ToLowerInvariant(symbol);
        if (lower is 'y' or 'm' or 'd' or 'h' or 's')
        {
            int length = 1;
            while (length < value.Length && char.ToLowerInvariant(value[length]) == lower) length++;
            if (length > (lower == 'm' ? 5 : lower is 'h' or 's' ? 2 : 4)) return null;
            return new(lower switch
            {
                'y' => TokenKind.Year, 'm' => TokenKind.Month, 'd' => TokenKind.Day, 'h' => TokenKind.Hour, _ => TokenKind.Second
            }, value[..length].ToString());
        }
        if (char.IsAsciiLetter(symbol) || symbol is '[' or ']' || char.IsControl(symbol)) return null;
        return new(symbol switch
        {
            '.' => TokenKind.Point, ',' => TokenKind.Comma, '%' => TokenKind.Percent, '/' => TokenKind.Slash,
            '@' => TokenKind.Text, _ => TokenKind.Literal
        }, value[..(char.IsHighSurrogate(symbol) && value.Length > 1 ? 2 : 1)].ToString());
    }

    private static Condition? ReadCondition(string directive)
    {
        if (directive.Length < 2 || directive[0] is not ('=' or '<' or '>')) return null;
        int width = directive.StartsWith("<>") || directive.StartsWith("<=") || directive.StartsWith(">=") ? 2 : 1;
        return double.TryParse(directive.AsSpan(width), NumberStyles.Float, Invariant, out double limit) && double.IsFinite(limit)
            ? new(directive[..width], limit) : null;
    }

    private static string? ReadColor(string value)
    {
        if (value.StartsWith("color", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(value.AsSpan(5), NumberStyles.None, Invariant, out int index) && index is >= 1 and <= 56)
            return OpenXmlFormat.DefaultIndexedWorkbookColor(index + 7);
        return value.ToLowerInvariant() switch
        {
            "black" => "#000000", "white" => "#FFFFFF", "red" => "#FF0000", "green" => "#00FF00",
            "blue" => "#0000FF", "yellow" => "#FFFF00", "magenta" => "#FF00FF", "cyan" => "#00FFFF", _ => null
        };
    }

    private static bool ApplyLocale(string directive, out CultureInfo? locale, out string currency)
    {
        locale = null;
        int separator = directive.IndexOf('-', 1);
        currency = separator < 0 ? directive[1..] : directive[1..separator];
        if (separator < 0) return currency.Length > 0;
        string culture = directive[(separator + 1)..];
        if (culture.Length == 0) return false;
        try
        {
            if (int.TryParse(culture, NumberStyles.AllowHexSpecifier, Invariant, out int lcid))
            {
                if (lcid is 0 or 0xF400 or 0xF800) return true;
                locale = CultureInfo.GetCultureInfo(lcid);
            }
            else locale = CultureInfo.GetCultureInfo(culture);
            return true;
        }
        catch (CultureNotFoundException) { return false; }
    }
}
