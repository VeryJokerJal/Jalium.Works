using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Mail;

namespace Jalium.Works.Tests;

public sealed class CalendarSchedulingTests
{
    private static Guid Owner => CalendarSdk.LocalCalendarId;
    private static DateTimeOffset At(int hour, int minute = 0, int day = 1) => new(2035, 1, day, hour, minute, 0, TimeSpan.Zero);
    private static CalendarTiming Timing(int start, int end, int day = 1) =>
        CalendarTiming.Timed(At(start, day: day).UtcDateTime, At(end, day: day).UtcDateTime, "UTC");
    private static CalendarAvailability Person(string name, string zone = "UTC") =>
        new(name + "@example.test", zone, CalendarWorkingPeriod.Weekdays());
    private static CalendarAvailability Room(string name, int seats = 8, CalendarBookingPolicy policy = CalendarBookingPolicy.Automatic) =>
        Person(name) with { Policy = policy, Capacity = seats };
    private static CalendarMeetingSearch Query => new(Owner, At(9), At(12), 30, 30);
    private static async Task<CalendarWorkspaceSession> CreateAsync(Folder folder)
    {
        var workspace = await CalendarSdk.OpenAsync(folder.Path);
        await workspace.SetAvailabilityAsync(Owner, Person("owner"), 0);
        return workspace;
    }

    [Fact]
    public async Task CrossZoneIntersectionIncludesBoundariesAndPrioritizesOptionalAttendance()
    {
        using var folder = new Folder();
        var s = await CreateAsync(folder);
        var east = await s.CreateAvailabilityCalendarAsync("上海", Person("east", "Asia/Shanghai"));
        var colleague = await s.CreateAvailabilityCalendarAsync("伙伴", Person("team"));
        var small = await s.CreateAvailabilityCalendarAsync("小会议室", Room("small", 2));
        var room = await s.CreateAvailabilityCalendarAsync("大会议室", Room("large", 10));
        await s.CreateEventAsync(colleague.Id, new("Personal", CalendarTiming.Timed(At(9).DateTime, At(9, 30).DateTime, "UTC")));
        var request = Query with { Required = [east.Id], Optional = [colleague.Id], Rooms = [small.Id, room.Id] };
        var result = await s.FindMeetingTimesAsync(request);
        Assert.Equal(new[] { At(9, 30), At(9) }, result.Candidates.Select(c => c.Start));
        Assert.Equal(result.FirstSlot.Select(member => member.CalendarId), result.Tracks.Select(track => track.CalendarId));
        Assert.Equal(CalendarAvailabilityStatus.Busy, result.Tracks.Single(t => t.CalendarId == colleague.Id).Intervals[0].Status);
        Assert.Equal(CalendarAvailabilityStatus.TooSmall, result.FirstSlot.Single(m => m.CalendarId == small.Id).Status);
        var candidate = result.Candidates[0];
        Assert.Equal(room.Id, candidate.RoomId);
        Assert.Equal(0, candidate.OptionalConflicts);
        Assert.Equal(1, result.Candidates[1].OptionalConflicts);
        Assert.Equal(17, candidate.Members[1].LocalStart.Hour);
        Assert.Equal(TimeSpan.FromHours(8), candidate.Members[1].LocalEnd.Offset);
        Assert.Equal(18, candidate.Members[1].LocalEnd.Hour);
        var booked = await s.ScheduleMeetingAsync(request, candidate, "设计评审");
        Assert.Equal(CalendarMeetingOutcome.Scheduled, booked.Outcome);
        Assert.Equal("大会议室", booked.Series!.Segments.Single().Schedule.Location);
        Assert.Equal(CalendarResponse.Accepted, booked.Series.Participants.Last().Response);
        var reopened = await CalendarSdk.OpenAsync(folder.Path);
        Assert.Equal(10, (await reopened.SnapshotAsync()).Calendars.Single(c => c.Id == room.Id).Availability!.Capacity);
        Assert.Equal(CalendarAvailabilityStatus.Busy, Assert.Single(await reopened.GetFreeBusyAsync(east.Id, At(9, 30), At(10))).Status);
        Assert.Equal(CalendarAvailabilityStatus.Free, Assert.Single(await reopened.GetFreeBusyAsync(room.Id, At(10), At(11))).Status);
    }

