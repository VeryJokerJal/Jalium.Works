using System.Collections.Immutable;

namespace Jalium.Works.Mail;

public sealed partial class CalendarWorkspaceSession
{
    // Prefix counts on the UTC axis keep overlap tests constant-time. Resolve each real minute in
    // the participant's zone, so both sides of an autumn overlap are considered and a gap is skipped.
    private sealed class AvailabilityTimeline
    {
        private readonly DateTimeOffset _start;
        private readonly TimeZoneInfo _zone;
        private readonly int[] _outside;
        private readonly int[] _busy;
        internal CalendarDefinition Calendar { get; }
        internal CalendarAvailability Profile { get; }
        internal CalendarParticipantRole Role { get; }
        internal bool Room => Profile.Policy != CalendarBookingPolicy.Person;

        internal AvailabilityTimeline(CalendarDefinition calendar, DateTimeOffset start, DateTimeOffset end,
            CalendarParticipantRole role, CancellationToken token)
        {
            Calendar = calendar;
            Profile = calendar.Availability ?? throw new InvalidOperationException($"请先为「{calendar.Name}」设置邮箱、时区和工作时段。");
            Role = role;
            _start = start.ToUniversalTime();
            _zone = CalendarClock.Zone(Profile.TimeZone);
            int length = (int)(end - start).TotalMinutes;
            _outside = new int[length + 1];
            _busy = new int[length + 1];
            var open = new bool[7 * 1440];
            foreach (var period in Profile.Hours)
                Array.Fill(open, true, (int)period.Day * 1440 + period.StartMinute, period.EndMinute - period.StartMinute);
            for (int i = 0; i < length; i++)
            {
                if (i % 512 == 0) token.ThrowIfCancellationRequested();
                var local = TimeZoneInfo.ConvertTime(_start.AddMinutes(i), _zone);
                var available = open[(int)local.DayOfWeek * 1440 + local.Hour * 60 + local.Minute];
                _outside[i + 1] = _outside[i] + (available ? 0 : 1);
            }
        }

        internal void Block(CalendarTiming timing)
        {
            var start = timing.Start.Instant;
            var end = timing.End.Instant;
            if (timing.IsAllDay || timing.IsFloating)
            {
                start = CalendarWallTime.Resolve(timing.Start.Local, Profile.TimeZone).Instant;
                end = CalendarWallTime.Resolve(timing.End.Local, Profile.TimeZone, preferLaterOverlap: true).Instant;
            }
            if (start >= end || end <= _start || start >= _start.AddMinutes(_busy.Length - 1)) return;
            int first = (int)Math.Max(0, (start - _start).Ticks / TimeSpan.TicksPerMinute);
            int last = (int)Math.Min(_busy.Length - 1, ((end - _start).Ticks + TimeSpan.TicksPerMinute - 1) / TimeSpan.TicksPerMinute);
            _busy[first]++;
            _busy[last]--;
        }

        internal void Finish()
        {
            int active = 0, count = 0;
            for (int i = 0; i < _busy.Length; i++)
            {
                active += _busy[i];
                _busy[i] = count;
                if (active > 0) count++;
            }
        }

        internal CalendarAvailabilityStatus Status(int first, int last, int seats)
        {
            if (Profile.Policy == CalendarBookingPolicy.Closed) return CalendarAvailabilityStatus.Closed;
            if (Room && Profile.Capacity < seats) return CalendarAvailabilityStatus.TooSmall;
            if (_busy[last] != _busy[first]) return CalendarAvailabilityStatus.Busy;
            return _outside[last] != _outside[first] ? CalendarAvailabilityStatus.OutsideHours : CalendarAvailabilityStatus.Free;
        }

        internal CalendarAvailabilityCheck Check(int first, int last, int seats) =>
            new(Calendar.Id, Profile.Address, Calendar.Name, Role, Status(first, last, seats), Profile.Policy,
                Profile.Capacity, Profile.TimeZone, TimeZoneInfo.ConvertTime(_start.AddMinutes(first), _zone),
                TimeZoneInfo.ConvertTime(_start.AddMinutes(last), _zone));

        internal ImmutableArray<CalendarFreeBusy> ReadIntervals()
        {
            var blocks = ImmutableArray.CreateBuilder<CalendarFreeBusy>();
            int start = 0;
            while (start < _busy.Length - 1)
            {
                var status = Status(start, start + 1, 0);
                int end = start + 1;
                while (end < _busy.Length - 1 && Status(end, end + 1, 0) == status) end++;
                blocks.Add(new(_start.AddMinutes(start), _start.AddMinutes(end), status));
                start = end;
            }
            return blocks.ToImmutable();
        }
    }
}
