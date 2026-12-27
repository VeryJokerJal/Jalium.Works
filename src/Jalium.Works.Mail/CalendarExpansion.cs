using System.Collections.Immutable;

namespace Jalium.Works.Mail;

internal static class CalendarExpansion
{
    private const int MaximumOccurrences = 20_000;

    internal static ImmutableArray<CalendarOccurrence> Expand(IEnumerable<CalendarSeries> events, CalendarViewRange range, string viewerZone,
        CancellationToken token)
    {
        if (range.Start < CalendarClock.FirstDate || range.EndExclusive > CalendarClock.LastDate.AddDays(1) ||
            range.EndExclusive.DayNumber - range.Start.DayNumber is < 1 or > 366)
            throw new ArgumentOutOfRangeException(nameof(range), "查询范围必须在可用日期内且最多 366 天。");
        var zone = CalendarClock.Zone(viewerZone);
        var lower = CalendarClock.Resolve(range.Start.ToDateTime(TimeOnly.MinValue), viewerZone, false).Instant;
        var upper = CalendarClock.Resolve(range.EndExclusive.ToDateTime(TimeOnly.MinValue), viewerZone, false).Instant;
        var floor = DateOnly.FromDayNumber(Math.Max(CalendarClock.FirstDate.DayNumber, range.Start.DayNumber - 369));
        var ceiling = DateOnly.FromDayNumber(Math.Min(CalendarClock.LastDate.DayNumber, range.EndExclusive.DayNumber + 2));
        var result = ImmutableArray.CreateBuilder<CalendarOccurrence>();
        foreach (var series in events)
        {
            token.ThrowIfCancellationRequested();
            if (series.IsCancelled) continue;
            var exceptions = series.Changes.ToDictionary(change => change.OriginalDate);
            for (int index = 0; index < series.Segments.Length; index++)
            {
                var entry = series.Segments[index];
                var last = index + 1 < series.Segments.Length ? series.Segments[index + 1].FromDate.AddDays(-1) : ceiling;
                if (series.CancelledFrom is { } stop && stop <= last) last = stop.AddDays(-1);
                foreach (var date in Dates(entry.Schedule, floor, last < ceiling ? last : ceiling, token))
                    if (!exceptions.ContainsKey(date)) Add(series, date, entry.Schedule, AtDate(entry.Schedule.Timing, date), false);
            }
            foreach (var change in series.Changes)
                if (change.Replacement is { } replacement && (series.CancelledFrom is null || change.OriginalDate < series.CancelledFrom))
                    Add(series, change.OriginalDate, replacement, replacement.Timing, true);
        }
        return result.OrderBy(item => item.DisplayStart).ThenByDescending(item => item.Timing.IsAllDay).ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Key.SeriesId).ThenBy(item => item.Key.OriginalDate).ToImmutableArray();