    [Fact]
    public async Task ConcurrentSubmissionsFromDifferentOrganizersCannotDoubleBookTheRoom()
    {
        using var folder = new Folder();
        var first = await CreateAsync(folder);
        var other = await first.CreateAvailabilityCalendarAsync("另一团队", Person("other"));
        var room = await first.CreateAvailabilityCalendarAsync("北厅", Room("north"));
        var second = await CalendarSdk.OpenAsync(folder.Path);
        var a = Query with { Rooms = [room.Id] };
        var b = a with { OrganizerCalendarId = other.Id };
        var one = (await first.FindMeetingTimesAsync(a)).Candidates[0];
        var two = (await second.FindMeetingTimesAsync(b)).Candidates[0];
        var bookings = await Task.WhenAll(first.ScheduleMeetingAsync(a, one, "甲"), second.ScheduleMeetingAsync(b, two, "乙"));
        Assert.Single(bookings, item => item.Outcome == CalendarMeetingOutcome.Scheduled);
        var conflict = Assert.Single(bookings, item => item.Outcome == CalendarMeetingOutcome.Conflict);
        Assert.Null(conflict.Series);
        Assert.Equal(CalendarAvailabilityStatus.Busy, conflict.CheckedSlot.Members.Last().Status);
        Assert.Single((await second.SnapshotAsync()).Events);
    }

    [Fact]
    public async Task PolicyChangeOptionalConflictAndProjectionTamperingRequireNewReview()
    {
        using var folder = new Folder();
        var s = await CreateAsync(folder);
        var attendee = await s.CreateAvailabilityCalendarAsync("成员", Person("member"));
        var room = await s.CreateAvailabilityCalendarAsync("西厅", Room("west"));
        var request = Query with { Rooms = [room.Id], Optional = [attendee.Id] };
        var found = await s.FindMeetingTimesAsync(request);
        var slot = found.Candidates[0];
        await Assert.ThrowsAsync<InvalidDataException>(() => s.ScheduleMeetingAsync(request, slot with { RoomId = null }, "missing"));
        await Assert.ThrowsAsync<InvalidDataException>(() => s.ScheduleMeetingAsync(request, slot with { Start = At(8), End = At(8, 30) }, "outside"));
        Assert.Equal(CalendarMeetingOutcome.AvailabilityChanged,
            (await s.ScheduleMeetingAsync(request, slot with { Members = slot.Members.RemoveAt(1) }, "changed")).Outcome);
        await s.CreateEventAsync(attendee.Id, new("New", Timing(9, 10)));
        Assert.Equal(CalendarMeetingOutcome.AvailabilityChanged, (await s.ScheduleMeetingAsync(request, slot, "changed")).Outcome);
        await s.SetAvailabilityAsync(room.Id, Room("west", policy: CalendarBookingPolicy.Closed), (await s.SnapshotAsync()).Revision);
        var declined = await s.ScheduleMeetingAsync(request, slot, "rejected");
        Assert.Equal(CalendarMeetingOutcome.RoomDeclined, declined.Outcome);
        Assert.Equal(CalendarAvailabilityStatus.Closed, declined.CheckedSlot.Members.Last().Status);
        Assert.Empty((await s.FindMeetingTimesAsync(request)).Candidates);
        Assert.Single((await s.SnapshotAsync()).Events);
    }

