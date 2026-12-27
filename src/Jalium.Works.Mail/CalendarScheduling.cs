using System.Collections.Immutable;

namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspaceSession
{
    /// <summary>Ranks feasible times by optional attendance and then by start. Rooms are alternatives, not simultaneous bookings.</summary>
    public async Task<CalendarMeetingSuggestions> FindMeetingTimesAsync(CalendarMeetingSearch search,
        CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var board = new MeetingBoard(state, search, cancellationToken);
            var feasible = new List<(int Conflicts, int Minute, AvailabilityTimeline? Room)>();
            int lastStart = board.Length - search.DurationMinutes;
            for (int minute = 0; minute <= lastStart; minute += search.StepMinutes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int end = minute + search.DurationMinutes;
                int conflicts = 0;
                bool available = true;
                foreach (var person in board.People)
                {
                    if (person.Status(minute, end, 0) == CalendarAvailabilityStatus.Free) continue;
                    if (person.Role == CalendarParticipantRole.Optional) conflicts++;
                    else { available = false; break; }
                }
                if (!available) continue;
                var room = board.Rooms.FirstOrDefault(item => item.Status(minute, end, board.Seats) == CalendarAvailabilityStatus.Free);
                if (room is null && board.Rooms.Length != 0) continue;
                feasible.Add((conflicts, minute, room));
            }
            var slots = feasible.OrderBy(c => c.Conflicts).ThenBy(c => c.Minute).Take(search.Limit)
                .Select(c => board.Slot(c.Minute, c.Room)).ToImmutableArray();
            var participants = board.People.Concat(board.Rooms).ToArray();
            return new CalendarMeetingSuggestions(state.Revision, slots,
                [.. participants.Select(p => p.Check(0, search.DurationMinutes, board.Seats))])
            {
                Tracks = [.. participants.Select(p => new CalendarAvailabilityTrack(p.Calendar.Id, p.ReadIntervals()))]
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Re-reads actual schedules inside the same write lock that commits the organizer and room reservation.</summary>
    public Task<CalendarMeetingResult> ScheduleMeetingAsync(CalendarMeetingSearch search, CalendarMeetingSlot chosen, string title,
        string notes = "", int? reminderMinutes = 15, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        return ChangeAsync<CalendarMeetingResult>(state =>
        {
            var board = new MeetingBoard(state, search, cancellationToken);
            var offset = chosen.Start - search.Earliest;
            if (offset.Ticks % TimeSpan.FromMinutes(search.StepMinutes).Ticks != 0 || offset < TimeSpan.Zero ||
                chosen.End - chosen.Start != TimeSpan.FromMinutes(search.DurationMinutes) || chosen.End > search.Latest ||
                chosen.Members.IsDefaultOrEmpty || (chosen.RoomId is null ? board.Rooms.Length != 0 : !search.Rooms.Contains(chosen.RoomId.Value)))
                throw new InvalidDataException("候选时间或会议室不属于当前搜索范围。");
            var room = board.Rooms.FirstOrDefault(t => t.Calendar.Id == chosen.RoomId);
            var slot = board.Slot((int)offset.TotalMinutes, room);
            if (slot.Members.Any(m => m.Role == CalendarParticipantRole.Resource &&
                m.Status is CalendarAvailabilityStatus.Closed or CalendarAvailabilityStatus.TooSmall))
                return Rejected(CalendarMeetingOutcome.RoomDeclined);
            if (slot.Members.Any(m => m.Role != CalendarParticipantRole.Optional && m.Status != CalendarAvailabilityStatus.Free))
                return Rejected(CalendarMeetingOutcome.Conflict);
            if (!chosen.Members.SequenceEqual(slot.Members)) return Rejected(CalendarMeetingOutcome.AvailabilityChanged);

            var owner = board.People[0];
            string zone = owner.Profile.TimeZone;
            var timing = new CalendarTiming(CalendarWallTime.FromInstant(slot.Start, zone), CalendarWallTime.FromInstant(slot.End, zone));
            var schedule = new CalendarSchedule(title, timing, Location: room?.Calendar.Name ?? "", Notes: notes, ReminderMinutes: reminderMinutes);
            CalendarValidation.Schedule(schedule);
            bool waiting = room?.Profile.Policy == CalendarBookingPolicy.ApprovalRequired;
            var people = slot.Members.Skip(1).Select(member => new CalendarParticipant(member.Address, member.Name, member.Role,
                member.Policy == CalendarBookingPolicy.Automatic ? CalendarResponse.Accepted : CalendarResponse.NeedsAction)).ToImmutableArray();
            var previous = board.Existing;
            int sequence = previous is null ? 0 : checked(previous.Meeting!.Sequence + 1);
            var links = new CalendarMeetingLinks(search.Required, search.Optional, chosen.RoomId, search.MinimumSeats, sequence);
            var uid = previous?.Uid ?? $"{Guid.NewGuid():N}@jalium.invalid";
            var version = new CalendarOrganizerVersion(search.OrganizerCalendarId, uid, owner.Profile.Address,
                sequence, DateTimeOffset.UtcNow, false);
            var next = state with
            {
                Versions = state.Versions.RemoveAll(v => v.CalendarId == search.OrganizerCalendarId && v.Uid == uid).Add(version)
            };
            CalendarSeries series;
            if (previous is null)
            {
                series = NewSeries(search.OrganizerCalendarId, uid, schedule, owner.Profile.Address, people) with { Meeting = links };
                next = next with { Events = next.Events.Add(series) };
            }
            else
            {
                (next, series) = Replace(next, previous, previous with
                {
                    Segments = [For(schedule)], Organizer = owner.Profile.Address, Participants = people, Meeting = links,
                    OnlineMeeting = RescheduledOnlineMeeting(previous, schedule)
                });
            }
            return (next, new(waiting ? CalendarMeetingOutcome.AwaitingRoom : CalendarMeetingOutcome.Scheduled, slot, series));

            (CalendarStoreState, CalendarMeetingResult) Rejected(CalendarMeetingOutcome outcome) => (state, new(outcome, slot, null));
        }, cancellationToken);
    }

    /// <summary>Records a local room manager's response. Imported replies can also use the ordinary versioned invitation path.</summary>
    public Task<CalendarSeries> RespondToRoomRequestAsync(Guid seriesId, long expectedRevision, bool accept,
        CancellationToken cancellationToken = default) => ChangeAsync(state =>
    {
        var series = FindMeeting(state, seriesId, expectedRevision);
        if (series.Meeting!.RoomId is not { } roomId || series.Participants.LastOrDefault() is not
            { Role: CalendarParticipantRole.Resource, Response: CalendarResponse.NeedsAction or CalendarResponse.Tentative } resource)
            throw new InvalidOperationException("没有待处理的本地会议室请求。");
        if (accept)
        {
            var timing = series.Segments[0].Schedule.Timing;
            var timeline = new AvailabilityTimeline(GetCalendar(state, roomId), timing.Start.Instant, timing.End.Instant,
                CalendarParticipantRole.Resource, cancellationToken);
            LoadBusyPeriods(state, [timeline], timing.Start.Instant, timing.End.Instant, seriesId, cancellationToken);
            if (!timeline.Room || timeline.Status(0, (int)(timing.End.Instant - timing.Start.Instant).TotalMinutes,
                Math.Max(series.Meeting.MinimumSeats, series.Participants.Length)) != CalendarAvailabilityStatus.Free)
                throw new InvalidOperationException("会议室当前不可用，请拒绝本次请求或重新排期。");
        }
        var response = resource with { Response = accept ? CalendarResponse.Accepted : CalendarResponse.Declined,
            RepliedAt = DateTimeOffset.UtcNow };
        return Replace(state, series, series with { Participants = series.Participants.Replace(resource, response) });
    }, cancellationToken);

    public Task<CalendarSeries> CancelMeetingAsync(Guid seriesId, long expectedRevision, CancellationToken cancellationToken = default) =>
        ChangeAsync(state =>
        {
            var series = FindMeeting(state, seriesId, expectedRevision);
            var version = state.Versions.Single(v => v.CalendarId == series.CalendarId && v.Uid == series.Uid);
            var next = state with { Versions = state.Versions.Replace(version, version with { Cancelled = true, Stamp = DateTimeOffset.UtcNow }) };
            return Replace(next, series, series with
            {
                IsCancelled = true,
                OnlineMeeting = series.OnlineMeeting is { } link ? link with { State = CalendarOnlineMeetingState.DeletePending } : null
            });
        }, cancellationToken);

    private static CalendarSeries FindMeeting(CalendarStoreState state, Guid seriesId, long revision)
    {
        var series = Find(state, seriesId, revision);
        if (series.Meeting is null || series.IsCancelled) throw new InvalidOperationException("此日程不是可更改的本地会议。");
        return series;
    }

    private sealed class MeetingBoard
    {
        internal CalendarSeries? Existing { get; }
        internal AvailabilityTimeline[] People { get; }
        internal AvailabilityTimeline[] Rooms { get; }
        internal int Length { get; }
        internal int Seats { get; }
        private readonly CalendarMeetingSearch _search;

        internal MeetingBoard(CalendarStoreState state, CalendarMeetingSearch search, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(search);
            ValidateWindow(search.Earliest, search.Latest);
            _search = search;
            Length = (int)(search.Latest - search.Earliest).TotalMinutes;
            if (search.DurationMinutes is < 1 or > 1440 || search.DurationMinutes > Length || search.StepMinutes is < 1 or > 1440 ||
                search.MinimumSeats is < 0 or > 10000 || search.Limit is < 1 or > 100 || search.Required.IsDefault ||
                search.Optional.IsDefault || search.Rooms.IsDefault || search.Required.Length + search.Optional.Length + search.Rooms.Length > 31 ||
                search.RescheduleSeriesId.HasValue != search.ExpectedRevision.HasValue)
                throw new ArgumentException("请检查时长、搜索间隔、人数、会议版本及参与日历。", nameof(search));
            if (search.RescheduleSeriesId is { } id)
            {
                Existing = FindMeeting(state, id, search.ExpectedRevision!.Value);
                if (Existing.CalendarId != search.OrganizerCalendarId) throw new InvalidOperationException("不能更改会议组织者。");
                if (Existing.OnlineMeeting is not null && !string.Equals(Existing.Organizer, GetCalendar(state, search.OrganizerCalendarId)
                    .Availability?.Address, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("请使用原组织者安排线上会议。");
            }
            var ids = new HashSet<Guid>();
            People = [Timeline(search.OrganizerCalendarId, CalendarParticipantRole.Required),
                .. search.Required.Select(id => Timeline(id, CalendarParticipantRole.Required)),
                .. search.Optional.Select(id => Timeline(id, CalendarParticipantRole.Optional))];
            Seats = Math.Max(search.MinimumSeats, People.Length);
            Rooms = search.Rooms.Select(id => Timeline(id, CalendarParticipantRole.Resource))
                .OrderBy(room => room.Profile.Policy == CalendarBookingPolicy.ApprovalRequired)
                .ThenBy(room => room.Profile.Capacity).ToArray();
            LoadBusyPeriods(state, [.. People, .. Rooms], search.Earliest, search.Latest, search.RescheduleSeriesId, token);

            AvailabilityTimeline Timeline(Guid calendarId, CalendarParticipantRole role)
            {
                if (!ids.Add(calendarId)) throw new InvalidDataException("同一日历不能重复参与排期。");
                var timeline = new AvailabilityTimeline(GetCalendar(state, calendarId), search.Earliest, search.Latest, role, token);
                if ((role == CalendarParticipantRole.Resource) != timeline.Room)
                    throw new InvalidDataException("人员与会议室日历的类型不匹配。");
                return timeline;
            }
        }

        internal CalendarMeetingSlot Slot(int minute, AvailabilityTimeline? room)
        {
            int end = minute + _search.DurationMinutes;
            var members = ImmutableArray.CreateBuilder<CalendarAvailabilityCheck>();
            foreach (var person in People) members.Add(person.Check(minute, end, Seats));
            if (room is not null) members.Add(room.Check(minute, end, Seats));
            return new(_search.Earliest.ToUniversalTime().AddMinutes(minute), _search.Earliest.ToUniversalTime().AddMinutes(end),
                room?.Calendar.Id, members.ToImmutable());
        }
    }
}
