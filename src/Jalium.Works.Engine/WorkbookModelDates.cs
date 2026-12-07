using System.Globalization;

namespace Jalium.Works.Engine;

internal sealed partial class WorkbookModelEvaluation
{
    private IEnumerable<int> EvaluateDates(ModelDateSelection expression, WorkbookModelRow? row)
    {
        var field = expression.Source.Columns[0];
        var calendar = runtime.Calendar(field);
        switch (expression.Kind)
        {
            case ModelDateFunction.DatesBetween:
                var first = CalendarDate(Evaluate(expression.Arguments[0], row)) ?? DateTime.MinValue;
                var last = CalendarDate(Evaluate(expression.Arguments[1], row)) ?? DateTime.MaxValue;
                return calendar.Where(day => day.Date >= first && day.Date <= last).Select(day => day.Row);
            case ModelDateFunction.DatesInPeriod:
                var start = CalendarDate(Evaluate(expression.Arguments[0], row));
                if (start is not { } anchor) return [];
                int intervals = CalendarOffset(Evaluate(expression.Arguments[1], row));
                var shifted = ShiftDate(anchor, intervals, expression.Interval);
                return calendar.Where(day => intervals < 0 ? day.Date > shifted && day.Date <= anchor :
                    day.Date >= anchor && day.Date < shifted).Select(day => day.Row);
        }

        // Date-column time functions read the visible dates after the implicit row transition.
        var scope = row is null ? filters : InContext([], row).Context;
        var selected = scope.Rows(field.TableId).Select(index => runtime.Read(field, index))
            .Where(value => !value.IsBlank).Select(value => value.GetDateTime()).Distinct().Order().ToArray();
        if (selected.Length == 0) return [];
        var end = selected[^1];
        if (expression.Kind is ModelDateFunction.DateAdd or ModelDateFunction.SamePeriodLastYear)
        {
            int offset = expression.Kind == ModelDateFunction.SamePeriodLastYear ? -1 : CalendarOffset(Evaluate(expression.Arguments[0], row));
            var interval = expression.Kind == ModelDateFunction.SamePeriodLastYear ? ModelDateInterval.Year : expression.Interval;
            return ShiftedDates(calendar, selected, offset, interval);
        }

        var beginning = expression.Kind switch
        {
            ModelDateFunction.DatesMtd => new DateTime(end.Year, end.Month, 1),
            ModelDateFunction.DatesQtd => new DateTime(end.Year, (end.Month - 1) / 3 * 3 + 1, 1),
            _ => YearStart(end, expression.Arguments.IsEmpty ? null : Evaluate(expression.Arguments[0], row))
        };
        return calendar.Where(day => day.Date >= beginning && day.Date <= end).Select(day => day.Row);
    }

    private WorkbookModelFilterState Context => filters;

    private static IEnumerable<int> ShiftedDates(ModelCalendarDay[] calendar, DateTime[] selected, int offset, ModelDateInterval interval)
    {
        var dates = new HashSet<DateTime>();
        for (int index = 0; index < selected.Length; index++)
        {
            var day = selected[index];
            if (index > 0 && day - selected[index - 1] != TimeSpan.FromDays(1))
                throw new InvalidOperationException("DATEADD 和 SAMEPERIODLASTYEAR 需要连续的可见日期。");
            var shifted = ShiftDate(day, offset, interval);
            dates.Add(shifted);

            // For classic date columns, selecting the last two days extends the destination to its month end.
            if (interval == ModelDateInterval.Day || index == 0 || day.Day != DateTime.DaysInMonth(day.Year, day.Month) ||
                selected[index - 1].Month != day.Month) continue;
            int extra = DateTime.DaysInMonth(shifted.Year, shifted.Month) - shifted.Day;
            for (int delta = 1; delta <= extra; delta++) dates.Add(shifted.AddDays(delta));
        }
        return calendar.Where(day => dates.Contains(day.Date)).Select(day => day.Row);
    }

    private static DateTime ShiftDate(DateTime date, int count, ModelDateInterval interval) => interval switch
    {
        ModelDateInterval.Day => date.AddDays(count),
        ModelDateInterval.Month => date.AddMonths(count),
        ModelDateInterval.Quarter => date.AddMonths(checked(count * 3)),
        ModelDateInterval.Year => date.AddYears(count),
        _ => throw new InvalidOperationException("未知的日期间隔。")
    };

    private static DateTime YearStart(DateTime end, WorkbookModelValue? fiscalEnd)
    {
        int month = 12, day = 31;
        if (fiscalEnd is { } value)
        {
            if (value.Type != WorkbookModelType.Text ||
                !DateTime.TryParseExact("2000/" + value.Text, ["yyyy/M/d", "yyyy/MM/dd"],
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                throw new InvalidOperationException("财年结束日期须使用月/日文本，例如 6/30。");
            month = parsed.Month;
            day = parsed.Day;
        }

        var previous = EndOfYear(end.Year);
        if (end.Date <= previous)
        {
            if (end.Year == 1) return DateTime.MinValue;
            previous = EndOfYear(end.Year - 1);
        }
        return previous.AddDays(1);

        DateTime EndOfYear(int year) => new(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)));
    }

    private static DateTime? CalendarDate(WorkbookModelValue value)
    {
        if (value.IsBlank) return null;
        if (value.Type == WorkbookModelType.DateTime) return value.GetDateTime();
        if (value.Type == WorkbookModelType.Text && DateTime.TryParseExact(value.Text, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return date;
        throw new InvalidOperationException("范围边界需要日期值或 yyyy-MM-dd 日期文本。");
    }

    private static int CalendarOffset(WorkbookModelValue value)
    {
        double number = Number(value);
        if (number != Math.Truncate(number)) throw new InvalidOperationException("日期间隔数量必须为整数。");
        return checked((int)number);
    }
}
