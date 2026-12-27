using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Mail;

public enum CalendarWallResolution { Unique, EarlierOverlap, LaterOverlap, GapBeforeTransition }
public enum CalendarFrequency { Daily, Weekly, Monthly, Yearly }
public enum CalendarViewMode { Day, Week, Month, Agenda }
public enum CalendarParticipantRole { Required, Optional, Resource }
public enum CalendarResponse { NeedsAction, Accepted, Tentative, Declined }
public enum CalendarInvitationMethod { Request, Reply, Cancel }
public enum CalendarInvitationDisposition { Applied, DuplicateOrStale, Unauthorized }
public enum CalendarEditScope { Occurrence, Following, Series }

/// <summary>An original local coordinate and the instant it resolved to when stored.</summary>
public sealed record CalendarWallTime(DateTime Local, string Zone, DateTimeOffset Instant, CalendarWallResolution Resolution)
{
    public static CalendarWallTime Resolve(DateTime local, string zone, bool preferLaterOverlap = false) =>
        CalendarClock.Resolve(local, zone, preferLaterOverlap);

    public static CalendarWallTime FromInstant(DateTimeOffset instant, string zone) => CalendarClock.FromInstant(instant, zone);
}

public sealed record CalendarTiming(CalendarWallTime Start, CalendarWallTime End, bool IsAllDay = false, bool IsFloating = false)
{
    public static CalendarTiming Timed(DateTime localStart, DateTime localEnd, string zone, bool preferLaterOverlap = false,
        bool isFloating = false) => new(CalendarWallTime.Resolve(localStart, zone, preferLaterOverlap),
            CalendarWallTime.Resolve(localEnd, zone, preferLaterOverlap), IsFloating: isFloating);

    public static CalendarTiming AllDay(DateOnly first, DateOnly exclusiveEnd, string zone) => new(
        CalendarWallTime.Resolve(first.ToDateTime(TimeOnly.MinValue), zone),
        CalendarWallTime.Resolve(exclusiveEnd.ToDateTime(TimeOnly.MinValue), zone), IsAllDay: true);
}

public sealed record CalendarRecurrence(CalendarFrequency Frequency, int Interval = 1, int? Count = null,
    DateOnly? UntilDateInclusive = null, DateTimeOffset? UntilInstantInclusive = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<DayOfWeek> Weekdays = default,
    int? MonthDay = null, DayOfWeek? OrdinalWeekday = null, int? Ordinal = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<int> Months = default,
    DayOfWeek WeekStart = DayOfWeek.Monday);

public sealed record CalendarDefinition(Guid Id, string Name, string Color = "#226349")
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CalendarAvailability? Availability { get; init; }
}

public sealed record CalendarSchedule(string Title, CalendarTiming Timing, CalendarRecurrence? Recurrence = null,
    string Location = "", string Notes = "", int? ReminderMinutes = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ShowAsFree { get; init; }
}

/// <summary>Future segments are ordered by their first identity date. An identity date always belongs to at most one segment.</summary>
public sealed record CalendarSegment(DateOnly FromDate, CalendarSchedule Schedule);

/// <summary>A null replacement is a deletion tombstone. Its date remains in the series through organizer updates.</summary>
public sealed record CalendarOccurrenceChange(DateOnly OriginalDate, CalendarSchedule? Replacement);

public sealed record CalendarParticipant(string Address, string Name = "", CalendarParticipantRole Role = CalendarParticipantRole.Required,
    CalendarResponse Response = CalendarResponse.NeedsAction, DateTimeOffset? RepliedAt = null);