    [Fact]
    public async Task DeclineReleasesTheHoldAndRescheduleKeepsTheStableInvitation()
    {
        using var folder = new Folder();
        var s = await CreateAsync(folder);
        var room = await s.CreateAvailabilityCalendarAsync("会议室", Room("room", policy: CalendarBookingPolicy.ApprovalRequired));
        var request = Query with { Rooms = [room.Id] };
        var candidate = (await s.FindMeetingTimesAsync(request)).Candidates[0];
        var saved = await s.ScheduleMeetingAsync(request, candidate, "Planning");
        Assert.Equal(CalendarMeetingOutcome.AwaitingRoom, saved.Outcome);
        var series = saved.Series!;
        Assert.Equal(CalendarAvailabilityStatus.Busy, Assert.Single(await s.GetFreeBusyAsync(room.Id, At(9), At(9, 30))).Status);
        var declined = await s.RespondToRoomRequestAsync(series.Id, series.Revision, false);
        Assert.Equal(CalendarResponse.Declined, Assert.Single(declined.Participants).Response);
        Assert.Equal(CalendarAvailabilityStatus.Free, Assert.Single(await s.GetFreeBusyAsync(room.Id, At(9), At(9, 30))).Status);
        var rebook = request with { RescheduleSeriesId = series.Id, ExpectedRevision = declined.Revision };
        var choices = await s.FindMeetingTimesAsync(rebook);
        Assert.Equal(At(9), choices.Candidates[0].Start);
        var rescheduled = (await s.ScheduleMeetingAsync(rebook, choices.Candidates[1], "Planning")).Series!;
        Assert.Equal(series.Uid, rescheduled.Uid);
        Assert.Equal(series.Id, rescheduled.Id);
        Assert.Equal(1, rescheduled.Meeting!.Sequence);
        await Assert.ThrowsAsync<MailRevisionException>(() => s.ScheduleMeetingAsync(rebook, choices.Candidates[2], "stale"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.UpdateSeriesAsync(series.Id, rescheduled.Revision, new("bypass", Timing(11, 12))));
        var accepted = await s.RespondToRoomRequestAsync(series.Id, rescheduled.Revision, true);
        Assert.Equal(CalendarResponse.Accepted, accepted.Participants.Single().Response);
        var cancelled = await s.CancelMeetingAsync(accepted.Id, accepted.Revision);
        Assert.True(cancelled.IsCancelled);
        Assert.Equal(CalendarAvailabilityStatus.Free, Assert.Single(await s.GetFreeBusyAsync(room.Id, At(9), At(12))).Status);
        Assert.Single((await s.SnapshotAsync()).Events);
    }

    [Fact]
    public async Task ImportedRoomResponseIsVisibleAfterReopenAndOlderRepliesAndRequestsAreIgnored()
    {
        using var folder = new Folder();
        var s = await CreateAsync(folder);
        var room = await s.CreateAvailabilityCalendarAsync("中庭", Room("hall", policy: CalendarBookingPolicy.ApprovalRequired));
        var request = Query with { Rooms = [room.Id] };
        var slot = (await s.FindMeetingTimesAsync(request)).Candidates[0];
        var meeting = (await s.ScheduleMeetingAsync(request, slot, "季度评审")).Series!;
        var receipt = $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nMETHOD:REPLY\r\nBEGIN:VEVENT\r\nUID:{meeting.Uid}\r\n" +
            "DTSTAMP:20350101T080000Z\r\nSEQUENCE:0\r\nORGANIZER:mailto:owner@example.test\r\n" +
            "ATTENDEE;CUTYPE=ROOM;PARTSTAT=DECLINED:mailto:hall@example.test\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var parsed = await s.ImportIcsAsync(new MemoryStream(Encoding.UTF8.GetBytes(receipt)), Owner);
        Assert.Equal(meeting.Id, Assert.Single(parsed.SeriesIds));
        var stale = await s.ImportIcsAsync(new MemoryStream(Encoding.UTF8.GetBytes(receipt.Replace("DECLINED", "ACCEPTED"))), Owner);
        Assert.Equal(1, stale.Ignored);
        var foreign = await s.ApplyInvitationAsync(Owner, new(CalendarInvitationMethod.Cancel, meeting.Uid, meeting.Organizer!, 2, At(11)));
        Assert.Equal(CalendarInvitationDisposition.Unauthorized, foreign.Disposition);
        var reopened = await CalendarSdk.OpenAsync(folder.Path);
        var result = Assert.Single((await reopened.SnapshotAsync()).Events);
        Assert.Equal(CalendarResponse.Declined, Assert.Single(result.Participants).Response);
        Assert.Equal(CalendarAvailabilityStatus.Free, Assert.Single(await reopened.GetFreeBusyAsync(room.Id, At(9), At(10))).Status);
    }

    [Fact]
    public async Task DstOverlapYieldsTwoDistinctSlotsAndTheSpringGapHasNoFictitiousMinutes()
    {
        using var folder = new Folder();
        var s = await CalendarSdk.OpenAsync(folder.Path);
        const string zone = "America/New_York";
        await s.SetAvailabilityAsync(Owner, new("host@example.test", zone, [new(DayOfWeek.Sunday, 60, 180)]), 0);
        var autumn = new DateTimeOffset(2026, 11, 1, 5, 0, 0, TimeSpan.Zero);
        var search = new CalendarMeetingSearch(Owner, autumn, autumn.AddHours(3), 30, 30);
        var result = await s.FindMeetingTimesAsync(search);
        Assert.Equal(6, result.Candidates.Length);
        var first = result.Candidates[0].Members[0].LocalStart;
        var later = result.Candidates[2].Members[0].LocalStart;
        Assert.Equal(first.DateTime, later.DateTime);
        Assert.NotEqual(first.Offset, later.Offset);
        var booked = await s.ScheduleMeetingAsync(search, result.Candidates[2], "Later hour");
        Assert.Equal(CalendarWallResolution.LaterOverlap, booked.Series!.Segments.Single().Schedule.Timing.Start.Resolution);
        var spring = new DateTimeOffset(2026, 3, 8, 6, 0, 0, TimeSpan.Zero);
        var next = await s.FindMeetingTimesAsync(search with { Earliest = spring, Latest = spring.AddHours(3) });
        Assert.Equal(2, next.Candidates.Length);
        Assert.All(next.Candidates, c => Assert.Equal(1, c.Members[0].LocalStart.Hour));
    }

    [Fact]
    public async Task FreeBusyHonorsRecurringChangesSplitShiftsAllDayAndTransparentImports()
    {
        using var folder = new Folder();
        var s = await CreateAsync(folder);
        var user = await s.CreateAvailabilityCalendarAsync("上海", Person("east", "Asia/Shanghai") with
        {
            Hours = [new(DayOfWeek.Monday, 540, 720), new(DayOfWeek.Monday, 780, 1080), new(DayOfWeek.Tuesday, 540, 1080)]
        });
        var series = await s.CreateEventAsync(user.Id, new("Private", Timing(1, 2), new(CalendarFrequency.Daily, Count: 5)));
        await s.SetOccurrenceAsync(new(series.Id, new(2035, 1, 1)), series.Revision, new("Moved", Timing(2, 3)));
        await s.CreateEventAsync(user.Id, new("Holiday", CalendarTiming.AllDay(new(2035, 1, 2), new(2035, 1, 3), "UTC")));
        var data = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:free@example.test\r\n" +
            "DTSTART:20350101T030000Z\r\nDTEND:20350101T040000Z\r\nTRANSP:TRANSPARENT\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        await s.ImportIcsAsync(new MemoryStream(Encoding.UTF8.GetBytes(data)), user.Id);
        var intervals = await s.GetFreeBusyAsync(user.Id, At(1), At(6));
        Assert.Equal(new[] { CalendarAvailabilityStatus.Free, CalendarAvailabilityStatus.Busy, CalendarAvailabilityStatus.Free,
            CalendarAvailabilityStatus.OutsideHours, CalendarAvailabilityStatus.Free }, intervals.Select(v => v.Status));
        Assert.Equal(At(2), intervals[1].Start);
        Assert.Equal(At(3), intervals[1].End);
        Assert.Equal(CalendarAvailabilityStatus.Busy, Assert.Single(await s.GetFreeBusyAsync(user.Id, At(1, 0, 2), At(10, 0, 2))).Status);
        Assert.DoesNotContain("Private", intervals[1].ToString());
    }

    [Fact]
    public async Task RejectsInvalidAndStaleInputAndDoesNotCommitWhenCancelled()
    {
        using var folder = new Folder();
        var s = await CreateAsync(folder);
        var revision = (await s.SnapshotAsync()).Revision;
        await Assert.ThrowsAsync<MailRevisionException>(() => s.SetAvailabilityAsync(Owner, Person("owner"), 0));
        await Assert.ThrowsAsync<InvalidDataException>(() => s.CreateAvailabilityCalendarAsync("Dup", Person("OWNER")));
        await Assert.ThrowsAsync<InvalidDataException>(() => s.CreateAvailabilityCalendarAsync("Invalid", Person("person") with
            { Hours = [new(DayOfWeek.Monday, 480, 720), new(DayOfWeek.Monday, 610, 870)] }));
        await Assert.ThrowsAsync<InvalidDataException>(() => s.CreateAvailabilityCalendarAsync("Invalid", Room("small", 0)));
        await Assert.ThrowsAsync<InvalidDataException>(() => s.FindMeetingTimesAsync(Query with { Required = [Owner] }));
        await Assert.ThrowsAsync<ArgumentException>(() => s.FindMeetingTimesAsync(Query with { StepMinutes = 0 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.FindMeetingTimesAsync(Query with { Latest = At(10).AddDays(32) }));
        var choice = (await s.FindMeetingTimesAsync(Query)).Candidates[0];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.ScheduleMeetingAsync(Query, choice, "canceled",
            cancellationToken: new CancellationToken(true)));
        Assert.Equal(revision, (await s.SnapshotAsync()).Revision);
    }

    private sealed class Folder : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("works-schedule-");
        internal string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(true);
    }
}
