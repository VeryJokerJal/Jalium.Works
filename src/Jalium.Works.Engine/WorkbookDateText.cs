using System.Globalization;

namespace Jalium.Works.Engine;

public static partial class WorkbookCalendar
{
    internal static bool TryParseFormulaDate(string text, CultureInfo culture, WorkbookDateSystem system,
        Func<int> currentYear, out int day, out double time)
    {
        day = 0;
        time = 0;
        text = text.Trim();
        if (text.Length == 0 || text.All(char.IsAsciiDigit) ||
            text.Length > 10 && text[4] == '-' && text[7] == '-' && text[10] is 'T' or 't')
            return false;

        if (TryFormulaTime(text.AsSpan(), culture, out time)) return true;

        Span<int> parts = stackalloc int[3];
        Span<int> widths = stackalloc int[3];
        int count = ReadDateParts(text.AsSpan(), parts, widths, out int tail);
        if (count >= 2)
        {
            var clock = text.AsSpan(tail).Trim();
            if (!clock.IsEmpty && !TryFormulaTime(clock, culture, out time)) return false;

            string pattern = culture.DateTimeFormat.ShortDatePattern;
            bool monthFirst = pattern.IndexOf('M') < pattern.IndexOf('d');
            bool yearFirst = pattern.IndexOf('y') < Math.Min(pattern.IndexOf('M'), pattern.IndexOf('d'));
            int year, month, date;
            if (count == 3)
            {
                if (widths[0] >= 3 || widths[2] < 3 && yearFirst)
                    (year, month, date) = (parts[0], parts[1], parts[2]);
                else
                    (year, month, date) = (parts[2], parts[monthFirst ? 0 : 1], parts[monthFirst ? 1 : 0]);
            }
            else if (widths[0] >= 3 || parts[0] > 31)
                (year, month, date) = (parts[0], parts[1], 1);
            else if (widths[1] >= 3 || parts[1] > 31)
                (year, month, date) = (parts[1], parts[0], 1);
            else
                (year, month, date) = (currentYear(), parts[monthFirst ? 0 : 1], parts[monthFirst ? 1 : 0]);
            if (year < 100) year = culture.DateTimeFormat.Calendar.ToFourDigitYear(year);
            return TryFormulaDay(year, month, date, system, out day);
        }

        int hourStart = text.IndexOf(':');
        if (hourStart >= 0)
        {
            while (hourStart > 0 && char.IsAsciiDigit(text[hourStart - 1])) hourStart--;
            if (hourStart == 0 || !char.IsWhiteSpace(text[hourStart - 1]) ||
                !TryFormulaTime(text.AsSpan(hourStart), culture, out time)) return false;
            text = text[..hourStart].TrimEnd();
        }
        if (!text.Any(char.IsAsciiDigit)) return false;
        if (!HasNamedDateYear(text.AsSpan())) text += " " + currentYear().ToString(CultureInfo.InvariantCulture);

        const DateTimeStyles styles = DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.NoCurrentDateDefault;
        if (!DateTime.TryParse(text, culture, styles, out var stamp) &&
            !DateTime.TryParse(text, CultureInfo.InvariantCulture, styles, out stamp))
            return false;
        return stamp.Kind == DateTimeKind.Unspecified && TryFormulaDay(stamp.Year, stamp.Month, stamp.Day, system, out day);
    }

    private static int ReadDateParts(ReadOnlySpan<char> text, Span<int> parts, Span<int> widths, out int tail)
    {
        int offset = 0, count = 0;
        while (count < parts.Length)
        {
            int start = offset;
            while (offset < text.Length && char.IsAsciiDigit(text[offset])) offset++;
            if (offset == start || offset - start > 4 ||
                !int.TryParse(text[start..offset], NumberStyles.None, CultureInfo.InvariantCulture, out parts[count]))
                break;
            widths[count++] = offset - start;
            if (offset == text.Length || char.IsWhiteSpace(text[offset])) break;
            if (text[offset] is not ('/' or '-' or '.'))
            {
                tail = 0;
                return 0;
            }
            offset++;
        }
        tail = offset;
        return offset == text.Length || char.IsWhiteSpace(text[offset]) ? count : 0;
    }

    private static bool HasNamedDateYear(ReadOnlySpan<char> text)
    {
        int digits = 0, groups = 0;
        foreach (char character in text)
        {
            if (char.IsAsciiDigit(character))
            {
                if (++digits == 1) groups++;
                if (digits >= 3 || groups >= 2) return true;
            }
            else
                digits = 0;
        }
        return false;
    }

    private static bool TryFormulaTime(ReadOnlySpan<char> text, CultureInfo culture, out double value)
    {
        value = 0;
        bool afternoon = text.EndsWith("PM", StringComparison.OrdinalIgnoreCase);
        bool meridiem = afternoon || text.EndsWith("AM", StringComparison.OrdinalIgnoreCase);
        if (meridiem)
        {
            if (text.Length < 4 || !char.IsWhiteSpace(text[^3])) return false;
            text = text[..^2].TrimEnd();
        }

        var clockText = text;
        foreach (string designator in new[] { culture.DateTimeFormat.AMDesignator, culture.DateTimeFormat.PMDesignator })
            if (designator.Length != 0 && clockText.StartsWith(designator, StringComparison.OrdinalIgnoreCase))
                clockText = clockText[designator.Length..].TrimStart();
        int separator = clockText.IndexOf(':');
        ReadOnlySpan<char> hourText = separator < 0 ? clockText : clockText[..separator];
        if (!meridiem && int.TryParse(hourText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
            TimeOnly.TryParse(text, culture, DateTimeStyles.AllowWhiteSpaces, out var clock))
        {
            value = clock.Ticks / (double)TimeSpan.TicksPerDay;
            return true;
        }

        Span<Range> fields = stackalloc Range[3];
        int length = text.Split(fields, ':', StringSplitOptions.TrimEntries);
        if (length > 1 || meridiem)
        {
            Span<int> numbers = stackalloc int[3];
            numbers.Clear();
            for (int index = 0; index < length; index++)
                if (!int.TryParse(text[fields[index]], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[index]))
                    return false;
            if (meridiem)
            {
                if (numbers[0] > 12) return false;
                numbers[0] = numbers[0] % 12 + (afternoon ? 12 : 0);
            }
            return TryTime(numbers[0], numbers[1], numbers[2], out value);
        }
        return false;
    }

    private static bool TryFormulaDay(int year, int month, int date, WorkbookDateSystem system, out int day)
    {
        day = 0;
        if (system == WorkbookDateSystem.Excel1900 && (year, month, date) == (1900, 2, 29))
        {
            day = 60;
            return true;
        }
        if (year is < 1900 or > 9999 || month is < 1 or > 12 ||
            date < 1 || date > DateTime.DaysInMonth(year, month))
            return false;
        day = DateSerial(new DateOnly(year, month, date), system);
        return day >= 0;
    }
}