public sealed record CalendarSeries(Guid Id, Guid CalendarId, string Uid, long Revision, ImmutableArray<CalendarSegment> Segments,
    ImmutableArray<CalendarOccurrenceChange> Changes, string? Organizer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<CalendarParticipant> Participants = default,
    bool IsCancelled = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? CancelledFrom { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CalendarMeetingLinks? Meeting { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CalendarOnlineMeeting? OnlineMeeting { get; init; }
}

public readonly record struct CalendarOccurrenceKey(Guid SeriesId, DateOnly OriginalDate);

public sealed record CalendarOccurrence(CalendarOccurrenceKey Key, Guid CalendarId, string Title, string Location, string Notes,
    CalendarTiming Timing, DateTime DisplayStart, DateTime DisplayEnd, int? ReminderMinutes, bool IsException)
{
    public bool ShowAsFree { get; init; }
}

public sealed record CalendarInvitation(CalendarInvitationMethod Method, string Uid, string Organizer, int Sequence, DateTimeOffset Stamp,
    CalendarSchedule? Schedule = null, ImmutableArray<CalendarParticipant> Participants = default, CalendarParticipant? Reply = null);

public sealed record CalendarInvitationResult(CalendarInvitationDisposition Disposition, Guid? SeriesId, long Revision);

public sealed record CalendarReminder(CalendarOccurrence Occurrence, DateTimeOffset Due);

public sealed record CalendarEventContext(CalendarOccurrence Occurrence, CalendarSeries Series, CalendarSchedule? RecurrenceSource);

public sealed record CalendarSnapshot(long Revision, ImmutableArray<CalendarDefinition> Calendars, ImmutableArray<CalendarSeries> Events);

public readonly record struct CalendarViewRange(DateOnly Start, DateOnly EndExclusive)
{
    public static CalendarViewRange For(CalendarViewMode mode, DateOnly anchor) => mode switch
    {
        CalendarViewMode.Day => new(anchor, anchor.AddDays(1)),
        CalendarViewMode.Week => Week(anchor),
        CalendarViewMode.Month => Month(anchor),
        CalendarViewMode.Agenda => new(anchor, anchor.AddDays(30)),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private static CalendarViewRange Week(DateOnly anchor)
    {
        var first = anchor.AddDays(-(((int)anchor.DayOfWeek + 6) % 7));
        return new(first, first.AddDays(7));
    }

    private static CalendarViewRange Month(DateOnly anchor)
    {
        var first = new DateOnly(anchor.Year, anchor.Month, 1);
        return new(first, first.AddMonths(1));
    }
}

internal static class CalendarClock
{
    internal static readonly DateOnly FirstDate = new(1900, 1, 1);
    internal static readonly DateOnly LastDate = new(2300, 12, 31);
    internal static DateOnly Day(DateTime value) => DateOnly.FromDateTime(value);

    internal static TimeZoneInfo Zone(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128) throw new InvalidDataException("时区标识无效。");
        if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)) return zone;
        throw new InvalidDataException($"此设备无法解析时区 {id}。");
    }

    internal static CalendarWallTime Resolve(DateTime value, string id, bool later)
    {
        DateTime local = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
        var zone = Zone(id);
        if (Day(local) < FirstDate.AddDays(-14) || Day(local) > LastDate.AddDays(370))
            throw new InvalidDataException("日历时间超出计算范围。");
        if (zone.IsAmbiguousTime(local))
        {
            var offsets = zone.GetAmbiguousTimeOffsets(local);
            return new(local, id, ToInstant(local, later ? offsets.Min() : offsets.Max()),
                later ? CalendarWallResolution.LaterOverlap : CalendarWallResolution.EarlierOverlap);
        }
        if (zone.IsInvalidTime(local))
        {
            // Treat a nonexistent wall time using the offset immediately before the gap.
            var previous = local;
            for (int minute = 0; minute < 1_500; minute++)
            {
                previous = previous.AddMinutes(-1);
                if (!zone.IsInvalidTime(previous))
                    return new(local, id, ToInstant(local, zone.GetUtcOffset(previous)), CalendarWallResolution.GapBeforeTransition);
            }
            throw new InvalidDataException("无法确定夏令时跳跃之前的时差。");
        }
        return new(local, id, ToInstant(local, zone.GetUtcOffset(local)), CalendarWallResolution.Unique);
    }

    internal static CalendarWallTime FromInstant(DateTimeOffset instant, string id)
    {
        var actual = TimeZoneInfo.ConvertTime(instant, Zone(id));
        var early = Resolve(actual.DateTime, id, false);
        return early.Instant == instant ? early : Resolve(actual.DateTime, id, true);
    }

    internal static DateTime Convert(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone).DateTime;
    private static DateTimeOffset ToInstant(DateTime local, TimeSpan offset) => new DateTimeOffset(local, offset).ToUniversalTime();
}
