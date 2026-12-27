using System.Net;
using System.Text.Json.Nodes;
using Jalium.Works.Mail;

namespace Jalium.Works.Tests;

public sealed class CalendarOnlineMeetingTests
{
    private static readonly DateTimeOffset Start = new(2035, 1, 1, 9, 0, 0, TimeSpan.Zero);
    private static CalendarMeetingSearch Search => new(CalendarSdk.LocalCalendarId, Start, Start.AddHours(3), 30, 30);

    private sealed class Scenario : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("works-online-");
        internal string Path => _directory.FullName;

        internal async Task<(CalendarWorkspaceSession Session, CalendarSeries Meeting)> BookAsync()
        {
            var session = await CalendarSdk.OpenAsync(Path);
            var hours = CalendarWorkingPeriod.Weekdays();
            await session.SetAvailabilityAsync(CalendarSdk.LocalCalendarId, new("host@example.test", "UTC", hours), 0);
            var room = await session.CreateAvailabilityCalendarAsync("Studio",
                new("studio@example.test", "UTC", hours, CalendarBookingPolicy.ApprovalRequired, 8));
            var search = Search with { Rooms = [room.Id] };
            var slot = (await session.FindMeetingTimesAsync(search)).Candidates.First();
            return (session, (await session.ScheduleMeetingAsync(search, slot, "年度进度", "sensitive-notes")).Series!);
        }

        internal async Task<CalendarSeries> ReadAsync() =>
            Assert.Single((await (await CalendarSdk.OpenAsync(Path)).SnapshotAsync()).Events);