        void Add(CalendarSeries series, DateOnly date, CalendarSchedule schedule, CalendarTiming timing, bool exception)
        {
            bool overlaps = timing.IsAllDay
                ? CalendarClock.Day(timing.Start.Local) < range.EndExclusive && CalendarClock.Day(timing.End.Local) > range.Start
                : timing.Start.Instant < upper && (timing.End.Instant > lower || timing.Start.Instant == timing.End.Instant && timing.Start.Instant >= lower);
            if (!overlaps) return;
            if (result.Count >= MaximumOccurrences) throw new InvalidDataException("查询范围内的事件超过 20,000 条。");
            result.Add(Project(series, date, schedule, timing, zone, exception));
        }
    }

    internal static bool Contains(CalendarSeries series, DateOnly date)
    {
        var segment = series.Segments.LastOrDefault(value => value.FromDate <= date);
        return !series.IsCancelled && (series.CancelledFrom is null || date < series.CancelledFrom) && segment is not null &&
            Dates(segment.Schedule, date, date, CancellationToken.None).Any();
    }

    internal static CalendarEventContext? Resolve(CalendarSeries series, DateOnly date, TimeZoneInfo viewerZone)
    {
        if (series.IsCancelled || series.CancelledFrom is { } cancelled && date >= cancelled) return null;
        var segment = series.Segments.LastOrDefault(value => value.FromDate <= date);
        if (series.Changes.FirstOrDefault(change => change.OriginalDate == date) is { } exception)
            return exception.Replacement is { } replacement
                ? new(Project(series, date, replacement, replacement.Timing, viewerZone, exception: true), series, segment?.Schedule)
                : null;
        return segment is not null && Dates(segment.Schedule, date, date, CancellationToken.None).Any()
            ? new(Project(series, date, segment.Schedule, AtDate(segment.Schedule.Timing, date), viewerZone, exception: false), series, segment.Schedule)
            : null;
    }

    private static CalendarOccurrence Project(CalendarSeries series, DateOnly date, CalendarSchedule schedule,
        CalendarTiming timing, TimeZoneInfo zone, bool exception)
    {
        DateTime start = timing.IsAllDay ? timing.Start.Local : CalendarClock.Convert(timing.Start.Instant, zone);
        DateTime end = timing.IsAllDay ? timing.End.Local : CalendarClock.Convert(timing.End.Instant, zone);
        return new(new(series.Id, date), series.CalendarId, schedule.Title, schedule.Location, schedule.Notes,
            timing, start, end, schedule.ReminderMinutes, exception)
        { ShowAsFree = schedule.ShowAsFree };
    }

    internal static IEnumerable<DateOnly> Dates(CalendarSchedule schedule, DateOnly floor, DateOnly ceiling, CancellationToken token)
    {
        var first = CalendarClock.Day(schedule.Timing.Start.Local);
        if (ceiling < first || floor > ceiling) yield break;
        if (schedule.Recurrence is not { } rule)
        {
            if (first >= floor) yield return first;
            yield break;
        }
        if (!WithinEnd(first, rule, schedule.Timing)) yield break;
        if (first >= floor) yield return first;
        int emitted = 1;
        if (rule.Count == 1) yield break;

        var basePeriod = PeriodOf(first, rule);
        int max = Distance(basePeriod, PeriodOf(ceiling, rule), rule.Frequency) / rule.Interval;
        int minimum = rule.Count is null ? Math.Max(0, Distance(basePeriod, PeriodOf(floor, rule), rule.Frequency) / rule.Interval) : 0;
        for (int index = minimum; index <= max; index++)
        {
            token.ThrowIfCancellationRequested();
            int steps = index * rule.Interval;
            var period = rule.Frequency switch
            {
                CalendarFrequency.Daily => basePeriod.AddDays(steps), CalendarFrequency.Weekly => basePeriod.AddDays(steps * 7),
                CalendarFrequency.Monthly => basePeriod.AddMonths(steps), CalendarFrequency.Yearly => basePeriod.AddYears(steps),
                _ => throw new InvalidDataException("重复频率无效。")
            };
            foreach (var date in Candidates(period, first, rule))
            {
                if (date <= first) continue;
                if (date > ceiling || !WithinEnd(date, rule, schedule.Timing)) yield break;
                if (date >= floor) yield return date;
                if (++emitted >= rule.Count) yield break;
            }
        }
    }

    private static bool WithinEnd(DateOnly date, CalendarRecurrence rule, CalendarTiming timing) =>
        (rule.UntilDateInclusive is not { } local || date <= local) &&
        (rule.UntilInstantInclusive is not { } instant || StartFor(timing, date).Instant <= instant);

    private static CalendarTiming AtDate(CalendarTiming timing, DateOnly date)
    {
        var initial = CalendarClock.Day(timing.Start.Local);
        if (date == initial) return timing;
        if (timing.IsAllDay)
            return CalendarTiming.AllDay(date, date.AddDays(CalendarClock.Day(timing.End.Local).DayNumber - initial.DayNumber), timing.Start.Zone);
        var start = StartFor(timing, date);
        var end = CalendarClock.FromInstant(start.Instant + (timing.End.Instant - timing.Start.Instant), timing.End.Zone);
        return new(start, end, IsFloating: timing.IsFloating);
    }

    private static CalendarWallTime StartFor(CalendarTiming timing, DateOnly date) => date == CalendarClock.Day(timing.Start.Local)
        ? timing.Start : CalendarClock.Resolve(date.ToDateTime(TimeOnly.FromDateTime(timing.Start.Local)), timing.Start.Zone,
            timing.Start.Resolution == CalendarWallResolution.LaterOverlap);

    private static DateOnly PeriodOf(DateOnly date, CalendarRecurrence rule) => rule.Frequency switch
    {
        CalendarFrequency.Daily => date,
        CalendarFrequency.Weekly => date.AddDays(-(((int)date.DayOfWeek - (int)rule.WeekStart + 7) % 7)),
        CalendarFrequency.Monthly => new(date.Year, date.Month, 1), CalendarFrequency.Yearly => new(date.Year, 1, 1),
        _ => throw new InvalidDataException("重复频率无效。")
    };

    private static int Distance(DateOnly first, DateOnly last, CalendarFrequency frequency) => frequency switch
    {
        CalendarFrequency.Daily => last.DayNumber - first.DayNumber,
        CalendarFrequency.Weekly => (last.DayNumber - first.DayNumber) / 7,
        CalendarFrequency.Monthly => (last.Year - first.Year) * 12 + last.Month - first.Month,
        CalendarFrequency.Yearly => last.Year - first.Year,
        _ => 0
    };

    private static IEnumerable<DateOnly> Candidates(DateOnly period, DateOnly initial, CalendarRecurrence rule)
    {
        if (rule.Frequency == CalendarFrequency.Daily) { yield return period; yield break; }
        if (rule.Frequency == CalendarFrequency.Weekly)
        {
            var days = rule.Weekdays.IsDefaultOrEmpty ? [initial.DayOfWeek] : rule.Weekdays;
            foreach (int offset in days.Select(day => ((int)day - (int)rule.WeekStart + 7) % 7).Order())
                yield return period.AddDays(offset);
            yield break;
        }
        if (rule.Frequency == CalendarFrequency.Yearly && rule.Months.IsDefaultOrEmpty && rule.OrdinalWeekday is { } yearlyWeekday && rule.Ordinal is { } yearlyOrdinal)
        {
            int yearLength = DateTime.IsLeapYear(period.Year) ? 366 : 365;
            int position = OrdinalDay(period, yearLength, yearlyWeekday, yearlyOrdinal);
            if (position is > 0 && position <= yearLength) yield return period.AddDays(position - 1);
            yield break;
        }
        var months = rule.Frequency == CalendarFrequency.Monthly ? [period.Month] : !rule.Months.IsDefaultOrEmpty ? rule.Months :
            rule.MonthDay is not null ? Enumerable.Range(1, 12).ToImmutableArray() : [initial.Month];
        foreach (int month in months.Order())
        {
            int length = DateTime.DaysInMonth(period.Year, month);
            int day;
            if (rule.OrdinalWeekday is { } weekday && rule.Ordinal is { } ordinal)
            {
                day = OrdinalDay(new(period.Year, month, 1), length, weekday, ordinal);
            }
            else day = rule.MonthDay is { } specified ? specified > 0 ? specified : length + specified + 1 : initial.Day;
            if (day > 0 && day <= length) yield return new(period.Year, month, day);
        }
    }

    private static int OrdinalDay(DateOnly first, int length, DayOfWeek weekday, int ordinal)
    {
        var edge = ordinal > 0 ? first : first.AddDays(length - 1);
        int forward = ((int)weekday - (int)edge.DayOfWeek + 7) % 7;
        return ordinal > 0 ? 1 + forward + 7 * (ordinal - 1) : length - ((7 - forward) % 7) - 7 * (-ordinal - 1);
    }
}

