using System.Net;
using System.Text.Json;
using Jalium.Works.Mail;

namespace Jalium.Works.Tests;

public sealed class MailDelegationTests
{
    private const string Actor = "staff@example.test", Owner = "studio@example.test", Token = "single-session.token";
    private const string Inbox = "/v1.0/users/studio@example.test/mailFolders/inbox/messages";
    private const MailDelegationAccess All = MailDelegationAccess.ReadInbox | MailDelegationAccess.ReadCalendar |
        MailDelegationAccess.SendMail | MailDelegationAccess.CreateAppointment;
    private static readonly DateTimeOffset Start = new(2035, 2, 3, 10, 15, 0, TimeSpan.FromHours(8));

    [Fact]
    public async Task RejectsMismatchedPrincipalSelfDelegationBadScopeAndUnsafeInputBeforeReadingSharedData()
    {
        var service = new Service();
        using var client = new HttpClient(service);
        await Assert.ThrowsAsync<ArgumentException>(() => Open(client, MailDelegationAccess.None));
        await Assert.ThrowsAsync<ArgumentException>(() => Open(client, (MailDelegationAccess)65536));
        await Assert.ThrowsAsync<ArgumentException>(() => Open(client, owner: "other@example.test/../me"));
        await Assert.ThrowsAsync<ArgumentException>(() => Open(client, owner: Actor));
        Assert.Equal(0, service.Calls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(client, actor: "wrong@example.test"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(client, owner: "login@example.test"));
        Assert.Equal(2, service.Calls);
        using var connection = await Open(client, MailDelegationAccess.ReadInbox, actor: "login@example.test");
        Assert.Equal(Actor, connection.Actor);
        Assert.Equal(Owner, connection.Owner);
        Assert.Throws<UnauthorizedAccessException>(() => connection.PrepareMail([Actor], "标题", "正文"));
        Assert.Throws<UnauthorizedAccessException>(() => connection.PrepareAppointment("日程", Start, Start.AddMinutes(30)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connection.ReadCalendarAsync(Start, Start.AddDays(1)));
        await Assert.ThrowsAsync<ArgumentException>(() => connection.ReadMessageAsync(".."));
        Assert.Equal(3, service.Calls);
    }

    [Fact]
    public async Task PageStaysInSharedFolderAndDetailShowsFromAndSenderAsSeparateIdentities()
    {
        var service = new Service();
        using var client = new HttpClient(service);
        using var session = await Open(client, MailDelegationAccess.ReadInbox);
        var page = await session.ReadInboxAsync();
        var row = Assert.Single(page.Items);
        Assert.Equal("review", row.Id);
        Assert.Null(row.Body);
        Assert.True(page.HasMore);
        var next = await page.NextAsync();
        Assert.False(next.HasMore);
        Assert.Empty(next.Items);
        var detail = await session.ReadMessageAsync(row.Id);
        Assert.Equal("client@example.test", detail.From!.Address);
        Assert.Equal("delegate@example.test", detail.Sender!.Address);
        Assert.Contains("项目要求", detail.Body);
        Assert.DoesNotContain("tracker", detail.Body);
        Assert.DoesNotContain("secret", detail.Body);
        service.BadId = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ReadMessageAsync(row.Id));
        session.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => page.NextAsync());
        Assert.Equal(5, service.Calls);
    }

