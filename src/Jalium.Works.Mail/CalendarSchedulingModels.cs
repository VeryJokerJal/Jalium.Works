using System.Collections.Immutable;

namespace Jalium.Works.Mail;

/// <summary>Minutes from local midnight. The half-open end may be 1440. Split shifts and different weekdays are supported.</summary>
public readonly record struct CalendarWorkingPeriod(DayOfWeek Day, int StartMinute, int EndMinute)
{
    public static ImmutableArray<CalendarWorkingPeriod> Weekdays(int startMinute = 540, int endMinute = 1080) =>
        [.. Enumerable.Range(1, 5).Select(i => new CalendarWorkingPeriod((DayOfWeek)i, startMinute, endMinute))];
}

/// <summary>Policies describe a local resource calendar, never a remote reservation confirmation.</summary>
public enum CalendarBookingPolicy { Person, Automatic, ApprovalRequired, Closed }
public enum CalendarAvailabilityStatus { Free, Busy, OutsideHours, TooSmall, Closed }
public enum CalendarMeetingOutcome { Scheduled, AwaitingRoom, Conflict, RoomDeclined, AvailabilityChanged }

public sealed record CalendarAvailability(string Address, string TimeZone, ImmutableArray<CalendarWorkingPeriod> Hours,
    CalendarBookingPolicy Policy = CalendarBookingPolicy.Person, int Capacity = 0);

/// <summary>Search up to thirty-one days of absolute instants. The room list is a set of alternatives.</summary>
public sealed record CalendarMeetingSearch(Guid OrganizerCalendarId, DateTimeOffset Earliest, DateTimeOffset Latest,
    int DurationMinutes = 30, int StepMinutes = 15, int MinimumSeats = 0, int Limit = 12)
{
    public ImmutableArray<Guid> Required { get; init; } = [];
    public ImmutableArray<Guid> Optional { get; init; } = [];
    public ImmutableArray<Guid> Rooms { get; init; } = [];
    public Guid? RescheduleSeriesId { get; init; }
    public long? ExpectedRevision { get; init; }
}

/// <summary>Only availability and local times are exposed. Titles and notes from other calendars stay private.</summary>
public sealed record CalendarAvailabilityCheck(Guid CalendarId, string Address, string Name, CalendarParticipantRole Role,
    CalendarAvailabilityStatus Status, CalendarBookingPolicy Policy, int Capacity, string TimeZone,
    DateTimeOffset LocalStart, DateTimeOffset LocalEnd);

public sealed record CalendarMeetingSlot(DateTimeOffset Start, DateTimeOffset End, Guid? RoomId,
    ImmutableArray<CalendarAvailabilityCheck> Members)
{
    public int OptionalConflicts => Members.Count(m => m.Role == CalendarParticipantRole.Optional && m.Status != CalendarAvailabilityStatus.Free);
}

public sealed record CalendarMeetingSuggestions(long CalendarRevision, ImmutableArray<CalendarMeetingSlot> Candidates,
    ImmutableArray<CalendarAvailabilityCheck> FirstSlot)
{
    /// <summary>Intervals are from the same snapshot as the suggestions, in the order used by FirstSlot.</summary>
    public ImmutableArray<CalendarAvailabilityTrack> Tracks { get; init; } = [];
}

public sealed record CalendarAvailabilityTrack(Guid CalendarId, ImmutableArray<CalendarFreeBusy> Intervals);

/// <summary>A half-open interval at minute resolution, with no private event content.</summary>
public sealed record CalendarFreeBusy(DateTimeOffset Start, DateTimeOffset End, CalendarAvailabilityStatus Status);

public sealed record CalendarMeetingResult(CalendarMeetingOutcome Outcome, CalendarMeetingSlot CheckedSlot, CalendarSeries? Series);

/// <summary>Stable links between an organized meeting and local calendars. Responses are stored with the participants.</summary>
public sealed record CalendarMeetingLinks(ImmutableArray<Guid> Required, ImmutableArray<Guid> Optional, Guid? RoomId, int MinimumSeats, int Sequence);
