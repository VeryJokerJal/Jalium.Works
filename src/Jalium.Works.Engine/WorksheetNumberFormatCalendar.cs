using System.Globalization;

namespace Jalium.Works.Engine;

public static partial class WorksheetNumberFormatting
{
    private const int SecondsInDay = 86_400;

    private static int ClockFraction(ReadOnlySpan<Token> tokens)
    {
        for (int i = 2; i < tokens.Length; i++)
            if (tokens[i - 2].Kind is TokenKind.Second or TokenKind.ElapsedSecond && tokens[i - 1].Kind == TokenKind.Point &&
                tokens[i] is { Kind: TokenKind.Digits, Text.Length: <= 6 })
                return i;
        return -1;
    }

    private static WorksheetNumberPresentation PresentCalendar(Section section, double number, WorkbookDateSystem system,
        CultureInfo culture)
    {
        double magnitude = Math.Abs(number);
        if (number < 0 && system == WorkbookDateSystem.Excel1900 || magnitude >= long.MaxValue / (double)SecondsInDay - 1)
            return new("########", section.Color);
        // Round through seconds even for an hours/minutes display. A fractional second can carry into the next day.
        var tokens = section.Tokens.AsSpan();
        int fractionIndex = ClockFraction(tokens);
        int fractions = fractionIndex < 0 ? 0 : tokens[fractionIndex].Text.Length;
        int precision = (int)Math.Pow(10, fractions);
        double day = Math.Floor(magnitude);
        long rounded = section.UsesTime
            ? (long)Math.Round((magnitude - day) * SecondsInDay * precision, MidpointRounding.AwayFromZero) : 0;
        if (rounded == (long)SecondsInDay * precision)
        {
            day++;
            rounded = 0;
        }
        (int Year, int Month, int Day) date = default;
        if (section.UsesDate && !WorkbookCalendar.TryDateParts(day, system, out date))
            return new("########", section.Color);

        long seconds = rounded / precision;
        int hour = (int)(seconds / 3600), minute = (int)(seconds / 60) % 60, second = (int)seconds % 60;
        long elapsed = (long)day * SecondsInDay + seconds;
        var names = (section.Locale ?? culture).DateTimeFormat;
        bool twelveHour = section.Tokens.Any(item => item.Kind == TokenKind.AmPm);
        var result = new FormattedText();
        if (number < 0) result.Text.Append(culture.NumberFormat.NegativeSign);
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            int width = token.Text.Length;
            switch (token.Kind)
            {
                case TokenKind.Year:
                    AppendPadded(width <= 2 ? date.Year % 100 : date.Year, width <= 2 ? 2 : 4);
                    break;
                case TokenKind.Month when width <= 2:
                    AppendPadded(date.Month, width);
                    break;
                case TokenKind.Month:
                    string month = width == 3 ? names.GetAbbreviatedMonthName(date.Month) : names.GetMonthName(date.Month);
                    result.Text.Append(width == 5 ? StringInfo.GetNextTextElement(month) : month);
                    break;
                case TokenKind.Day when width <= 2:
                    AppendPadded(date.Day, width);
                    break;
                case TokenKind.Day:
                    var weekday = (DayOfWeek)((day + (system == WorkbookDateSystem.Excel1900 ? 6 : 5)) % 7);
                    result.Text.Append(width == 3 ? names.GetAbbreviatedDayName(weekday) : names.GetDayName(weekday));
                    break;
                case TokenKind.Hour: AppendPadded(twelveHour ? (hour + 11) % 12 + 1 : hour, width); break;
                case TokenKind.Minute: AppendPadded(minute, width); break;
                case TokenKind.Second: AppendPadded(second, width); break;
                case TokenKind.ElapsedHour: AppendPadded(elapsed / 3600, width); break;
                case TokenKind.ElapsedMinute: AppendPadded(elapsed / 60, width); break;
                case TokenKind.ElapsedSecond: AppendPadded(elapsed, width); break;
                case TokenKind.AmPm:
                    int slash = token.Text.IndexOf('/');
                    result.Text.Append(hour < 12 ? token.Text.AsSpan(0, slash) : token.Text.AsSpan(slash + 1));
                    break;
                case TokenKind.Point when i + 1 == fractionIndex:
                    result.Text.Append(culture.NumberFormat.NumberDecimalSeparator);
                    break;
                case TokenKind.Digits when i == fractionIndex:
                    string partial = (rounded % precision).ToString("D" + fractions.ToString(Invariant), Invariant).TrimEnd('0');
                    AppendDigits(result, token.Text, partial, tail: true);
                    break;
                default: AppendLiteral(result, token, culture); break;
            }
        }
        return result.Finish(section.Color);

        void AppendPadded(long value, int width) =>
            result.Text.Append(value.ToString(width == 1 ? "D" : "D" + width.ToString(Invariant), Invariant));
    }
}
