using System.Net;
using System.Net.Http.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class WorksServiceCircuitTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(int seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private static Task<int> Fail(CancellationToken token) => Task.FromException<int>(new HttpRequestException("Offline"));
    private static Task<int> Ok(CancellationToken token) => Task.FromResult(42);

    [Fact]
    public async Task Automatic_budget_exhaustion_preserves_manual_recovery_and_does_not_block_other_operations()
    {
        var time = new Clock();
        var sync = new WorksServiceCircuit(timeProvider: time);
        var presence = new WorksServiceCircuit(timeProvider: time);
        foreach (int seconds in new[] { 4, 8, 16 })
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => sync.ExecuteAsync(Fail));
            Assert.Equal(TimeSpan.FromSeconds(seconds), sync.Snapshot.RetryAfter);
            time.Advance(seconds - 1);
            var limited = await Assert.ThrowsAsync<WorksSdkException>(() => sync.ExecuteAsync(Ok));
            Assert.Equal("SERVICE_COOLDOWN", limited.Diagnostic.Code);
            Assert.Equal(42, await presence.ExecuteAsync(Ok));
            time.Advance(1);
            Assert.Equal(WorksCircuitState.ProbeReady, sync.Snapshot.State);
        }
        await Assert.ThrowsAsync<HttpRequestException>(() => sync.ExecuteAsync(Fail));
        time.Advance(900);
        Assert.Equal(WorksCircuitState.Paused, sync.Snapshot.State);
        var stopped = await Assert.ThrowsAsync<WorksSdkException>(() => sync.ExecuteAsync(Ok));
        Assert.Equal("SERVICE_PAUSED", stopped.Diagnostic.Code);
        sync.Resume();
        Assert.Equal(WorksCircuitState.ProbeReady, sync.Snapshot.State);
        Assert.Equal(42, await sync.ExecuteAsync(Ok));
        Assert.Equal(new WorksCircuitSnapshot(WorksCircuitState.Ready, 0, TimeSpan.Zero), sync.Snapshot);
    }

    [Fact]
    public async Task A_late_success_cannot_close_a_new_outage_and_only_one_probe_runs()
    {
        var time = new Clock();
        var circuit = new WorksServiceCircuit(timeProvider: time);
        var slow = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = circuit.ExecuteAsync(_ => slow.Task);
        await Assert.ThrowsAsync<HttpRequestException>(() => circuit.ExecuteAsync(Fail));
        time.Advance(4);
        var probe = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovery = circuit.ExecuteAsync(_ => probe.Task);
        slow.SetResult(1);
        Assert.Equal(1, await inFlight);
        Assert.Equal(WorksCircuitState.Probing, circuit.Snapshot.State);
        await Assert.ThrowsAsync<WorksSdkException>(() => circuit.ExecuteAsync(Ok));
        circuit.Pause();
        probe.SetResult(2);
        Assert.Equal(2, await recovery);
        Assert.Equal(WorksCircuitState.Paused, circuit.Snapshot.State);
        circuit.Resume();
        Assert.Equal(42, await circuit.ExecuteAsync(Ok));
    }

    [Fact]
    public async Task Cancellation_and_forbidden_requests_do_not_consume_a_probe_or_grant_permissions()
    {
        var circuit = new WorksServiceCircuit();
        circuit.Pause();
        circuit.Resume();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => circuit.ExecuteAsync(ct =>
        {
            cancellation.Cancel();
            return Task.FromCanceled<int>(ct);
        }, cancellation.Token));
        Assert.True(circuit.Snapshot.CanAttempt);
        await Assert.ThrowsAsync<HttpRequestException>(() => circuit.ExecuteAsync<int>(_ =>
            throw new HttpRequestException("Denied", null, HttpStatusCode.Forbidden)));
        Assert.Equal(0, circuit.Snapshot.ConsecutiveFailures);
        Assert.Equal(42, await circuit.ExecuteAsync(Ok));
    }

    [Fact]
    public async Task A_failed_search_retries_one_read_and_leaves_edits_and_downloads_independent()
    {
        var handler = new Service();
        var client = Client(handler);
        var query = new RemoteDocumentSearchQuery("章程");
        await Assert.ThrowsAsync<WorksSdkException>(() => client.SearchAsync(query));
        Assert.Equal(2, handler.SearchCalls);
        Assert.Equal(WorksCircuitState.CoolingDown, client.SearchCircuit.Snapshot.State);
        await Assert.ThrowsAsync<WorksSdkException>(() => client.SearchAsync(query));
        Assert.Equal(2, handler.SearchCalls);
        using var output = new MemoryStream();
        await client.DownloadAsync(Guid.NewGuid(), output);
        Assert.Equal(3, output.Length);
        await Assert.ThrowsAsync<WorksSdkException>(() => client.ImportAsync(output, "draft.txt", Guid.NewGuid()));
        Assert.Equal(1, handler.UploadCalls);
        Assert.Equal(2, client.SearchCircuit.Snapshot.ConsecutiveFailures);
    }

    [Fact]
    public async Task A_read_probe_can_recover_but_denials_are_never_replayed()
    {
        var service = new Service { Recover = true };
        var client = Client(service);
        Assert.Empty((await client.SearchAsync(new("恢复"))).Hits);
        Assert.Equal(2, service.SearchCalls);
        Assert.Equal(WorksCircuitState.Ready, client.SearchCircuit.Snapshot.State);
        service.Deny = true;
        var denied = await Assert.ThrowsAsync<WorksSdkException>(() => client.SearchAsync(new("访问")));
        Assert.Equal("SERVICE_403", denied.Diagnostic.Code);
        Assert.Equal(3, service.SearchCalls);
        Assert.Equal(WorksCircuitState.Ready, client.SearchCircuit.Snapshot.State);
    }

    [Fact]
    public void Resolved_ranges_keep_their_semantic_targets_and_reject_bad_coordinates()
    {
        Guid id = Guid.NewGuid(), container = Guid.NewGuid();
        RemotePresenceLocation? Map(RemoteSearchLocation location) =>
            new RemoteSearchNavigation(Guid.NewGuid(), 4, Guid.NewGuid(), location).ToEditorLocation();
        Assert.Equal(new RemoteTextPresence(id, 7, id, 10, id, 10),
            Map(new(RemoteSearchLocationKind.Paragraph, id, Start: 7, Length: 3)));
        Assert.Equal(new RemoteCellPresence(container, 4, 9, 4, 9, 4, 9),
            Map(new(RemoteSearchLocationKind.WorksheetNote, id, container, 4, 9, Length: 1)));
        var shape = Assert.IsType<RemoteSlidePresence>(Map(new(RemoteSearchLocationKind.SlideObject, id, container, Length: 2)));
        Assert.Equal(container, shape.SlideId);
        Assert.Equal(id, Assert.Single(shape.ObjectIds));
        Assert.Null(Map(new(RemoteSearchLocationKind.WorksheetCell, id, Row: -1, Column: 3, Length: 1)));
        Assert.Null(Map(new(RemoteSearchLocationKind.Paragraph, id, Start: int.MaxValue, Length: 2)));
        Assert.Null(Map(new(RemoteSearchLocationKind.SlideObject, id, Length: 1)));
    }

    private static WorksDocumentClient Client(Service handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:5184/") });

    private sealed class Service : HttpMessageHandler
    {
        internal int SearchCalls, UploadCalls;
        internal bool Recover, Deny;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/search", StringComparison.Ordinal))
            {
                SearchCalls++;
                if (Deny) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                if (Recover && SearchCalls > 1)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = JsonContent.Create(new RemoteDocumentSearchResult([], false, false)) });
            }
            else if (request.Method == HttpMethod.Get)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
            else UploadCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
