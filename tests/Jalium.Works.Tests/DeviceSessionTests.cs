using System.Net;
using System.Net.Http.Json;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class DeviceSessionTests
{
    private static readonly Uri Service = new("https://works.example/");

    private static DeviceGrant NewGrant()
    {
        var now = DateTimeOffset.UtcNow;
        return new(Guid.NewGuid(), Guid.NewGuid(), new(Guid.NewGuid(), "Workstation", true, true, now, now, now.AddHours(1)),
            now.AddSeconds(10), new string('a', 64), new string('b', 64));
    }

    [Theory]
    [InlineData("/works/callback?code=done&state=wrong")]
    [InlineData("/works/callback?code=one&code=two&state=state")]
    [InlineData("/works/callback?state=state&code=done&iss=other")]
    [InlineData("/works/callback?state=state&code=done&error=denied")]
    [InlineData("/works/callback?state=state&code=done&%73tate=state")]
    [InlineData("/other?code=done&state=state")]
    public void Callback_requires_the_matching_request_and_issuer(string request)
    {
        Assert.Null(WorksOrganizationLogin.ParseCallback(request, "state", "issuer"));
        Assert.Equal("auth+code", WorksOrganizationLogin.ParseCallback(
            "/works/callback?state=state&code=auth%2Bcode&iss=issuer", "state", "issuer"));
    }

    [Fact]
    public async Task Concurrent_clients_renew_once_then_share_only_the_scoped_access_token()
    {
        var initial = NewGrant();
        var issued = initial with { AccessToken = new string('c', 64), RefreshToken = new string('d', 64),
            AccessExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Equal("/v1/sessions/" + initial.Device.Id, request.RequestUri!.AbsolutePath);
                Assert.Equal(issued.AccessToken, request.Headers.Authorization?.Parameter);
                return new(HttpStatusCode.NoContent);
            }
            Assert.Equal("/v1/sessions/refresh", request.RequestUri!.AbsolutePath);
            Assert.Equal(initial.RefreshToken, request.Headers.Authorization?.Parameter);
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(token);
            return Reply(issued);
        })) { BaseAddress = Service };
        await using var session = new WorksDeviceSession(http, initial);
        var tasks = Enumerable.Range(0, 12).Select(_ => session.Credentials.ReadAsync(default).AsTask()).ToArray();
        release.SetResult();
        Assert.All(await Task.WhenAll(tasks), t => Assert.Equal(issued.AccessToken, t));
        Assert.Equal(1, calls);
        using var foreign = new HttpClient { BaseAddress = new("https://other.example/") };
        Assert.Throws<ArgumentException>(() => new WorksDocumentClient(foreign, session.Credentials));
        await session.SignOutAsync();
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => session.Credentials.ReadAsync(default).AsTask());
        Assert.Equal("SESSION_EXPIRED", error.Diagnostic.Code);
        Assert.Null(session.Device);
    }

    [Fact]
    public async Task A_bad_rotation_cannot_switch_accounts_and_the_spent_grant_is_not_replayed()
    {
        int calls = 0;
        var original = NewGrant();
        using var http = new HttpClient(new Handler((_, _) =>
        {
            calls++;
            return Task.FromResult(Reply(NewGrant() with { AccessToken = new string('e', 64), RefreshToken = new string('f', 64) }));
        })) { BaseAddress = Service };
        await using var session = new WorksDeviceSession(http, original);
        await Assert.ThrowsAsync<WorksSdkException>(() => session.RefreshAsync());
        Assert.Null(session.Device);
        await Assert.ThrowsAsync<WorksSdkException>(() => session.RefreshAsync());
        Assert.Equal(1, calls);
        Assert.DoesNotContain(original.AccessToken, original.ToString());
        Assert.DoesNotContain(original.RefreshToken, original.ToString());
    }

    [Fact]
    public async Task An_expired_session_cannot_renew_or_attempt_an_outgoing_document_read()
    {
        var before = NewGrant();
        var time = DateTimeOffset.UtcNow.AddHours(-1);
        var expired = before with { Device = before.Device with { SignedInAt = time.AddMinutes(-3),
            RefreshedAt = time.AddMinutes(-1), ExpiresAt = time }, AccessExpiresAt = time };
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("No HTTP expected"))) { BaseAddress = Service };
        await using var session = new WorksDeviceSession(http, expired);
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => new WorksDocumentClient(http, session.Credentials).GetDevicesAsync());
        Assert.Equal("SESSION_EXPIRED", error.Diagnostic.Code);
    }

    private static HttpResponseMessage Reply(DeviceGrant value) => new(HttpStatusCode.OK)
        { Content = JsonContent.Create(value, WorksProtocolJson.Default.DeviceGrant) };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }
}
