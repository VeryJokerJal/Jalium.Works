using Jalium.Works.Mail;

internal static class CalendarSchedulingExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("works-meeting-");
        try
        {
            var session = await CalendarSdk.OpenAsync(directory.FullName, token);
            var owner = CalendarSdk.LocalCalendarId;
            var hours = CalendarWorkingPeriod.Weekdays();
            await session.SetAvailabilityAsync(owner, new("host@example.test", "UTC", hours), 0, token);
            var participant = await session.CreateAvailabilityCalendarAsync("Local team",
                new("team@example.test", "UTC", hours), cancellationToken: token);
            var room = await session.CreateAvailabilityCalendarAsync("Studio",
                new("studio@example.test", "UTC", hours, CalendarBookingPolicy.ApprovalRequired, 4), cancellationToken: token);
            var start = new DateTimeOffset(2035, 1, 1, 9, 0, 0, TimeSpan.Zero);
            var search = new CalendarMeetingSearch(owner, start, start.AddHours(2)) { Required = [participant.Id], Rooms = [room.Id] };
            var times = await session.FindMeetingTimesAsync(search, token);
            var selected = times.Candidates.First();
            var booking = await session.ScheduleMeetingAsync(search, selected, "Product review", cancellationToken: token);
            if (booking.Outcome != CalendarMeetingOutcome.AwaitingRoom || booking.Series is not { } saved || times.Tracks.Length != 3)
                throw new InvalidDataException("The room should have been held for local approval.");
            var reopened = await CalendarSdk.OpenAsync(directory.FullName, token);
            var duplicate = await reopened.ScheduleMeetingAsync(search, selected, "Conflicting request", cancellationToken: token);
            var rejected = await reopened.RespondToRoomRequestAsync(saved.Id, saved.Revision, false, token);
            var availability = await reopened.GetFreeBusyAsync(room.Id, start, start.AddHours(2), token);
            if (duplicate.Outcome != CalendarMeetingOutcome.Conflict || rejected.Participants.Last().Response != CalendarResponse.Declined ||
                availability.Single().Status != CalendarAvailabilityStatus.Free || (await reopened.SnapshotAsync(token)).Events.Length != 1)
                throw new InvalidDataException("Room conflict checking or the release after a refusal failed.");
            Console.WriteLine("WORKS_CALENDAR_SCHEDULING_OK");
        }
        finally { directory.Delete(recursive: true); }
    }
}
