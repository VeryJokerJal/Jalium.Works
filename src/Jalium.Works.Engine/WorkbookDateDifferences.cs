namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed partial record Function
    {
        private static FormulaValue ShiftCalendarMonth(int serial, double months, WorkbookDateSystem inputSystem,
            WorkbookDateSystem outputSystem, bool monthEnd)
        {
            if (!WorkbookCalendar.TryDateParts(serial, inputSystem, out var date)) return CalendarNumberError;
            if (inputSystem == WorkbookDateSystem.Excel1900 && serial == 0 && !monthEnd)
            {
                if (Math.Truncate(months) == 0) return outputSystem == WorkbookDateSystem.Excel1900
                    ? FormulaValue.Numeric(0) : FormulaValue.Numeric(-1462);
                date = (1899, 12, 31);
            }
            double index = (date.Year - 1) * 12 + date.Month - 1 + Math.Truncate(months);
            if (!(index >= (1900 - 1) * 12 && index < 9999 * 12)) return CalendarNumberError;
            int targetYear = (int)index / 12 + 1, targetMonth = (int)index % 12 + 1;
            int last = DateTime.DaysInMonth(targetYear, targetMonth);
            int targetDay = monthEnd ? last : Math.Min(date.Day, last);
            int absolute = WorkbookCalendar.DateSerial(new DateOnly(targetYear, targetMonth, targetDay), WorkbookDateSystem.Excel1900);
            return FormulaValue.Numeric(outputSystem == WorkbookDateSystem.Excel1900 ? absolute : absolute - 1462);
        }

        private FormulaValue DateDifference(int start, int end, FormulaValue option, WorkbookDateSystem system,
            bool startDateText, bool endDateText)
        {
            if (Name == "YEARFRAC")
            {
                if (option.Kind == FormulaValueKind.Boolean || !option.TryNumber(out double number)) return CalendarValueError;
                double basis = Math.Truncate(number);
                if (!(basis >= 0 && basis <= 4)) return CalendarNumberError;
                if (start > end)
                {
                    (start, end) = (end, start);
                    (startDateText, endDateText) = (endDateText, startDateText);
                }
                return FormulaValue.Numeric(FractionOfYear(start, end, (int)basis, system, startDateText, endDateText));
            }

            _ = WorkbookCalendar.TryDateParts(start, system, out var first);
            _ = WorkbookCalendar.TryDateParts(end, system, out var last);
            if (Name == "DAYS360")
            {
                if (!option.TryNumber(out double method))
                {
                    if (!bool.TryParse(option.Text, out bool european)) return CalendarValueError;
                    method = european ? 1 : 0;
                }

                int firstDay = first.Day, lastDay = last.Day;
                if (method != 0) (firstDay, lastDay) = (Math.Min(30, firstDay), Math.Min(30, lastDay));
                else
                {
                    if (firstDay == 31 || first.Month == 2 && firstDay == CalendarMonthLength(first.Year, 2, system)) firstDay = 30;
                    if (lastDay == 31 && firstDay >= 30) lastDay = 30;
                }
                return FormulaValue.Numeric(ThirtyDayDifference(first, last, firstDay, lastDay));
            }

            if (start > end) return CalendarNumberError;
            if (option.Text is not { } unit) return CalendarNumberError;
            int months = (last.Year - first.Year) * 12 + last.Month - first.Month - (last.Day < first.Day ? 1 : 0);
            return unit.ToUpperInvariant() switch
            {
                "D" => FormulaValue.Numeric(end - start),
                "M" => FormulaValue.Numeric(months),
                "Y" => FormulaValue.Numeric(months / 12),
                "YM" => FormulaValue.Numeric(months % 12),
                "MD" => FormulaValue.Numeric(last.Day - first.Day + (last.Day < first.Day
                    ? CalendarMonthLength(last.Month == 1 ? last.Year - 1 : last.Year, last.Month == 1 ? 12 : last.Month - 1, system) : 0)),
                "YD" => FormulaValue.Numeric(DaysWithinYear(first, last, start, system)),
                _ => CalendarNumberError
            };
        }

        private static int DaysWithinYear((int Year, int Month, int Day) first, (int Year, int Month, int Day) last,
            int start, WorkbookDateSystem system)
        {
            bool wraps = (last.Month, last.Day).CompareTo((first.Month, first.Day)) < 0;
            int year = first.Year + (wraps ? 1 : 0);
            int firstOfMonth = WorkbookCalendar.DateSerial(new DateOnly(year, last.Month, 1), system);
            int leapAdjustment = !wraps && (first.Month, first.Day) == (2, 29) &&
                CalendarMonthLength(last.Year, 2, system) == 28 ? 1 : 0;
            return firstOfMonth + last.Day - 1 - start - leapAdjustment;
        }

        private static int CalendarMonthLength(int year, int month, WorkbookDateSystem system) =>
            system == WorkbookDateSystem.Excel1900 && year == 1900 && month == 2 ? 29 : DateTime.DaysInMonth(year, month);

        private static int ThirtyDayDifference((int Year, int Month, int Day) first, (int Year, int Month, int Day) last,
            int firstDay, int lastDay)
            => (last.Year - first.Year) * 360 + (last.Month - first.Month) * 30 + lastDay - firstDay;

        private static double FractionOfYear(int start, int end, int basis, WorkbookDateSystem system, bool startDateText, bool endDateText)
        {
            if (basis == 2) return (end - start) / 360.0;
            if (basis == 3) return (end - start) / 365.0;
            // Excel's 1904 YEARFRAC advances numeric calendar parts by one day.
            bool alternative = system == WorkbookDateSystem.Excel1904;
            int firstDayShift = alternative && !startDateText ? 1 : 0;
            int lastDayShift = alternative && !endDateText ? 1 : 0;
            if (!WorkbookCalendar.TryDateParts(start + firstDayShift, system, out var first) ||
                !WorkbookCalendar.TryDateParts(end + lastDayShift, system, out var last)) return double.NaN;
            if (basis == 1) return (end - start) / ActualYearLength(first, last);

            int firstDay = Math.Min(30, first.Day), lastDay = last.Day;
            if (basis == 4 || first.Day >= 30)
                lastDay = Math.Min(30, lastDay);
            if (basis == 0 && IsFebruaryEnd(first))
            {
                firstDay = 30;
                if (IsFebruaryEnd(last)) lastDay = 30;
            }
            return ThirtyDayDifference(first, last, firstDay, lastDay) / 360.0;
        }

        private static bool IsFebruaryEnd((int Year, int Month, int Day) date) =>
            date.Month == 2 && date.Day == DateTime.DaysInMonth(date.Year, date.Month);

        private static double ActualYearLength((int Year, int Month, int Day) first, (int Year, int Month, int Day) last)
        {
            if (first.Year == last.Year) return DateTime.IsLeapYear(first.Year) ? 366 : 365;
            if (last.Year == first.Year + 1 && (last.Month, last.Day).CompareTo((first.Month, first.Day)) <= 0)
            {
                bool leap = DateTime.IsLeapYear(first.Year) && (first.Month, first.Day).CompareTo((2, 29)) <= 0 ||
                    DateTime.IsLeapYear(last.Year) && (last.Month, last.Day).CompareTo((2, 29)) >= 0;
                return leap ? 366 : 365;
            }

            int years = last.Year - first.Year + 1;
            int leapYears = LeapYearsThrough(last.Year) - LeapYearsThrough(first.Year - 1);
            return 365 + leapYears / (double)years;

            static int LeapYearsThrough(int year) => year / 4 - year / 100 + year / 400;
        }
    }
}