    [Fact]
    public async Task CalendarRedactsNonPublicEventsAndUsesUtcWithoutGuessingMissingTimeZones()
    {
        var service = new Service();
        using var client = new HttpClient(service);
        using var session = await Open(client, MailDelegationAccess.ReadCalendar);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ReadInboxAsync());
        await Assert.ThrowsAsync<ArgumentException>(() => session.ReadCalendarAsync(Start, Start.AddDays(32)));
        var page = await session.ReadCalendarAsync(Start, Start.AddDays(7));
        Assert.Equal(3, page.Items.Length);
        Assert.Equal("发布评审", page.Items[0].Subject);
        Assert.Equal(Start, page.Items[0].Start);
        Assert.Equal(Start.AddMinutes(30), page.Items[0].End);
        Assert.All(page.Items.Skip(1), item =>
        {
            Assert.True(item.Private);
            Assert.DoesNotContain("secret", item.Subject);
        });
        service.WrongZone = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ReadCalendarAsync(Start, Start.AddDays(7)));
    }

    [Fact]
    public async Task SendUsesSignedInEndpointAndSharedFromWhileExchangeSelectsSender()
    {
        var service = new Service();
        using var client = new HttpClient(service);
        using var session = await Open(client, MailDelegationAccess.SendMail);
        string[] addresses = ["guest@example.test", Actor];
        var command = session.PrepareMail(addresses, "评审材料", "<script>纯文本</script>");
        addresses[0] = "changed@example.test";
        Assert.Equal(1, service.Calls);
        Assert.Equal(Actor, command.Actor);
        Assert.Equal(Owner, command.Owner);
        Assert.Equal("guest@example.test", command.Recipients.First());
        Assert.False(command.IsAppointment);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await command.SubmitAsync(cancel.Token));
        var task = command.SubmitAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await command.SubmitAsync());
        var result = await task;
        Assert.Equal(DelegationStatus.Accepted, result.Status);
        Assert.Equal(1, service.Posts);
        Assert.Equal("/v1.0/me/sendMail", service.LastPath);
        using var data = JsonDocument.Parse(service.Payload!);
        var message = data.RootElement.GetProperty("message");
        Assert.Equal(Owner, message.GetProperty("from").GetProperty("emailAddress").GetProperty("address").GetString());
        Assert.False(message.TryGetProperty("sender", out _));
        Assert.Equal("Text", message.GetProperty("body").GetProperty("contentType").GetString());
        Assert.Equal("guest@example.test", message.GetProperty("toRecipients")[0].GetProperty("emailAddress").GetProperty("address").GetString());
        Assert.True(data.RootElement.GetProperty("saveToSentItems").GetBoolean());
    }

    [Fact]
    public async Task DelegatedAppointmentUsesOwnerCalendarAndStableTransactionWithoutAttendees()
    {
        var service = new Service();
        using var client = new HttpClient(service);
        using var session = await Open(client, MailDelegationAccess.CreateAppointment);
        var request = session.PrepareAppointment("值班", Start, Start.AddHours(1));
        Assert.True(request.IsAppointment);
        var result = await request.SubmitAsync();
        Assert.Equal(DelegationStatus.Created, result.Status);
        Assert.Equal("event-1", result.EventId);
        Assert.Equal("/v1.0/users/studio@example.test/calendar/events", service.LastPath);
        using var data = JsonDocument.Parse(service.Payload!);
        var item = data.RootElement;
        Assert.Equal(request.RequestId, item.GetProperty("transactionId").GetGuid());
        Assert.Equal("2035-02-03T02:15:00.0000000", item.GetProperty("start").GetProperty("dateTime").GetString());
        Assert.Equal("UTC", item.GetProperty("end").GetProperty("timeZone").GetString());
        Assert.False(item.TryGetProperty("attendees", out _));
        Assert.False(item.TryGetProperty("organizer", out _));
        service.BadId = true;
        var next = session.PrepareAppointment("临时安排", Start, Start.AddHours(2));
        Assert.Equal(DelegationStatus.Unknown, (await next.SubmitAsync()).Status);
    }

    [Fact]
    public async Task LostRepliesAndServerRejectionsAreNeverRetriedOrReportedAsDelivered()
    {
        var service = new Service();
        using var client = new HttpClient(service);
        using var session = await Open(client);
        foreach (var (failure, status) in new[]
        {
            (HttpStatusCode.Forbidden, DelegationStatus.Rejected),
            (HttpStatusCode.Unauthorized, DelegationStatus.Rejected),
            (HttpStatusCode.TooManyRequests, DelegationStatus.Rejected),
            (HttpStatusCode.Redirect, DelegationStatus.Unknown),
            (HttpStatusCode.RequestTimeout, DelegationStatus.Unknown),
            (HttpStatusCode.ServiceUnavailable, DelegationStatus.Unknown),
            ((HttpStatusCode)0, DelegationStatus.Unknown)
        })
        {
            service.Failure = failure;
            var command = session.PrepareMail([Actor], "项目", "材料");
            var receipt = await command.SubmitAsync();
            Assert.Equal(status, receipt.Status);
            Assert.DoesNotContain(Token, receipt.Detail);
            Assert.DoesNotContain("internal", receipt.Detail);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await command.SubmitAsync());
        }
        Assert.Equal(7, service.Posts);
        service.Failure = HttpStatusCode.Forbidden;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadInboxAsync());
        Assert.DoesNotContain(Token, error.ToString());
        Assert.DoesNotContain("internal", error.ToString());
    }

    [Fact]
    public async Task ContinuationsCannotChangeGraphOriginMailboxOrFolder()
    {
        var service = new Service();
        using var client = new HttpClient(service);
        using var session = await Open(client);
        foreach (string next in new[]
        {
            "https://attacker.example.test/page",
            "https://graph.microsoft.com/v1.0/users/other@example.test/mailFolders/inbox/messages?$skip=25",
            "https://graph.microsoft.com/v1.0/users/studio@example.test/mailFolders/sentitems/messages?$skip=25",
            "https://graph.microsoft.com/v1.0/users/studio@example.test/mailFolders/inbox/messages?$skip=2#x",
            "http://graph.microsoft.com/v1.0/users/studio@example.test/mailFolders/inbox/messages?$skip=25"
        })
        {
            service.BadPage = next;
            await Assert.ThrowsAsync<InvalidDataException>(() => session.ReadInboxAsync());
        }
        Assert.Equal(6, service.Calls);
    }

    [Fact]
    public async Task PreventsHeaderInjectionAndDisallowsSubmittingAfterDisconnect()
    {
        var service = new Service();
        using var client = new HttpClient(service);
        using var session = await Open(client);
        Assert.Throws<ArgumentException>(() => session.PrepareMail([Actor], "标题\r\nBcc: wrong@example.test", "内容"));
        Assert.Throws<ArgumentException>(() => session.PrepareMail([Actor, Actor], "标题", "内容"));
        Assert.Throws<ArgumentException>(() => session.PrepareMail(["a@example.test, b@example.test"], "标题", "内容"));
        Assert.Throws<ArgumentException>(() => session.PrepareMail([Actor], "标题", "正文\u202eabc"));
        Assert.Throws<ArgumentException>(() => session.PrepareAppointment("异常", Start, Start));
        var command = session.PrepareMail([Actor], "预览", "你好");
        session.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => command.SubmitAsync());
        Assert.Equal(0, service.Posts);
    }

    private static Task<MicrosoftGraphDelegation> Open(HttpClient client, MailDelegationAccess access = All,
        string actor = Actor, string owner = Owner) =>
        MicrosoftGraphDelegation.ConnectAsync(Token, actor, owner, access, client, default);

    private sealed class Service : HttpMessageHandler
    {
        internal int Calls, Posts;
        internal bool BadId, WrongZone;
        internal HttpStatusCode? Failure;
        internal string? BadPage;
        internal string? Payload;
        internal string LastPath = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var uri = request.RequestUri!;
            Assert.Equal("https://graph.microsoft.com", uri.GetLeftPart(UriPartial.Authority));
            Assert.Equal("Bearer " + Token, request.Headers.Authorization?.ToString());
            LastPath = Uri.UnescapeDataString(uri.AbsolutePath);
            if (LastPath == "/v1.0/me")
                return Json("""{"id":"actor-1","mail":"staff@example.test","userPrincipalName":"login@example.test"}""");
            if (Failure is { } code)
            {
                if (request.Method == HttpMethod.Post) Posts++;
                if ((int)code == 0) throw new HttpRequestException(Token + " internal");
                return Json(Token + " internal", code);
            }
            if (BadPage is not null) return Json("{\"value\":[],\"@odata.nextLink\":\"" + BadPage + "\"}");
            if (request.Method == HttpMethod.Post)
            {
                Posts++;
                Payload = await request.Content!.ReadAsStringAsync(token);
                Assert.DoesNotContain(Token, Payload);
                if (LastPath == "/v1.0/me/sendMail") return new(HttpStatusCode.Accepted);
                return Json(BadId ? """{"id":"event-1","transactionId":"bad"}""" : """{"id":"event-1"}""", HttpStatusCode.Created);
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            if (LastPath == Inbox)
            {
                if (uri.Query == "?$skip=25") return Json("""{"value":[]}""");
                Assert.Contains("$top=25", uri.Query);
                return Json("""
                    {"value":[{"id":"review","subject":"来稿","isRead":false}],
                     "@odata.nextLink":"https://graph.microsoft.com/v1.0/users/studio@example.test/mailFolders/inbox/messages?$skip=25"}
                    """);
            }
            if (LastPath == Inbox + "/review")
            {
                Assert.Contains("outlook.body-content-type=\"text\"", request.Headers.GetValues("Prefer"));
                return Json(BadId ? """{"id":"different"}""" : """
                    {"id":"review","subject":"来稿","from":{"emailAddress":{"address":"client@example.test"}},
                     "sender":{"emailAddress":{"address":"delegate@example.test"}},
                     "body":{"contentType":"html","content":"<p>项目要求</p><script>secret</script><img src='https://tracker.invalid/'/>"}}
                    """);
            }
            Assert.Equal("/v1.0/users/studio@example.test/calendar/calendarView", LastPath);
            Assert.Contains("outlook.timezone=\"UTC\"", request.Headers.GetValues("Prefer"));
            Assert.Contains("startDateTime=2035-02-03T02:15", Uri.UnescapeDataString(uri.Query));
            const string events = """
                {"value":[{"id":"open","sensitivity":"normal","subject":"发布评审","start":START,"end":END},
                 {"id":"private","sensitivity":"private","subject":"secret","start":START,"end":END},
                 {"id":"missing","subject":"secret","start":START,"end":END}]}
                """;
            return Json(events.Replace("START", """{"dateTime":"2035-02-03T02:15:00.0000000","timeZone":"UTC"}""")
                .Replace("END", """{"dateTime":"2035-02-03T02:45:00","timeZone":"UTC"}""")
                .Replace("UTC", WrongZone ? "Local" : "UTC"));
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(body) };
    }
}
