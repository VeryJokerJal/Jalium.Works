using System.Collections.Immutable;

namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspaceSession
{
    /// <summary>Creates a person or room calendar and its availability atomically.</summary>
    public Task<CalendarDefinition> CreateAvailabilityCalendarAsync(string name, CalendarAvailability availability,
        string color = "#226349", CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(availability);
        var calendar = new CalendarDefinition(Guid.NewGuid(), name, color) { Availability = availability };
        return ChangeAsync(state =>
        {
            ValidateCalendar(calendar);
            return (state with { Calendars = state.Calendars.Add(calendar) }, calendar);
        }, cancellationToken);
    }

    /// <summary>Updates working hours or booking policy without changing the calendar or its events.</summary>
    public Task<CalendarDefinition> SetAvailabilityAsync(Guid calendarId, CalendarAvailability? availability, long expectedRevision,
        CancellationToken cancellationToken = default) => ChangeAsync(state =>
    {
        if (state.Revision != expectedRevision) throw new MailRevisionException(expectedRevision, state.Revision);
        var current = GetCalendar(state, calendarId);
        if (current.Availability is { } before && (availability is null ||
            !string.Equals(before.Address, availability.Address, StringComparison.OrdinalIgnoreCase) ||
            (before.Policy == CalendarBookingPolicy.Person) != (availability.Policy == CalendarBookingPolicy.Person)) &&
            state.Events.Any(e => !e.IsCancelled && e.Meeting is { } links &&
                (e.CalendarId == calendarId || links.RoomId == calendarId || links.Required.Contains(calendarId) || links.Optional.Contains(calendarId)) &&
                e.Segments[0].Schedule.Timing.End.Instant > DateTimeOffset.UtcNow))
            throw new InvalidOperationException("仍有未结束的本地会议引用此日历，请先改期或取消，再更改邮箱或资源类型。");
        var next = current with { Availability = availability };
        return next == current ? (state, current) : (state with { Calendars = state.Calendars.Replace(current, next) }, next);
    }, cancellationToken);

    /// <summary>Returns contiguous free/busy intervals for a calendar, at minute precision, without event details.</summary>
    public async Task<ImmutableArray<CalendarFreeBusy>> GetFreeBusyAsync(Guid calendarId, DateTimeOffset start, DateTimeOffset end,
        CancellationToken cancellationToken = default)
    {
        ValidateWindow(start, end);
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var timeline = new AvailabilityTimeline(GetCalendar(state, calendarId), start, end, CalendarParticipantRole.Required, cancellationToken);
        LoadBusyPeriods(state, [timeline], start, end, null, cancellationToken);
        return timeline.ReadIntervals();
    }

    private static CalendarDefinition GetCalendar(CalendarStoreState state, Guid id) =>
        state.Calendars.FirstOrDefault(c => c.Id == id) ?? throw new KeyNotFoundException("未找到排期日历。");

    private static CalendarSeries FindEditable(CalendarStoreState state, Guid id, long revision)
    {
        var series = Find(state, id, revision);
        return series.Meeting is null ? series : throw new InvalidOperationException("请通过会议排期重新检查参与者和会议室冲突后再更改。");
    }

    private static void ValidateWindow(DateTimeOffset start, DateTimeOffset end)
    {
        if (start.Ticks % TimeSpan.TicksPerMinute != 0 || end.Ticks % TimeSpan.TicksPerMinute != 0 || end <= start ||
            end - start > TimeSpan.FromDays(31) || CalendarClock.Day(start.UtcDateTime) < CalendarClock.FirstDate ||
            CalendarClock.Day(end.UtcDateTime) > CalendarClock.LastDate)
            throw new ArgumentOutOfRangeException(nameof(start), "排期范围应精确到分钟，最多 31 天，且结束时间应晚于开始时间。");
    }

    private static void ValidateScheduling(CalendarStoreState state)
    {
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var calendars = state.Calendars.Select(c => c.Id).ToHashSet();
        foreach (var calendar in state.Calendars)
        {
            if (calendar.Availability is not { } profile) continue;
            if (!ValidAddress(profile.Address) || !MailMime.IsDeliverableAddress(profile.Address) || !addresses.Add(profile.Address))
                throw new InvalidDataException("排期邮箱地址无效或已分配给其他日历。");
            if (!Enum.IsDefined(profile.Policy) || (profile.Policy == CalendarBookingPolicy.Person
                ? profile.Capacity != 0 : profile.Capacity is < 1 or > 10000))
                throw new InvalidDataException("人员无需座位容量，会议室容量应为 1 至 10000 人。");
            _ = CalendarClock.Zone(profile.TimeZone);
            if (profile.Hours.IsDefault || profile.Hours.Length > 84 || profile.Hours.IsEmpty && profile.Policy != CalendarBookingPolicy.Closed)
                throw new InvalidDataException("请配置有效的每周工作时段。");
            int last = -1;
            foreach (var interval in profile.Hours.OrderBy(p => p.Day).ThenBy(p => p.StartMinute))
            {
                if (!Enum.IsDefined(interval.Day) || interval.StartMinute < 0 || interval.EndMinute > 1440 ||
                    interval.EndMinute <= interval.StartMinute || (int)interval.Day * 1440 + interval.StartMinute < last)
                    throw new InvalidDataException("工作时段不能重叠，跨午夜的时段请按日期拆分。");
                last = (int)interval.Day * 1440 + interval.EndMinute;
            }
        }
        var versions = state.Versions.ToDictionary(v => (v.CalendarId, v.Uid));
        var onlineKeys = new HashSet<Guid>();
        var remoteIds = new HashSet<(string, string, string)>();
        foreach (var series in state.Events)
        {
            CalendarOnlineValidation.Validate(series, onlineKeys, remoteIds);
            if (series.Meeting is not { } links) continue;
            if (links.Required.IsDefault || links.Optional.IsDefault || links.MinimumSeats is < 0 or > 10000 ||
                series.Participants.IsDefault || series.Segments.Length != 1 || series.Segments[0].Schedule.Recurrence is not null ||
                series.Segments[0].Schedule is not { ShowAsFree: false, Timing: { IsAllDay: false, IsFloating: false } timing } ||
                timing.End.Instant <= timing.Start.Instant || timing.End.Instant - timing.Start.Instant > TimeSpan.FromDays(1) ||
                !series.Changes.IsEmpty || series.CancelledFrom is not null ||
                !versions.TryGetValue((series.CalendarId, series.Uid), out var version) || version.Sequence != links.Sequence ||
                version.Organizer != series.Organizer || version.Cancelled != series.IsCancelled)
                throw new InvalidDataException("本地会议与邀请记录不一致。");
            int index = 0;
            var ids = new HashSet<Guid> { series.CalendarId };
            foreach (var id in links.Required) Check(id, CalendarParticipantRole.Required);
            foreach (var id in links.Optional) Check(id, CalendarParticipantRole.Optional);
            if (links.RoomId is { } room) Check(room, CalendarParticipantRole.Resource);
            if (index != series.Participants.Length) throw new InvalidDataException("会议参与者与关联日历不一致。");

            void Check(Guid id, CalendarParticipantRole role)
            {
                if (!calendars.Contains(id) || !ids.Add(id) || index >= series.Participants.Length || series.Participants[index++].Role != role)
                    throw new InvalidDataException("会议参与者或会议室关联无效。");
            }
        }
    }

    private static void LoadBusyPeriods(CalendarStoreState state, IReadOnlyList<AvailabilityTimeline> participants,
        DateTimeOffset start, DateTimeOffset end, Guid? ignore, CancellationToken token)
    {
        var calendars = participants.ToDictionary(t => t.Calendar.Id);
        var events = state.Events.Where(s => s.Id != ignore && !s.IsCancelled && (calendars.ContainsKey(s.CalendarId) ||
            s.Meeting is { } links && (links.RoomId.HasValue && calendars.ContainsKey(links.RoomId.Value) ||
                links.Required.Any(calendars.ContainsKey) || links.Optional.Any(calendars.ContainsKey)))).ToDictionary(s => s.Id);
        var range = new CalendarViewRange(
            DateOnly.FromDayNumber(Math.Max(CalendarClock.FirstDate.DayNumber, CalendarClock.Day(start.UtcDateTime).DayNumber - 2)),
            DateOnly.FromDayNumber(Math.Min(CalendarClock.LastDate.DayNumber + 1, CalendarClock.Day(end.UtcDateTime).DayNumber + 3)));
        foreach (var item in CalendarExpansion.Expand(events.Values, range, "UTC", token))
        {
            token.ThrowIfCancellationRequested();
            if (item.ShowAsFree) continue;
            var series = events[item.Key.SeriesId];
            if (calendars.TryGetValue(item.CalendarId, out var owner) &&
                (series.Participants.IsDefaultOrEmpty || !series.Participants.Any(p => p.Response == CalendarResponse.Declined &&
                    string.Equals(p.Address, owner.Profile.Address, StringComparison.OrdinalIgnoreCase))))
                owner.Block(item.Timing);
            // A third-party invitation on an unrelated calendar must not reserve a local room.
            if (series.Meeting is not { } meeting) continue;
            int index = 0;
            foreach (var id in meeting.Required) BlockMember(id);
            foreach (var id in meeting.Optional) BlockMember(id);
            if (meeting.RoomId is { } room) BlockMember(room);
            void BlockMember(Guid id)
            {
                if (series.Participants[index++].Response != CalendarResponse.Declined && calendars.TryGetValue(id, out var member))
                    member.Block(item.Timing);
            }
        }
        foreach (var calendar in participants) calendar.Finish();
    }
}
