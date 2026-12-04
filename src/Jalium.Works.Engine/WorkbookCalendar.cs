using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

public enum WorkbookDateSystem { Excel1900, Excel1904 }

public sealed record SetWorkbookDateSystem(WorkbookDateSystem System) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        if (!Enum.IsDefined(System))
            throw new ArgumentOutOfRangeException(nameof(System), "工作簿的日期系统无效。");
        return workbook.DateSystem == System ? workbook : workbook with { DateSystem = System };
    }
}

/// <summary>Converts spreadsheet date and time values while retaining their serial number representation.</summary>
public static partial class WorkbookCalendar
{
    private static readonly DateOnly Epoch1900 = new(1899, 12, 31);
    private static readonly DateOnly Epoch1904 = new(1904, 1, 1);
    private static readonly DateOnly AfterLeapDay = new(1900, 3, 1);
    private const int SecondsPerDay = 24 * 60 * 60;

    public static bool TryGetSerial(DateOnly date, TimeOnly time, WorkbookDateSystem system, out double serial)
    {
        serial = 0;
        if (!Enum.IsDefined(system) || date < (system == WorkbookDateSystem.Excel1904 ? Epoch1904 : Epoch1900.AddDays(1)))
            return false;
        int day = DateSerial(date, system);
        serial = Math.Min(day + time.Ticks / (double)TimeSpan.TicksPerDay, Math.BitDecrement(day + 1d));
        return true;
    }

    public static bool TryConvertSerial(double serial, WorkbookDateSystem source, WorkbookDateSystem destination, out double converted)
    {
        converted = 0;
        if (!Enum.IsDefined(source) || !Enum.IsDefined(destination) || !IsDateSerial(serial, source))
            return false;
        if (source == destination)
        {
            converted = serial;
            return true;
        }
        int whole = (int)serial;
        if (source == WorkbookDateSystem.Excel1900 && whole < 1462)
            return false;
        int day = whole + (destination == WorkbookDateSystem.Excel1900 ? 1462 : -1462);
        converted = Math.Min(day + (serial - whole), Math.BitDecrement(day + 1d));
        return true;
    }

    public static bool TryParseInput(string text, CellNumberFormat format, WorkbookDateSystem system, CultureInfo culture, out double serial)
    {
        serial = 0;
        if (format is not (CellNumberFormat.Date or CellNumberFormat.Time or CellNumberFormat.DateTime) ||
            !Enum.IsDefined(system) || string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (format == CellNumberFormat.Time)
        {
            if (!TimeOnly.TryParse(text, culture, DateTimeStyles.AllowWhiteSpaces, out var time)) return false;
            serial = time.Ticks / (double)TimeSpan.TicksPerDay;
            return true;
        }
        if (format == CellNumberFormat.Date &&
            (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
             DateOnly.TryParse(text, culture, DateTimeStyles.AllowWhiteSpaces, out date)))
            return TryGetSerial(date, default, system, out serial);
        if (format == CellNumberFormat.DateTime &&
            (DateTime.TryParse(text, culture, DateTimeStyles.NoCurrentDateDefault | DateTimeStyles.AllowWhiteSpaces,
                 out var timestamp) ||
             DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault | DateTimeStyles.AllowWhiteSpaces, out timestamp)) &&
            timestamp.Kind == DateTimeKind.Unspecified)
            return TryGetSerial(DateOnly.FromDateTime(timestamp), TimeOnly.FromDateTime(timestamp), system, out serial);
        if (system != WorkbookDateSystem.Excel1900 || text.Length < 10 || text[..10] is not ("1900-01-00" or "1900-02-29"))
            return false;
        serial = text.StartsWith("1900-02", StringComparison.Ordinal) ? 60 : 0;
        if (text.Length == 10) return true;
        if (format != CellNumberFormat.DateTime || text[10] is not (' ' or 'T') || !TimeOnly.TryParse(text.AsSpan(11), culture, out var clock))
            return false;
        serial += clock.Ticks / (double)TimeSpan.TicksPerDay;
        return true;
    }