internal static class CalendarValidation
{
    internal static void Schedule(CalendarSchedule value, bool verifyCurrentRules = true)
    {
        if (value is null || !Text(value.Title, 512, required: true) || !Text(value.Location, 1024) || !Text(value.Notes, 65_536) ||
            value.ReminderMinutes is < 0 or > 10_080 || value.Timing is not { Start: { } start, End: { } end })
            throw new InvalidDataException("日历事件的内容或提醒无效。");
        Time(start, verifyCurrentRules);
        Time(end, verifyCurrentRules);
        var timing = value.Timing;
        double days = (end.Instant - start.Instant).TotalDays;
        if (days is < 0 or > 367 || timing.IsAllDay && (start.Local.TimeOfDay != TimeSpan.Zero || end.Local.TimeOfDay != TimeSpan.Zero ||
            end.Local <= start.Local || (end.Local - start.Local).TotalDays > 366 || start.Zone != end.Zone || timing.IsFloating))
            throw new InvalidDataException("日历事件的开始或结束时间无效。");
        if (value.Recurrence is { } recurrence) Rule(recurrence);
    }

    private static void Time(CalendarWallTime value, bool verifyCurrentRules)
    {
        if (value.Local.Kind != DateTimeKind.Unspecified || !Enum.IsDefined(value.Resolution) || value.Instant.Offset != TimeSpan.Zero ||
            CalendarClock.Day(value.Local) < CalendarClock.FirstDate || CalendarClock.Day(value.Local) > CalendarClock.LastDate ||
            Math.Abs((value.Instant.UtcDateTime - value.Local).TotalHours) > 14)
            throw new InvalidDataException("日历时间缺少有效的墙上时间或 UTC 时间。");
        if (verifyCurrentRules && value != CalendarClock.Resolve(value.Local, value.Zone, value.Resolution == CalendarWallResolution.LaterOverlap))
            throw new InvalidDataException("日历时间与指定时区的转换结果不一致。");
        if (!verifyCurrentRules) _ = CalendarClock.Zone(value.Zone);
        // Stored instants are authoritative even if the system time-zone database is updated later.
    }

