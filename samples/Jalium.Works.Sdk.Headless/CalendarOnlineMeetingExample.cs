using Jalium.Works.Mail;

internal static class CalendarOnlineMeetingExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("works-online-meeting-");
        try
        {
            var calendar = await CalendarSdk.OpenAsync(directory.FullName, token);
            var owner = CalendarSdk.LocalCalendarId;
            await calendar.SetAvailabilityAsync(owner, new("host@example.test", "UTC", CalendarWorkingPeriod.Weekdays()), 0, token);
            var start = new DateTimeOffset(2035, 1, 1, 9, 0, 0, TimeSpan.Zero);
            var query = new CalendarMeetingSearch(owner, start, start.AddHours(3));
            var slots = await calendar.FindMeetingTimesAsync(query, token);
            var local = (await calendar.ScheduleMeetingAsync(query, slots.Candidates[0], "Review", cancellationToken: token)).Series!;
            var provider = new OfflineProvider();
            var online = await calendar.SyncOnlineMeetingAsync(local.Id, local.Revision, provider, token);

            var reopened = await CalendarSdk.OpenAsync(directory.FullName, token);
            var change = query with { RescheduleSeriesId = online.Id, ExpectedRevision = online.Revision };
            var next = (await reopened.FindMeetingTimesAsync(change, token)).Candidates[1];
            var moved = (await reopened.ScheduleMeetingAsync(change, next, "Updated review", cancellationToken: token)).Series!;
            var synced = await reopened.SyncOnlineMeetingAsync(moved.Id, moved.Revision, provider, token);
            var duplicate = await reopened.SyncOnlineMeetingAsync(synced.Id, synced.Revision, provider, token);
            if (duplicate.Revision != synced.Revision || synced.OnlineMeeting != online.OnlineMeeting ||
                moved.OnlineMeeting?.State != CalendarOnlineMeetingState.UpdatePending ||
                provider.Creates != 1 || provider.Updates != 1 || provider.Last?.Start != next.Start)
                throw new InvalidDataException("Rescheduling must update the same online meeting.");

            var cancelled = await reopened.CancelMeetingAsync(synced.Id, synced.Revision, token);
            var done = await calendar.DeleteOnlineMeetingAsync(cancelled.Id, cancelled.Revision, provider, cancellationToken: token);
            if (!done.IsCancelled || done.OnlineMeeting is not null || provider.Deletes != 1)
                throw new InvalidDataException("Cancellation must retain work until the online meeting is removed.");
            Console.WriteLine("WORKS_CALENDAR_ONLINE_OK");
        }
        finally { directory.Delete(recursive: true); }
    }

    // Offline stand-in for one organizer. No token, network traffic or invitation is required.
    private sealed class OfflineProvider : ICalendarOnlineMeetingProvider
    {
        private static readonly CalendarMeetingEndpoint Endpoint = new("offline-1", "https://rooms.example.test/join/1");
        public string ProviderId => "example";
        internal CalendarOnlineMeetingRequest? Last { get; private set; }
        internal int Creates, Updates, Deletes;

        public Task<CalendarMeetingAccount> GetAccountAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new CalendarMeetingAccount("account-1", "host@example.test"));

        public Task<CalendarMeetingEndpoint> CreateOrGetAsync(CalendarOnlineMeetingRequest request, CancellationToken cancellationToken)
        {
            if (Last is null) Creates++;
            else Verify(Endpoint.RemoteId, request.ExternalId);
            Last = request;
            return Task.FromResult(Endpoint);
        }

        public Task<CalendarMeetingEndpoint> UpdateAsync(string remoteId, CalendarOnlineMeetingRequest request,
            CancellationToken cancellationToken)
        {
            Verify(remoteId, request.ExternalId);
            Last = request;
            Updates++;
            return Task.FromResult(Endpoint);
        }

        public Task DeleteAsync(string remoteId, Guid externalId, CancellationToken cancellationToken)
        {
            if (Last is null) return Task.CompletedTask;
            Verify(remoteId, externalId);
            Last = null;
            Deletes++;
            return Task.CompletedTask;
        }

        private void Verify(string remoteId, Guid id)
        {
            if (remoteId != Endpoint.RemoteId || id != Last?.ExternalId)
                throw new InvalidOperationException("Unexpected online meeting identity.");
        }
    }
}