        public void Dispose() => _directory.Delete(true);
    }

    private static async Task<CalendarSeries> MoveAsync(CalendarWorkspaceSession session, CalendarSeries meeting,
        int offset = 1, string title = "季度总结")
    {
        var search = Search with { RescheduleSeriesId = meeting.Id, ExpectedRevision = meeting.Revision, Rooms = [meeting.Meeting!.RoomId!.Value] };
        var slot = (await session.FindMeetingTimesAsync(search)).Candidates[offset];
        return (await session.ScheduleMeetingAsync(search, slot, title, "different-notes")).Series!;
    }

    [Fact]
    public async Task LostCreateAndPatchResponsesReuseTheSameExternalIdAfterReopening()
    {
        using var context = new Scenario();
        var (s, meeting) = await context.BookAsync();
        var graph = new Graph { LoseCreate = true };
        using var client = new HttpClient(graph);
        var provider = new MicrosoftGraphMeetingProvider("short-lived-token", client);
        await Assert.ThrowsAsync<IOException>(() => s.SyncOnlineMeetingAsync(meeting.Id, meeting.Revision, provider));
        var pending = await context.ReadAsync();
        Assert.Equal(CalendarOnlineMeetingState.Creating, pending.OnlineMeeting!.State);
        Assert.Equal(graph.Key, pending.OnlineMeeting.ExternalId);
        var reopened = await CalendarSdk.OpenAsync(context.Path);
        var moved = await MoveAsync(reopened, pending);
        var synced = await reopened.SyncOnlineMeetingAsync(moved.Id, moved.Revision, provider);
        Assert.Equal(CalendarOnlineMeetingState.Ready, synced.OnlineMeeting!.State);
        Assert.Equal(graph.Key, synced.OnlineMeeting.ExternalId);
        Assert.Equal("会议_A1", synced.OnlineMeeting.RemoteId);
        Assert.Equal(1, graph.Created);
        Assert.Equal(2, graph.Posts);
        Assert.Equal(1, graph.Patches);
        Assert.Equal("季度总结", graph.Subject);
        Assert.Equal(Start.AddMinutes(30), graph.When);
        Assert.Equal(graph.When.AddMinutes(30), graph.Until);
        var before = graph.Requests;
        var local = await MoveAsync(reopened, synced);
        Assert.Equal(CalendarOnlineMeetingState.Ready, local.OnlineMeeting!.State);
        var noop = await reopened.SyncOnlineMeetingAsync(local.Id, local.Revision, provider);
        Assert.Equal(local.Revision, noop.Revision);
        Assert.Equal(before, graph.Requests);
        var again = await MoveAsync(reopened, noop, 2, "第三版");
        Assert.Equal(CalendarOnlineMeetingState.UpdatePending, again.OnlineMeeting!.State);
        graph.LosePatch = true;
        await Assert.ThrowsAsync<IOException>(() => s.SyncOnlineMeetingAsync(again.Id, again.Revision, provider));
        var updated = await s.SyncOnlineMeetingAsync(again.Id, again.Revision, provider);
        Assert.Equal(CalendarOnlineMeetingState.Ready, updated.OnlineMeeting!.State);
        Assert.Equal(2, graph.Patches);
        Assert.Equal(2, graph.Posts);
        Assert.Equal("第三版", graph.Subject);
        Assert.Equal(1, graph.Created);
        Assert.DoesNotContain("short-lived-token", await File.ReadAllTextAsync(Path.Combine(context.Path, "calendar.json")));
    }

    [Fact]
    public async Task CancelReleasesRoomImmediatelyAndRetriesAnUnacknowledgedDeleteWithoutCreating()
    {
        using var context = new Scenario();
        var (s, booking) = await context.BookAsync();
        var graph = new Graph { LoseDelete = true };
        using var client = new HttpClient(graph);
        var provider = new MicrosoftGraphMeetingProvider("short-lived-token", client);
        var ready = await s.SyncOnlineMeetingAsync(booking.Id, booking.Revision, provider);
        var cancelled = await s.CancelMeetingAsync(ready.Id, ready.Revision);
        Assert.Equal(CalendarOnlineMeetingState.DeletePending, cancelled.OnlineMeeting!.State);
        Assert.Equal(CalendarAvailabilityStatus.Free, Assert.Single(await s.GetFreeBusyAsync(booking.Meeting!.RoomId!.Value,
            Start, Start.AddMinutes(30))).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.SyncOnlineMeetingAsync(cancelled.Id, cancelled.Revision, provider));
        await Assert.ThrowsAsync<IOException>(() => s.DeleteOnlineMeetingAsync(cancelled.Id, cancelled.Revision, provider));
        var retry = await context.ReadAsync();
        Assert.True(retry.IsCancelled);
        var deleted = await s.DeleteOnlineMeetingAsync(retry.Id, retry.Revision, provider);
        Assert.Null(deleted.OnlineMeeting);
        Assert.True(deleted.IsCancelled);
        Assert.Equal(1, graph.Deletes);
        Assert.Equal(1, graph.Created);
        Assert.Equal(1, graph.Posts);
    }

    [Fact]
    public async Task AccountSwitchWrongExternalIdAndFailedUpdateNeverReplaceTheMeeting()
    {
        using var context = new Scenario();
        var (s, booking) = await context.BookAsync();
        var graph = new Graph { Email = "another@example.test" };
        using var client = new HttpClient(graph);
        var provider = new MicrosoftGraphMeetingProvider("short-lived-token", client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.SyncOnlineMeetingAsync(booking.Id, booking.Revision, provider));
        Assert.Null((await context.ReadAsync()).OnlineMeeting);
        Assert.Equal(0, graph.Posts);
        graph.Email = "HOST@example.test";
        var ready = await s.SyncOnlineMeetingAsync(booking.Id, booking.Revision, provider);
        var moved = await MoveAsync(s, ready);
        graph.AccountId = "changed";
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.SyncOnlineMeetingAsync(moved.Id, moved.Revision, provider));
        graph.AccountId = "stable";
        graph.Key = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidDataException>(() => s.SyncOnlineMeetingAsync(moved.Id, moved.Revision, provider));
        await Assert.ThrowsAsync<InvalidDataException>(() => s.DeleteOnlineMeetingAsync(moved.Id, moved.Revision, provider));
        Assert.Equal(1, graph.Posts);
        Assert.Equal(0, graph.Patches);
        Assert.Equal(0, graph.Deletes);
        Assert.Equal(CalendarOnlineMeetingState.DeletePending, (await context.ReadAsync()).OnlineMeeting!.State);
    }

    [Fact]
    public async Task CreateCompletionDoesNotUndoRoomResponseLaterMoveOrCancellation()
    {
        foreach (var operation in new[] { "room", "move", "cancel" })
        {
            using var context = new Scenario();
            var (s, booking) = await context.BookAsync();
            var graph = new Graph();
            using var client = new HttpClient(graph);
            var provider = new MicrosoftGraphMeetingProvider("short-lived-token", client);
            graph.DuringCreate = async () =>
            {
                var another = await CalendarSdk.OpenAsync(context.Path);
                var pending = await context.ReadAsync();
                Assert.Equal(CalendarOnlineMeetingState.Creating, pending.OnlineMeeting!.State);
                if (operation == "room") await another.RespondToRoomRequestAsync(pending.Id, pending.Revision, true);
                if (operation == "move") await MoveAsync(another, pending);
                if (operation == "cancel") await another.CancelMeetingAsync(pending.Id, pending.Revision);
            };
            var result = await s.SyncOnlineMeetingAsync(booking.Id, booking.Revision, provider);
            Assert.Equal(graph.Key, result.OnlineMeeting!.ExternalId);
            Assert.Equal(1, graph.Posts);
            if (operation == "room")
            {
                Assert.Equal(CalendarResponse.Accepted, Assert.Single(result.Participants).Response);
                Assert.Equal(CalendarOnlineMeetingState.Ready, result.OnlineMeeting.State);
            }
            if (operation == "move")
            {
                Assert.Equal(CalendarOnlineMeetingState.UpdatePending, result.OnlineMeeting.State);
                Assert.Equal("季度总结", result.Segments[0].Schedule.Title);
                await s.SyncOnlineMeetingAsync(result.Id, result.Revision, provider);
                Assert.Equal(1, graph.Patches);
            }
            if (operation == "cancel")
            {
                Assert.True(result.IsCancelled);
                Assert.Equal(CalendarOnlineMeetingState.DeletePending, result.OnlineMeeting.State);
                Assert.NotNull(result.OnlineMeeting.RemoteId);
            }
            await Assert.ThrowsAsync<MailRevisionException>(() => s.SyncOnlineMeetingAsync(booking.Id, booking.Revision, provider));
        }
    }

    [Fact]
    public async Task RecoverToDeleteRequiresConsentAndInvalidLinksAndSecretsAreNotSaved()
    {
        using var context = new Scenario();
        var (s, booking) = await context.BookAsync();
        var graph = new Graph { Url = "https://teams.microsoft.com@malicious.test/fake" };
        using var client = new HttpClient(graph);
        var provider = new MicrosoftGraphMeetingProvider("short-lived-token", client);
        await Assert.ThrowsAsync<InvalidDataException>(() => s.SyncOnlineMeetingAsync(booking.Id, booking.Revision, provider));
        var pending = await context.ReadAsync();
        Assert.Null(pending.OnlineMeeting!.RemoteId);
        Assert.Null(pending.OnlineMeeting.JoinUrl);
        var cancel = await s.CancelMeetingAsync(pending.Id, pending.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.DeleteOnlineMeetingAsync(cancel.Id, cancel.Revision, provider));
        Assert.Equal(1, graph.Posts);
        graph.Url = "https://teams.cloud.microsoft/meet/abcd";
        var result = await s.DeleteOnlineMeetingAsync(cancel.Id, cancel.Revision, provider, recoverUnconfirmed: true);
        Assert.Null(result.OnlineMeeting);
        Assert.Equal(2, graph.Posts);
        Assert.Equal(1, graph.Created);
        Assert.Equal(1, graph.Deletes);
        foreach (string url in new[] { "http://teams.microsoft.com/meet", "https://teams.microsoft.com:80/link",
            "https://teams.microsoft.com.evil.example/", "file:///tmp", "https://evil.test\\@teams.microsoft.com", "https://teams.microsoft.com/\r\n" })
            Assert.False(CalendarOnlineValidation.SafeLink(url, true));
    }

    [Fact]
    public async Task UnlinkKeepsLocalBookingAndASeparateExplicitCreationGetsANewId()
    {
        using var context = new Scenario();
        var (s, booking) = await context.BookAsync();
        var graph = new Graph();
        using var client = new HttpClient(graph);
        var provider = new MicrosoftGraphMeetingProvider("short-lived-token", client);
        var ready = await s.SyncOnlineMeetingAsync(booking.Id, booking.Revision, provider);
        var deleted = await s.DeleteOnlineMeetingAsync(ready.Id, ready.Revision, provider);
        Assert.False(deleted.IsCancelled);
        Assert.Null(deleted.OnlineMeeting);
        Assert.Equal(1, graph.Deletes);
        Assert.Equal(booking.Uid, deleted.Uid);
        var second = await s.SyncOnlineMeetingAsync(deleted.Id, deleted.Revision, provider);
        Assert.NotEqual(ready.OnlineMeeting!.ExternalId, second.OnlineMeeting!.ExternalId);
        Assert.Equal(2, graph.Created);
        Assert.Equal(booking.Meeting!.Sequence, second.Meeting!.Sequence);
    }

    [Fact]
    public async Task OrdinaryEventsAuthenticationErrorsAndRedirectsCannotMutateOrLeakSecrets()
    {
        using var context = new Scenario();
        var (s, booking) = await context.BookAsync();
        var plain = await s.CreateEventAsync(CalendarSdk.LocalCalendarId, booking.Segments[0].Schedule);
        var graph = new Graph();
        using var client = new HttpClient(graph);
        var provider = new MicrosoftGraphMeetingProvider("short-lived-token", client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.SyncOnlineMeetingAsync(plain.Id, plain.Revision, provider));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.DeleteAsync("..", Guid.NewGuid(), default));
        Assert.Throws<ArgumentException>(() => new MicrosoftGraphMeetingProvider("secret\r\nhost: other"));
        Assert.Equal(0, graph.Requests);
        foreach (var code in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.Redirect, HttpStatusCode.TooManyRequests })
        {
            graph.FailWith = code;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => s.SyncOnlineMeetingAsync(booking.Id, booking.Revision, provider));
            Assert.DoesNotContain("short-lived-token", error.ToString());
            Assert.DoesNotContain("sensitive-notes", error.ToString());
        }
        Assert.Equal(0, graph.Created);
        Assert.Equal(4, graph.Requests);
        Assert.DoesNotContain("short-lived-token", await File.ReadAllTextAsync(Path.Combine(context.Path, "calendar.json")));
    }

    private sealed class Graph : HttpMessageHandler
    {
        internal string AccountId = "stable", Email = "host@example.test", Url = "https://teams.microsoft.com/l/meetup-join/a?x=1&y=2";
        internal int Requests, Posts, Created, Patches, Deletes;
        internal Guid Key;
        internal string Subject = "";
        internal DateTimeOffset When, Until;
        internal bool LoseCreate, LosePatch, LoseDelete;
        internal Func<Task>? DuringCreate;
        internal HttpStatusCode? FailWith;
        private bool _exists;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var uri = request.RequestUri!;
            Assert.Equal("https://graph.microsoft.com", uri.GetLeftPart(UriPartial.Authority));
            Assert.Equal("Bearer short-lived-token", request.Headers.Authorization?.ToString());
            if (FailWith is { } failure)
                return new(failure) { Content = new StringContent("short-lived-token sensitive-notes") };
            if (uri.AbsolutePath == "/v1.0/me")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("?$select=id,mail,userPrincipalName", uri.Query);
                return Json(new() { ["id"] = AccountId, ["mail"] = Email, ["userPrincipalName"] = "alias@example.test" });
            }
            Assert.Empty(uri.Query);
            if (request.Method != HttpMethod.Post)
                Assert.Equal("/v1.0/me/onlineMeetings/会议_A1", Uri.UnescapeDataString(uri.AbsolutePath));
            if (request.Method == HttpMethod.Delete)
            {
                Assert.True(_exists);
                Deletes++;
                _exists = false;
                if (LoseDelete) throw new HttpRequestException("lost delete");
                return new(HttpStatusCode.NoContent);
            }
            bool created = false;
            if (request.Method == HttpMethod.Post || request.Method == HttpMethod.Patch)
            {
                var body = await request.Content!.ReadAsStringAsync(token);
                Assert.DoesNotContain("sensitive-notes", body);
                Assert.DoesNotContain("studio@example.test", body);
                var data = JsonNode.Parse(body)!.AsObject();
                if (request.Method == HttpMethod.Post)
                {
                    Assert.Equal("/v1.0/me/onlineMeetings/createOrGet", uri.AbsolutePath);
                    Assert.Equal(4, data.Count);
                    Posts++;
                    var key = data["externalId"]!.GetValue<Guid>();
                    if (_exists) Assert.Equal(Key, key);
                    else { _exists = created = true; Created++; Key = key; }
                    if (DuringCreate is not null) await DuringCreate();
                }
                else
                {
                    Assert.True(_exists);
                    Assert.Equal(3, data.Count);
                    Patches++;
                }
                if (created || request.Method == HttpMethod.Patch)
                {
                    Subject = data["subject"]!.GetValue<string>();
                    When = data["startDateTime"]!.GetValue<DateTimeOffset>();
                    Until = data["endDateTime"]!.GetValue<DateTimeOffset>();
                }
                if (created && LoseCreate || request.Method == HttpMethod.Patch && LosePatch)
                    throw new HttpRequestException("lost response");
            }
            else Assert.Equal(HttpMethod.Get, request.Method);
            if (!_exists) return new(HttpStatusCode.NotFound);
            return Json(new()
            {
                ["id"] = "会议_A1", ["externalId"] = Key, ["subject"] = Subject, ["joinWebUrl"] = Url,
                ["startDateTime"] = When, ["endDateTime"] = Until
            }, created ? HttpStatusCode.Created : HttpStatusCode.OK);
        }

        private static HttpResponseMessage Json(JsonObject body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(body.ToJsonString()) };
    }
}
