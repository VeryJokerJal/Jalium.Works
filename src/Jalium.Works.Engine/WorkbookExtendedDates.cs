using System.Globalization;
using System.Numerics;

namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private const int SaturdaySunday = 0b1100000;
        private const int EveryDay = 0b1111111;
        private static readonly FormulaValue CalendarValueError = FormulaValue.Error("#VALUE!");
        private static readonly FormulaValue CalendarNumberError = FormulaValue.Error("#NUM!");

        private bool IsExtendedDateFunction => Name is "DATEVALUE" or "TIMEVALUE" or "DAYS" or "DATEDIF" or "DAYS360" or
            "YEARFRAC" or "EDATE" or "EOMONTH" or "WORKDAY" or "WORKDAY.INTL" or "NETWORKDAYS" or "NETWORKDAYS.INTL";

        private int HolidayArgument => Name switch
        {
            "WORKDAY" or "NETWORKDAYS" => 2,
            "WORKDAY.INTL" or "NETWORKDAYS.INTL" => 3,
            _ => -1
        };

        private bool HasCalendarArrayArguments => IsExtendedDateFunction &&
            Arguments.Take(HolidayArgument < 0 ? Arguments.Count : HolidayArgument).Any(argument =>
                argument.MayReturnArray || argument is RangeExpression or StructuredTableReference or NameReference or
                Function { ReturnsReference: true });

        private ArrayResult ExtendedDates(Evaluation context, bool arrays)
        {
            int holidayArgument = HolidayArgument;
            (int minimum, int maximum) = Name switch
            {
                "DATEVALUE" or "TIMEVALUE" => (1, 1),
                "DATEDIF" => (3, 3),
                "YEARFRAC" or "DAYS360" => (2, 3),
                _ => (2, holidayArgument < 0 ? 2 : holidayArgument + 1)
            };
            if (Arguments.Count < minimum || Arguments.Count > maximum) return ArrayResult.One(CalendarValueError);

            int count = holidayArgument < 0 ? Arguments.Count : Math.Min(Arguments.Count, holidayArgument);
            var values = new ArrayResult[count];
            for (int i = 0; i < count; i++)
            {
                values[i] = arrays ? Arguments[i].EvaluateArray(context) : ArrayResult.One(Arguments[i].Evaluate(context));
                if (values[i].First is { Kind: FormulaValueKind.Error, Text: "#CYCLE!" or "#LIMIT!" }) return values[i];
            }

            bool implicitWeekend = holidayArgument != 3 || count < 3 || Arguments[2] is Literal { IsOmitted: true };
            HolidayCalendar? holidays = null;
            int rows = values.Max(item => item.Rows);
            int columns = values.Max(item => item.Columns);
            return rows == 1 && columns == 1 ? ArrayResult.One(At(0, 0)) : NewArray(context, rows, columns, At);

            FormulaValue At(int row, int column)
            {
                var first = ArrayAt(values[0], row, column);
                if (Name is "DATEVALUE" or "TIMEVALUE")
                {
                    if (first.Kind == FormulaValueKind.Error) return first;
                    return first is { Kind: FormulaValueKind.Text, Text: { } text } &&
                        ReadCalendarText(text, context, out int day, out double time)
                        ? FormulaValue.Numeric(Name == "DATEVALUE" ? day : time) : CalendarValueError;
                }

                bool allowLogical = Name is "DAYS" or "DATEDIF" or "DAYS360";
                bool monthShift = Name is "EDATE" or "EOMONTH";
                var error = ReadCalendarDay(first, context, allowLogical, out int start,
                    toolpak: holidayArgument >= 0, monthText: monthShift);
                if (error.Kind == FormulaValueKind.Error) return error;
                var second = ArrayAt(values[1], row, column);
                var third = count < 3 ? FormulaValue.Blank : ArrayAt(values[2], row, column);

                if (monthShift)
                {
                    if (second.Kind == FormulaValueKind.Error) return second;
                    if (second.Kind == FormulaValueKind.Boolean || !second.TryNumber(out double months)) return CalendarValueError;
                    var inputSystem = first.Kind == FormulaValueKind.Text ? WorkbookDateSystem.Excel1900 : context.DateSystem;
                    return ShiftCalendarMonth(start, months, inputSystem, context.DateSystem, Name == "EOMONTH");
                }

                if (holidayArgument >= 0)
                {
                    bool difference = Name is "NETWORKDAYS" or "NETWORKDAYS.INTL";
                    error = ReadWeekend(third, implicitWeekend, difference, out int weekend);
                    if (error.Kind == FormulaValueKind.Error) return error;
                    if (difference)
                    {
                        error = ReadCalendarDay(second, context, allowLogical: false, out int end, toolpak: true);
                        if (error.Kind == FormulaValueKind.Error) return error;
                        holidays ??= ReadHolidays(context, holidayArgument, count: true);
                        if (holidays.Error.Kind == FormulaValueKind.Error) return holidays.Error;
                        if (weekend == EveryDay) return FormulaValue.Numeric(0);
                        int signed = end >= start ? 1 : -1;
                        return FormulaValue.Numeric(signed * BusinessDays(Math.Min(start, end), Math.Max(start, end), weekend, holidays));
                    }

                    if (second.Kind == FormulaValueKind.Error) return second;
                    if (second.Kind == FormulaValueKind.Boolean || !second.TryNumber(out var workdays)) return CalendarValueError;
                    double offset = Math.Truncate(workdays);
                    if (offset == 0) return FormulaValue.Numeric(start);
                    if (weekend == EveryDay) return CalendarValueError;
                    holidays ??= ReadHolidays(context, holidayArgument, count: false);
                    if (holidays.Error.Kind == FormulaValueKind.Error) return holidays.Error;
                    return ShiftBusinessDays(start, offset, weekend, holidays, context.DateSystem);
                }

                error = ReadCalendarDay(second, context, allowLogical, out int finish);
                if (error.Kind == FormulaValueKind.Error) return error;
                if (third.Kind == FormulaValueKind.Error) return third;
                return Name == "DAYS" ? FormulaValue.Numeric(start - finish)
                    : DateDifference(start, finish, third, context.DateSystem,
                        first.Kind == FormulaValueKind.Text && !first.TryNumber(out _),
                        second.Kind == FormulaValueKind.Text && !second.TryNumber(out _));
            }
        }

        private static bool ReadCalendarText(string text, Evaluation context, out int day, out double time) =>
            WorkbookCalendar.TryParseFormulaDate(text, context.DateCulture, context.DateSystem, () => context.Time.Year,
                out day, out time);

        private static FormulaValue ReadCalendarDay(FormulaValue value, Evaluation context, bool allowLogical, out int day,
            bool toolpak = false, bool monthText = false)
        {
            day = 0;
            if (value.Kind == FormulaValueKind.Error) return value;
            if (!allowLogical && value.Kind == FormulaValueKind.Boolean) return CalendarValueError;
            bool text = value.Kind == FormulaValueKind.Text;
            if (!value.TryNumber(out double serial))
            {
                if (!text || value.Text is not { } content || !ReadCalendarText(content, context, out int parsed, out _))
                    return CalendarValueError;
                serial = parsed;
            }

            // The legacy date add-in interprets text serials in the 1900 system.
            var system = context.DateSystem;
            if (text && monthText) system = WorkbookDateSystem.Excel1900;
            if (text && toolpak && system == WorkbookDateSystem.Excel1904) serial -= 1462;
            if (!WorkbookCalendar.IsDateSerial(serial, system)) return CalendarNumberError;
            day = (int)serial;
            return default;
        }

        private static FormulaValue ReadWeekend(FormulaValue value, bool useDefault, bool count, out int mask)
        {
            mask = SaturdaySunday;
            if (useDefault) return default;
            if (value.Kind == FormulaValueKind.Text)
            {
                if (value.Text is not { Length: 7 } pattern) return CalendarValueError;
                mask = 0;
                for (int index = 0; index < pattern.Length; index++)
                {
                    if (pattern[index] is not ('0' or '1')) return CalendarValueError;
                    mask |= (pattern[index] - '0') << index;
                }
                return default;
            }
            if (!value.TryNumber(out double number)) return count ? CalendarValueError : CalendarNumberError;
            double code = Math.Truncate(number);
            if (code is >= 1 and <= 7)
            {
                int first = ((int)code + 4) % 7;
                mask = (1 << first) | (1 << ((first + 1) % 7));
            }
            else if (code is >= 11 and <= 17)
                mask = 1 << (((int)code - 5) % 7);
            else
                return CalendarNumberError;
            return default;
        }

        private HolidayCalendar ReadHolidays(Evaluation context, int argument, bool count)
        {
            var days = new HashSet<int>();
            int shift = context.DateSystem == WorkbookDateSystem.Excel1900 ? 5 : 4;
            foreach (var (value, fromRange) in Values(context, argument))
            {
                if (value.Kind == FormulaValueKind.Blank) continue;
                var error = ReadCalendarDay(value, context, allowLogical: false, out int day, toolpak: count != fromRange);
                if (error.Kind == FormulaValueKind.Error) return new(shift, [], error);
                days.Add(day);
            }
            return new(shift, days, default);
        }

        private static FormulaValue ShiftBusinessDays(int start, double offset, int weekend, HolidayCalendar holidays,
            WorkbookDateSystem system)
        {
            int direction = offset > 0 ? 1 : -1;
            int limit = direction > 0 ? WorkbookCalendar.DateSerial(DateOnly.MaxValue, system) - start : start;
            int low = 1, high = limit;
            double requested = Math.Abs(offset);
            if (limit <= 0 || requested > Along(limit)) return CalendarNumberError;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (Along(middle) < requested) low = middle + 1;
                else high = middle;
            }
            return FormulaValue.Numeric(start + direction * low);

            int Along(int distance) => direction > 0
                ? BusinessDays(start + 1, start + distance, weekend, holidays)
                : BusinessDays(start - distance, start - 1, weekend, holidays);
        }

        private static int BusinessDays(int start, int end, int weekend, HolidayCalendar holidays)
        {
            int length = end - start + 1;
            int working = length / 7 * (7 - BitOperations.PopCount((uint)weekend));
            int weekday = holidays.Weekday(start);
            for (int i = 0; i < length % 7; i++)
                if ((weekend & (1 << ((weekday + i) % 7))) == 0) working++;
            return working - holidays.Excluded(start, end, weekend);
        }

        private sealed class HolidayCalendar(int offset, IEnumerable<int> days, FormulaValue error)
        {
            private readonly int[][] _week = [.. Enumerable.Range(0, 7)
                .Select(day => days.Where(serial => (serial + offset) % 7 == day).Order().ToArray())];

            internal FormulaValue Error { get; } = error;
            internal int Weekday(int serial) => (serial + offset) % 7;

            internal int Excluded(int start, int end, int weekend)
            {
                int count = 0;
                for (int weekday = 0; weekday < _week.Length; weekday++)
                {
                    if ((weekend & (1 << weekday)) != 0 || _week[weekday].Length == 0) continue;
                    var dates = _week[weekday];
                    count += LowerBound(dates, end + 1) - LowerBound(dates, start);
                }
                return count;
            }

            private static int LowerBound(int[] days, int date)
            {
                int index = Array.BinarySearch(days, date);
                return index >= 0 ? index : ~index;
            }
        }
    }
}