    internal static bool Text(string? value, int limit, bool required = false) => value is not null && value.Length <= limit &&
        (!required || !string.IsNullOrWhiteSpace(value)) && value.All(character => !char.IsControl(character) || character is '\n' or '\r' or '\t');

    private static void Rule(CalendarRecurrence value)
    {
        if (!Enum.IsDefined(value.Frequency) || !Enum.IsDefined(value.WeekStart) || value.Interval is < 1 or > 366 || value.Count is < 1 or > 10_000 ||
            (value.Count is not null ? 1 : 0) + (value.UntilDateInclusive is not null ? 1 : 0) + (value.UntilInstantInclusive is not null ? 1 : 0) > 1 ||
            !value.Weekdays.IsDefaultOrEmpty && (value.Frequency != CalendarFrequency.Weekly || value.Weekdays.Length > 7 ||
                value.Weekdays.Any(day => !Enum.IsDefined(day)) || value.Weekdays.Distinct().Count() != value.Weekdays.Length) ||
            !value.Months.IsDefaultOrEmpty && (value.Frequency != CalendarFrequency.Yearly || value.Months.Length > 12 ||
                value.Months.Any(month => month is < 1 or > 12) || value.Months.Distinct().Count() != value.Months.Length) ||
            value.MonthDay is < -31 or 0 or > 31 || (value.MonthDay is not null || value.Ordinal is not null || value.OrdinalWeekday is not null) &&
                value.Frequency is not (CalendarFrequency.Monthly or CalendarFrequency.Yearly) ||
            (value.Ordinal is null) != (value.OrdinalWeekday is null) || value.Ordinal is < -5 or 0 or > 5 ||
            value.OrdinalWeekday is { } weekday && (!Enum.IsDefined(weekday) || value.MonthDay is not null))
            throw new InvalidDataException("重复规则超出受支持的日期范围或组合。");
    }
}