    internal static bool IsDateSerial(double serial, WorkbookDateSystem system)
        => serial >= 0 && serial < DateSerial(DateOnly.MaxValue, system) + 1;

    internal static bool TryDate(double year, double month, double day, WorkbookDateSystem system, out double serial)
    {
        serial = 0;
        if (!Truncate(year, out int y) || !Truncate(month, out int m) || !Truncate(day, out int d) || y is < 0 or > 9999)
            return false;
        if (y < 1900) y += 1900;
        long monthIndex = (y - 1) * 12L + m - 1;
        if (monthIndex is < 0 or >= 9999 * 12) return false;
        serial = DateSerial(new DateOnly((int)(monthIndex / 12) + 1, (int)(monthIndex % 12) + 1, 1), system) + d - 1;
        return IsDateSerial(serial, system);
    }

    internal static bool TryTime(double hour, double minute, double second, out double serial)
    {
        serial = 0;
        if (!Truncate(hour, out int h) || !Truncate(minute, out int m) || !Truncate(second, out int s) ||
            h is < -32767 or > 32767 || m is < -32767 or > 32767 || s is < -32767 or > 32767)
            return false;
        int seconds = h * 3600 + m * 60 + s;
        if (seconds < 0) return false;
        serial = (seconds % SecondsPerDay) / (double)SecondsPerDay;
        return true;
    }

    internal static bool TryDateParts(double serial, WorkbookDateSystem system, out (int Year, int Month, int Day) parts)
    {
        parts = default;
        if (!IsDateSerial(serial, system)) return false;
        int whole = (int)serial;
        if (system == WorkbookDateSystem.Excel1900 && whole is 0 or 60)
        {
            parts = whole == 0 ? (1900, 1, 0) : (1900, 2, 29);
            return true;
        }
        var date = system == WorkbookDateSystem.Excel1904 ? Epoch1904.AddDays(whole)
            : Epoch1900.AddDays(whole > 60 ? whole - 1 : whole);
        parts = (date.Year, date.Month, date.Day);
        return true;
    }

    internal static int RoundedSeconds(double serial)
        => (int)Math.Round((serial - Math.Floor(serial)) * SecondsPerDay, MidpointRounding.AwayFromZero);

    internal static string Format(double serial, CellNumberFormat format, WorkbookDateSystem system)
    {
        bool negative = serial < 0;
        double magnitude = Math.Abs(serial);
        if (!double.IsFinite(magnitude) || negative && system == WorkbookDateSystem.Excel1900)
            return "########";
        int seconds = RoundedSeconds(magnitude);
        string sign = negative ? "-" : "";
        string time = format == CellNumberFormat.Date ? "" :
            TimeOnly.FromTimeSpan(TimeSpan.FromSeconds(seconds % SecondsPerDay)).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        if (format == CellNumberFormat.Time) return sign + time;
        double day = Math.Floor(magnitude) + (format == CellNumberFormat.DateTime && seconds == SecondsPerDay ? 1 : 0);
        if (!TryDateParts(day, system, out var parts)) return "########";
        string date = string.Create(CultureInfo.InvariantCulture, $"{sign}{parts.Year:D4}-{parts.Month:D2}-{parts.Day:D2}");
        return format == CellNumberFormat.Date ? date : date + " " + time;
    }

    private static bool Truncate(double number, out int integer)
    {
        double value = Math.Truncate(number);
        integer = value is >= int.MinValue and <= int.MaxValue ? (int)value : 0;
        return value is >= int.MinValue and <= int.MaxValue;
    }

    internal static int DateSerial(DateOnly date, WorkbookDateSystem system)
        => system == WorkbookDateSystem.Excel1904 ? date.DayNumber - Epoch1904.DayNumber
            : date.DayNumber - Epoch1900.DayNumber + (date >= AfterLeapDay ? 1 : 0);
}
