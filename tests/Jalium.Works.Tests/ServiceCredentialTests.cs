using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class ServiceCredentialTests
{
    [Fact]
    public async Task StoredCredentialsAreScopedToTheServiceAndReadForEveryRequest()
    {
        var endpoint = new Uri("https://works.example.invalid/workspace/");
        var wrongEndpoint = new Uri("https://works.example.invalid/other/");
        var store = new MemoryStore();
        var credentials = new WorksServiceCredentials(endpoint, store, "reports");
        string first = SyntheticToken(), replacement = SyntheticToken(), secondProfile = SyntheticToken();
        await credentials.SaveAsync(first);
        await new WorksServiceCredentials(endpoint, store, "billing").SaveAsync(secondProfile);
        int sent = 0;
        string expected = first;
        using var http = new HttpClient(new Handler(request =>
        {
            sent++;
            Assert.Equal(endpoint.Host, request.RequestUri?.Host);
            Assert.StartsWith("/workspace/v1/", request.RequestUri?.AbsolutePath);
            Assert.True(request.Headers.Authorization is { Scheme: "Bearer" } header && header.Parameter == expected,
                "The request used a different credential.");
            return request.Method == HttpMethod.Delete
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : JobResponse();
        })) { BaseAddress = endpoint };
        using var wrongHttp = new HttpClient { BaseAddress = wrongEndpoint };
        Assert.Throws<ArgumentException>(() => new WorksDocumentClient(wrongHttp, credentials));
        var documents = new WorksDocumentClient(http, credentials);
        var jobs = new WorksJobClient(http, credentials);
        await documents.RevokeAsync(Guid.NewGuid(), Guid.NewGuid());
        await credentials.SaveAsync(replacement);
        expected = replacement;
        await jobs.GetAsync(Guid.NewGuid());
        Assert.Null(http.DefaultRequestHeaders.Authorization);
        await credentials.RemoveAsync();
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => jobs.GetAsync(Guid.NewGuid()));
        Assert.Equal("CREDENTIAL_REQUIRED", error.Diagnostic.Code);
        Assert.Equal(2, sent);
    }

    [Fact]
    public async Task SyntheticCredentialIsAbsentFromTransportErrorsAndJobDiagnostics()
    {
        var endpoint = new Uri("https://works.example.invalid/");
        string secret = SyntheticToken();
        var echoed = new WorksDiagnostic("DENIED", WorksSeverity.Error, secret, false, secret,
            "Untrusted message " + secret, "Untrusted action " + secret);
        int request = 0;
        using var http = new HttpClient(new Handler(_ => ++request switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = JsonContent.Create(echoed) },
            2 => JobResponse(echoed),
            _ => throw new HttpRequestException("Transport diagnostic " + secret)
        })) { BaseAddress = endpoint };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        var jobs = new WorksJobClient(http);
        var denied = await Assert.ThrowsAsync<WorksSdkException>(() => jobs.GetAsync(Guid.NewGuid()));
        Assert.Equal("DENIED", denied.Diagnostic.Code);
        AssertNoSecret(denied, secret);
        var failed = await jobs.GetAsync(Guid.NewGuid());
        Assert.NotNull(failed.Error);
        Assert.False(JsonSerializer.Serialize(failed.Error).Contains(secret, StringComparison.Ordinal),
            "The job diagnostic contains the credential.");
        var transport = await Assert.ThrowsAsync<WorksSdkException>(() => jobs.GetAsync(Guid.NewGuid()));
        Assert.Equal("SERVICE_REQUEST_FAILED", transport.Diagnostic.Code);
        AssertNoSecret(transport, secret);
    }

    [Fact]
    public async Task ErrorFromCredentialStoreCannotExposeTheProvidedToken()
    {
        string secret = SyntheticToken();
        var settings = new WorksServiceCredentials(new Uri("https://works.example.invalid/"), new MemoryStore(failure: secret));
        var error = await Assert.ThrowsAsync<WorksSdkException>(() => settings.SaveAsync(secret).AsTask());
        Assert.Equal("CREDENTIAL_STORE_FAILED", error.Diagnostic.Code);
        AssertNoSecret(error, secret);
    }

    [Fact]
    public async Task WindowsCredentialManagerRoundTripsAndDeletesOnlyItsSyntheticProfile()
    {
        var endpoint = new Uri("https://works-qa.example.invalid/");
        string profile = "qa-" + Guid.NewGuid().ToString("N"), secret = SyntheticToken();
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => WorksServiceCredentials.OpenWindows(endpoint, profile));
            return;
        }

        var credentials = WorksServiceCredentials.OpenWindows(endpoint, profile);
        try
        {
            await credentials.SaveAsync(secret);
            using var http = new HttpClient(new Handler(request =>
            {
                Assert.True(request.Headers.Authorization?.Parameter == secret, "Windows credential round trip failed.");
                return JobResponse();
            })) { BaseAddress = endpoint };
            var jobs = new WorksJobClient(http, WorksServiceCredentials.OpenWindows(endpoint, profile));
            await jobs.GetAsync(Guid.NewGuid());
            await credentials.RemoveAsync();
            var missing = await Assert.ThrowsAsync<WorksSdkException>(() => jobs.GetAsync(Guid.NewGuid()));
            Assert.Equal("CREDENTIAL_REQUIRED", missing.Diagnostic.Code);
        }
        finally { await credentials.RemoveAsync(); }
    }

    private static string SyntheticToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static void AssertNoSecret(WorksSdkException error, string secret)
    {
        Assert.False(error.ToString().Contains(secret, StringComparison.Ordinal), "The exception contains the credential.");
        Assert.False(JsonSerializer.Serialize(error.Diagnostic).Contains(secret, StringComparison.Ordinal), "The diagnostic contains the credential.");
    }

    private static HttpResponseMessage JobResponse(WorksDiagnostic? error = null)
        => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new WorksJob(Guid.NewGuid(), error is null ? WorksJobState.Queued : WorksJobState.Failed,
                "Pdf", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "check", 0, Error: error))
        };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }

    private sealed class MemoryStore(string? failure = null) : IWorksServiceCredentialStore
    {
        private readonly Dictionary<string, string> _tokens = new();

        public ValueTask<string?> ReadAsync(string target, CancellationToken cancellationToken)
            => ValueTask.FromResult(_tokens.GetValueOrDefault(target));

        public ValueTask WriteAsync(string target, string bearerToken, CancellationToken cancellationToken)
        {
            if (failure is not null) throw new InvalidOperationException(failure);
            _tokens[target] = bearerToken;
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(string target, CancellationToken cancellationToken)
        {
            _tokens.Remove(target);
            return ValueTask.CompletedTask;
        }
    }
}
