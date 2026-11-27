using System.Text;
using Jalium.Works.Mail;

namespace Jalium.Works.Tests;

public sealed class CalendarWorkspaceTests
{
    private const string Eastern = "America/New_York";

    [Fact]
    public void DstGapAndOverlapPersistAnExplicitResolution()
    {
        var gap = CalendarWallTime.Resolve(new(2026, 3, 8, 2, 30, 0), Eastern);
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 7, 30, 0, TimeSpan.Zero), gap.Instant);
        Assert.Equal(CalendarWallResolution.GapBeforeTransition, gap.Resolution);
        var overlap = new DateTime(2026, 11, 1, 1, 30, 0);
        var earlier = CalendarWallTime.Resolve(overlap, Eastern);
        var later = CalendarWallTime.Resolve(overlap, Eastern, preferLaterOverlap: true);
        Assert.Equal(CalendarWallResolution.EarlierOverlap, earlier.Resolution);
        Assert.Equal(CalendarWallResolution.LaterOverlap, later.Resolution);
        Assert.Equal(TimeSpan.FromHours(1), later.Instant - earlier.Instant);
        Assert.Equal(later, CalendarWallTime.FromInstant(later.Instant, Eastern));
    }

    [Fact]
    public async Task WeeklyWallClockSurvivesDstAndViewerZonesWhileAllDayUsesCivilDates()
    {
        using var directory = new Sandbox();
        var session = await CalendarSdk.OpenAsync(directory.Path);
        var work = await session.CreateCalendarAsync("Work", "#15416B");
        var review = await session.CreateEventAsync(work.Id, new("Sunday review", Timing(2026, 3, 1, 9, Eastern),
            new(CalendarFrequency.Weekly, Count: 3, Weekdays: [DayOfWeek.Sunday])));
        var holiday = await session.CreateEventAsync(CalendarSdk.LocalCalendarId, new("Civil holiday", CalendarTiming.AllDay(new(2026, 3, 8), new(2026, 3, 9), Eastern)));
        session = await CalendarSdk.OpenAsync(directory.Path);
        var range = CalendarViewRange.For(CalendarViewMode.Month, new(2026, 3, 9));
        var local = await session.GetOccurrencesAsync(range, Eastern);
        var utc = await session.GetOccurrencesAsync(range, "UTC", [work.Id]);
        Assert.Equal(new[] { 14, 13, 13 }, utc.Select(value => value.DisplayStart.Hour));
        Assert.Equal(new[] { 9, 9, 9 }, local.Where(value => value.Key.SeriesId == review.Id).Select(value => value.DisplayStart.Hour));
        var pacific = await session.GetOccurrencesAsync(range, "Pacific/Honolulu");
        Assert.Equal(8, Assert.Single(pacific, value => value.Key.SeriesId == holiday.Id).DisplayStart.Day);
        Assert.Equal(utc.Select(value => value.Timing.Start.Instant), pacific.Where(value => value.Key.SeriesId == review.Id).Select(value => value.Timing.Start.Instant));
    }

    [Fact]
    public async Task ExceptionsSplitAndUpdatesCannotResurrectTombstones()
    {
        using var directory = new Sandbox();
        var session = await CalendarSdk.OpenAsync(directory.Path);
        var schedule = new CalendarSchedule("Standing review", Timing(2026, 11, 1, 9), new(CalendarFrequency.Daily, Count: 8));
        var original = await session.CreateEventAsync(CalendarSdk.LocalCalendarId, schedule);
        var removed = new CalendarOccurrenceKey(original.Id, new(2026, 11, 3));
        var moved = new CalendarOccurrenceKey(original.Id, new(2026, 11, 4));
        var afterDelete = await session.SetOccurrenceAsync(removed, original.Revision, null);
        var afterMove = await session.SetOccurrenceAsync(moved, afterDelete.Revision, new("Special review", Timing(2026, 11, 7, 12)));
        var split = await session.SplitFutureAsync(new(original.Id, new(2026, 11, 5)), afterMove.Revision,
            schedule with { Timing = Timing(2026, 11, 5, 11), Recurrence = new(CalendarFrequency.Daily, Count: 4) });
        var range = new CalendarViewRange(new(2026, 11, 1), new(2026, 11, 9));
        var results = await session.GetOccurrencesAsync(range, "UTC");
        Assert.DoesNotContain(results, value => value.Key == removed);
        Assert.Equal(7, Assert.Single(results, value => value.Key == moved).DisplayStart.Day);
        Assert.Equal(11, Assert.Single(results, value => value.Key.OriginalDate.Day == 5).DisplayStart.Hour);
        Assert.Equal(9, Assert.Single(results, value => value.Key.OriginalDate.Day == 2).DisplayStart.Hour);
        await session.UpdateSeriesAsync(original.Id, split.Revision, schedule with { Timing = Timing(2026, 11, 1, 10) });
        await Assert.ThrowsAsync<MailRevisionException>(() => session.SetOccurrenceAsync(removed, split.Revision, null));
        session = await CalendarSdk.OpenAsync(directory.Path);
        results = await session.GetOccurrencesAsync(range, "UTC");
        Assert.DoesNotContain(results, value => value.Key == removed);
        var movedOnlyRange = await session.GetOccurrencesAsync(new(new(2026, 11, 7), new(2026, 11, 8)), "UTC");
        Assert.True(Assert.Single(movedOnlyRange, value => value.Key == moved).IsException);
    }

    [Fact]
    public async Task FollowingDeletionPersistsAcrossRuleUpdatesAndRetainsEarlierExceptions()
    {
        using var directory = new Sandbox();
        var session = await CalendarSdk.OpenAsync(directory.Path);
        var schedule = new CalendarSchedule("Rehearsal", Timing(2026, 11, 1, 9), new(CalendarFrequency.Daily, Count: 9));
        var created = await session.CreateEventAsync(CalendarSdk.LocalCalendarId, schedule);
        var past = new CalendarOccurrenceKey(created.Id, new(2026, 11, 2));
        var cutoff = new CalendarOccurrenceKey(created.Id, new(2026, 11, 5));
        var revised = await session.SetOccurrenceAsync(past, created.Revision, new("Moved earlier rehearsal", Timing(2026, 11, 4, 11)));
        var context = Assert.IsType<CalendarEventContext>(await session.GetEventAsync(cutoff, Eastern));
        Assert.Equal(revised.Revision, context.Series.Revision);
        Assert.Equal(4, context.Occurrence.DisplayStart.Hour);
        var cancelled = await session.DeleteLocalEventAsync(cutoff, revised.Revision, CalendarEditScope.Following);
        Assert.Equal(cutoff.OriginalDate, cancelled.CancelledFrom);
        await Assert.ThrowsAsync<MailRevisionException>(() => session.UpdateSeriesAsync(created.Id, revised.Revision, schedule));
        await session.UpdateSeriesAsync(created.Id, cancelled.Revision, schedule with { Title = "New rehearsal plan" });

        var reopened = await CalendarSdk.OpenAsync(directory.Path);
        var remaining = await reopened.GetOccurrencesAsync(new(new(2026, 11, 1), new(2026, 11, 10)), "UTC");
        Assert.Equal(4, remaining.Length);
        Assert.All(remaining, value => Assert.True(value.Key.OriginalDate < cutoff.OriginalDate));
        var exception = Assert.Single(remaining, entry => entry.Key == past);
        Assert.True(exception.IsException);
        Assert.Equal(4, exception.DisplayStart.Day);
        Assert.Null(await reopened.GetEventAsync(cutoff, "UTC"));
    }

    [Fact]
    public async Task CalendarReminderInboxIsDurableDeduplicatedAndFollowsCancelledEvents()
    {
        using var directory = new Sandbox();
        var session = await CalendarSdk.OpenAsync(directory.Path);
        var after = new DateTimeOffset(2026, 5, 7, 8, 0, 0, TimeSpan.Zero);
        var through = after.AddHours(1);
        var schedule = new CalendarSchedule("Packing review", Timing(2026, 5, 7, 9), ReminderMinutes: 15);
        var eventA = await session.CreateEventAsync(CalendarSdk.LocalCalendarId, schedule);
        var eventB = await session.CreateEventAsync(CalendarSdk.LocalCalendarId, schedule with { Title = "Stock review" });
        var keyA = new CalendarOccurrenceKey(eventA.Id, new(2026, 5, 7));
        var keyB = new CalendarOccurrenceKey(eventB.Id, new(2026, 5, 7));

        var peer = await CalendarSdk.OpenAsync(directory.Path);
        var views = await Task.WhenAll(session.RefreshReminderInboxAsync(after, through, "UTC"),
            peer.RefreshReminderInboxAsync(after, through, Eastern));
        Assert.All(views, view => Assert.Equal(2, view.Select(entry => entry.Occurrence.Key).Distinct().Count()));
        Assert.All(views[0], entry => Assert.Equal(through.AddMinutes(-15), entry.Due));
        Assert.Equal(5, Assert.Single(views[1], entry => entry.Occurrence.Key == keyA).Occurrence.DisplayStart.Hour);
        Assert.Empty(await peer.ClaimDueRemindersAsync(after, through));

        Assert.True(await peer.DismissReminderAsync(keyB));
        Assert.False(await session.DismissReminderAsync(keyB));
        var reopened = await CalendarSdk.OpenAsync(directory.Path);
        var pending = Assert.Single(await reopened.RefreshReminderInboxAsync(after, through, "UTC"));
        Assert.Equal(keyA, pending.Occurrence.Key);
        await reopened.DeleteLocalEventAsync(keyA, eventA.Revision, CalendarEditScope.Occurrence);
        Assert.Empty(await reopened.RefreshReminderInboxAsync(after, through, "UTC"));
    }

    [Fact]
    public async Task ReplayedCalendarFilePreservesLocalChangesToTheImportedSeries()
    {
        using var directory = new Sandbox();
        var session = await CalendarSdk.OpenAsync(directory.Path);
        const string calendar = """
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:branch-review@example.test
            SEQUENCE:2
            DTSTAMP:20260202T090000Z
            DTSTART:20260309T090000Z
            DTEND:20260309T100000Z
            RRULE:FREQ=DAILY;COUNT=5
            SUMMARY:Field review
            END:VEVENT
            END:VCALENDAR
            """;
        var initial = await ImportAsync(session, calendar);
        var id = Assert.Single(initial.SeriesIds);
        var existing = Assert.Single((await session.SnapshotAsync()).Events);
        var edited = await session.SplitFutureAsync(new(id, new(2026, 3, 10)), existing.Revision,
            new("Updated review", Timing(2026, 3, 10, 11), new(CalendarFrequency.Daily, Count: 4)));
        var reopened = await CalendarSdk.OpenAsync(directory.Path);
        var prior = (await reopened.SnapshotAsync()).Revision;
        Assert.Equal(1, (await ImportAsync(reopened, calendar)).Ignored);
        Assert.Equal(1, (await ImportAsync(reopened, calendar.Replace("SEQUENCE:2", "SEQUENCE:1", StringComparison.Ordinal))).Ignored);
        var retained = await reopened.SnapshotAsync();
        Assert.Equal(prior, retained.Revision);
        var item = Assert.Single(retained.Events);
        Assert.Equal(edited.Revision, item.Revision);
        Assert.Equal("Updated review", item.Segments[1].Schedule.Title);

        static async Task<CalendarImportResult> ImportAsync(CalendarWorkspaceSession owner, string text)
        {
            using var source = new MemoryStream(Encoding.UTF8.GetBytes(text));
            return await owner.ImportIcsAsync(source, CalendarSdk.LocalCalendarId);
        }
    }

    [Fact]
    public async Task OpeningSchemaOneKeepsLegacyClaimsAndDoesNotRewriteUntilNewData()
    {
        using var directory = new Sandbox();
        var session = await CalendarSdk.OpenAsync(directory.Path);
        var future = Timing(2026, 7, 12, 9);
        var after = future.Start.Instant.AddHours(-1);
        var through = future.Start.Instant;
        var original = await session.CreateEventAsync(CalendarSdk.LocalCalendarId, new("Existing review", future, ReminderMinutes: 20));
        Assert.Single(await session.ClaimDueRemindersAsync(after, through));
        string path = Path.Combine(directory.Path, "calendar.json");
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        legacy["Schema"] = 1;
        Assert.True(legacy.Remove("Inbox"));
        Assert.True(legacy.Remove("Imports"));
        await File.WriteAllTextAsync(path, legacy.ToJsonString());
        var preserved = await File.ReadAllBytesAsync(path);

        var loaded = await CalendarSdk.OpenAsync(directory.Path);
        Assert.Equal(original.Id, Assert.Single((await loaded.SnapshotAsync()).Events).Id);
        Assert.Empty(await loaded.RefreshReminderInboxAsync(after, through, "UTC"));
        Assert.Equal(preserved, await File.ReadAllBytesAsync(path));
        await loaded.CreateEventAsync(CalendarSdk.LocalCalendarId, new("New review", future, ReminderMinutes: 10));
        var inbox = Assert.Single(await loaded.RefreshReminderInboxAsync(after, through, "UTC"));
        Assert.Equal("New review", inbox.Occurrence.Title);
        var upgraded = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        Assert.Equal(2, upgraded["Schema"]!.GetValue<int>());
    }

    [Fact]
    public async Task MonthlyAndYearlyRulesSkipInvalidDatesWithoutConsumingCount()
    {
        using var directory = new Sandbox();
        var session = await CalendarSdk.OpenAsync(directory.Path);
        var month = await session.CreateEventAsync(CalendarSdk.LocalCalendarId, new("Month end", Timing(2026, 1, 31, 8),
            new(CalendarFrequency.Monthly, Count: 3)));
        var leap = await session.CreateEventAsync(CalendarSdk.LocalCalendarId, new("Leap meeting", Timing(2024, 2, 29, 10),
            new(CalendarFrequency.Yearly, Count: 2)));
        var months = await session.GetOccurrencesAsync(new(new(2026, 1, 1), new(2026, 7, 1)), "UTC");
        Assert.Equal(new[] { 1, 3, 5 }, months.Where(value => value.Key.SeriesId == month.Id).Select(value => value.DisplayStart.Month));
        var last = Assert.Single(await session.GetOccurrencesAsync(new(new(2028, 2, 1), new(2028, 3, 1)), "UTC"));
        Assert.Equal(leap.Id, last.Key.SeriesId);
        Assert.Equal(29, last.DisplayStart.Day);
    }

    [Fact]
    public async Task AnnualOrdinalExpandsAcrossTheYearAndForgeriesDoNotEnterTheStore()
    {
        using var directory = new Sandbox();
        var session = await CalendarSdk.OpenAsync(directory.Path);
        var timing = Timing(2026, 12, 25, 10);
        var original = new CalendarSchedule("Last Friday", timing,
            new(CalendarFrequency.Yearly, Count: 2, OrdinalWeekday: DayOfWeek.Friday, Ordinal: -1));
        var eventSource = await session.CreateEventAsync(CalendarSdk.LocalCalendarId, original);
        var range = CalendarViewRange.For(CalendarViewMode.Month, new(2027, 12, 1));
        var occurrence = Assert.Single(await session.GetOccurrencesAsync(range, "UTC"));
        Assert.Equal(eventSource.Id, occurrence.Key.SeriesId);
        Assert.Equal(31, occurrence.DisplayStart.Day);
        var wrong = timing with { Start = timing.Start with { Instant = timing.Start.Instant.AddMinutes(-45) } };
        Assert.Throws<InvalidDataException>(() => { _ = session.CreateEventAsync(CalendarSdk.LocalCalendarId, new("Wrong instant", wrong)); });
        Assert.Single((await session.SnapshotAsync()).Events);
    }

    [Fact]
    public async Task OrganizerSequenceResponsesCancellationAndRemindersAreIdempotent()
    {
        using var directory = new Sandbox();
        var session = await CalendarSdk.OpenAsync(directory.Path);
        var date = new DateTimeOffset(2026, 7, 7, 9, 0, 0, TimeSpan.Zero);
        var request = new CalendarInvitation(CalendarInvitationMethod.Request, "design-review@example.test", "host@example.test", 2,
            date.AddDays(-5), new("Review", Timing(2026, 7, 7, 10), ReminderMinutes: 30),
            [new("guest@example.test"), new("room@example.test", Role: CalendarParticipantRole.Resource)]);
        Guid target = CalendarSdk.LocalCalendarId;
        Assert.Equal(CalendarInvitationDisposition.Applied, (await session.ApplyInvitationAsync(target, request)).Disposition);
        var original = await session.SnapshotAsync();
        Assert.Equal(CalendarInvitationDisposition.DuplicateOrStale, (await session.ApplyInvitationAsync(target, request)).Disposition);
        Assert.Equal(CalendarInvitationDisposition.DuplicateOrStale, (await session.ApplyInvitationAsync(target, request with { Sequence = 1, Stamp = date })).Disposition);
        Assert.Equal(original.Revision, (await session.SnapshotAsync()).Revision);
        var reply = new CalendarInvitation(CalendarInvitationMethod.Reply, request.Uid, request.Organizer, 2, date.AddDays(-1),
            Reply: new("guest@example.test", Response: CalendarResponse.Accepted));
        Assert.Equal(CalendarInvitationDisposition.Applied, (await session.ApplyInvitationAsync(target, reply)).Disposition);
        Assert.Equal(CalendarInvitationDisposition.DuplicateOrStale, (await session.ApplyInvitationAsync(target, reply)).Disposition);
        Assert.Equal(CalendarResponse.Accepted, Assert.Single((await session.SnapshotAsync()).Events[0].Participants,
            value => value.Address == "guest@example.test").Response);
        Assert.Single(await session.ClaimDueRemindersAsync(date, date.AddHours(1)));
        var reopened = await CalendarSdk.OpenAsync(directory.Path);
        Assert.Empty(await reopened.ClaimDueRemindersAsync(date, date.AddHours(1)));
        var cancel = new CalendarInvitation(CalendarInvitationMethod.Cancel, request.Uid, request.Organizer, 2, date);
        Assert.Equal(CalendarInvitationDisposition.Unauthorized, (await reopened.ApplyInvitationAsync(target, cancel with { Organizer = "other@example.test" })).Disposition);
        Assert.Equal(CalendarInvitationDisposition.Applied, (await reopened.ApplyInvitationAsync(target, cancel)).Disposition);
        Assert.Equal(CalendarInvitationDisposition.DuplicateOrStale, (await reopened.ApplyInvitationAsync(target, request with { Stamp = date.AddHours(1) })).Disposition);
        Assert.Empty(await reopened.GetOccurrencesAsync(CalendarViewRange.For(CalendarViewMode.Day, new(2026, 7, 7)), "UTC"));
        Assert.Equal(CalendarInvitationDisposition.Applied, (await reopened.ApplyInvitationAsync(target, request with { Sequence = 3, Stamp = date.AddHours(2) })).Disposition);
        Assert.Empty(await reopened.ClaimDueRemindersAsync(date, date.AddHours(1)));
    }

    [Fact]
    public async Task IcsImportKeepsTimezoneOverridesAndNativeExclusionsAndRejectsUnsupportedBatchAtomically()
    {
        using var directory = new Sandbox();
        var session = await CalendarSdk.OpenAsync(directory.Path);
        const string native = """
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:weekly@example.test
            DTSTAMP:20260202T100000Z
            DTSTART;TZID=America/New_York:20260301T090000
            DTEND;TZID=America/New_York:20260301T100000
            SUMMARY:Design\, review
            DESCRIPTION:First line\nSecond
             line
            RRULE:FREQ=WEEKLY;BYDAY=SU;COUNT=4
            EXDATE;TZID=America/New_York:20260308T090000
            BEGIN:VALARM
            ACTION:DISPLAY
            TRIGGER:-PT15M
            END:VALARM
            END:VEVENT
            BEGIN:VEVENT
            UID:weekly@example.test
            RECURRENCE-ID;TZID=America/New_York:20260315T090000
            DTSTART;TZID=America/New_York:20260316T110000
            DTEND;TZID=America/New_York:20260316T120000
            SUMMARY:Moved review
            END:VEVENT
            END:VCALENDAR
            """;
        var imported = await session.ImportIcsAsync(Ics(native), CalendarSdk.LocalCalendarId);
        var id = Assert.Single(imported.SeriesIds);
        Assert.Equal(0, imported.Ignored);
        var values = await session.GetOccurrencesAsync(CalendarViewRange.For(CalendarViewMode.Month, new(2026, 3, 1)), "UTC");
        Assert.Equal(new[] { 1, 16, 22 }, values.Select(value => value.DisplayStart.Day));
        Assert.Equal(new[] { 14, 15, 13 }, values.Select(value => value.DisplayStart.Hour));
        Assert.Equal("Design, review", values[0].Title);
        Assert.Equal("First line\nSecondline", values[0].Notes);
        Assert.Equal(15, values[0].ReminderMinutes);
        var retry = await session.ImportIcsAsync(Ics(native), CalendarSdk.LocalCalendarId);
        Assert.Equal(id, Assert.Single(retry.SeriesIds));
        Assert.Equal(2, retry.Ignored);
        Assert.Equal(1, (await session.SnapshotAsync()).Revision);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ImportIcsAsync(Ics(native.Replace("COUNT=4", "COUNT=4;BYSETPOS=1")), CalendarSdk.LocalCalendarId));
        Assert.Equal(1, (await session.SnapshotAsync()).Revision);
    }

    private static CalendarTiming Timing(int year, int month, int day, int hour, string zone = "UTC") =>
        CalendarTiming.Timed(new(year, month, day, hour, 0, 0), new(year, month, day, hour + 1, 0, 0), zone);

    private static MemoryStream Ics(string message) => new(Encoding.UTF8.GetBytes(message.ReplaceLineEndings("\r\n") + "\r\n"));

    private sealed class Sandbox : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "works-calendar-test-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
