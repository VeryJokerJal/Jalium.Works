using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;

namespace Jalium.Works.Sdk;

/// <summary>A revocable device sign-in. The access and rotating refresh credentials live in memory only.</summary>
public sealed class WorksDeviceSession : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile DeviceGrant? _current;

    internal WorksDeviceSession(HttpClient http, DeviceGrant grant)
    {
        _http = http;
        Validate(grant, null);
        _current = grant;
        DeviceId = grant.Device.Id;
        TenantId = grant.TenantId;
        SubjectId = grant.SubjectId;
        Credentials = new(http.BaseAddress!, new WorksServiceCredentials.DeviceStore(ReadAccessAsync));
    }

    public Guid DeviceId { get; }
    public Guid TenantId { get; }
    public Guid SubjectId { get; }
    public RemoteDevice? Device => _current?.Device;
    public WorksServiceCredentials Credentials { get; }

    /// <summary>Exchanges a personal service key for a short-lived device credential. The key is not retained.</summary>
    public static Task<WorksDeviceSession> SignInAsync(WorksServiceCredentials credentials, string deviceName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        return SignInCoreAsync(credentials.ServiceAddress, deviceName, (http, token) =>
            new WorksServiceTransport(http, "device", credentials).ReadAsync(
                Post("v1/sessions", new DeviceLogin(deviceName), WorksProtocolJson.Default.DeviceLogin),
                WorksProtocolJson.Default.DeviceGrant, token), cancellationToken);
    }

    /// <summary>Runs organization sign-in through the host's system browser. No password is requested by Works.</summary>
    public static Task<WorksDeviceSession> SignInWithOrganizationAsync(Uri address, string deviceName,
        Func<Uri, CancellationToken, Task> openBrowser, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(openBrowser);
        return SignInCoreAsync(address, deviceName, async (http, token) =>
        {
            var transport = new WorksServiceTransport(http, "organization");
            const string route = "v1/sessions/organization";
            var login = await transport.ReadAsync(new(HttpMethod.Get, route),
                WorksProtocolJson.Default.OrganizationLogin, token).ConfigureAwait(false);
            var code = await WorksOrganizationLogin.AuthorizeAsync(login, deviceName, openBrowser, token).ConfigureAwait(false);
            return await transport.ReadAsync(Post(route, code, WorksProtocolJson.Default.OrganizationCode),
                WorksProtocolJson.Default.DeviceGrant, token).ConfigureAwait(false);
        }, cancellationToken);
    }

    private static async Task<WorksDeviceSession> SignInCoreAsync(Uri address, string deviceName,
        Func<HttpClient, CancellationToken, Task<DeviceGrant>> exchange, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!WorksServiceCredentials.IsServiceAddress(address) || !address.AbsolutePath.EndsWith('/') ||
            address.UserInfo.Length != 0 || address.Fragment.Length != 0 || address.Query.Length != 0)
            throw new ArgumentException("请使用以斜杠结尾的 Works 服务地址。", nameof(address));
        if (string.IsNullOrWhiteSpace(deviceName) || deviceName.Length > 64 || deviceName.Trim() != deviceName || deviceName.Any(char.IsControl))
            throw new ArgumentException("设备名称应为 1 至 64 个可见字符。", nameof(deviceName));
        token.ThrowIfCancellationRequested();
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
        try { return new(http, await exchange(http, token).ConfigureAwait(false)); }
        catch { http.Dispose(); throw; }
    }

    private static HttpRequestMessage Post<T>(string path, T body, JsonTypeInfo<T> type) =>
        new(HttpMethod.Post, path) { Content = JsonContent.Create(body, type) };

    public async Task RefreshAsync(CancellationToken token = default)
    {
        var before = _current ?? throw Expired();
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_current is null) throw Expired();
            if (ReferenceEquals(_current, before)) await RotateAsync(before, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async ValueTask<string?> ReadAccessAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = _current ?? throw Expired();
            if (NeedsRefresh(current))
                current = await RotateAsync(current, token).ConfigureAwait(false);
            return current.AccessToken;
        }
        finally { _gate.Release(); }
    }

    private static bool NeedsRefresh(DeviceGrant grant) => DateTimeOffset.UtcNow >= grant.AccessExpiresAt ||
        (grant.AccessExpiresAt < grant.Device.ExpiresAt && DateTimeOffset.UtcNow >= grant.AccessExpiresAt.AddSeconds(-20));

    private async Task<DeviceGrant> RotateAsync(DeviceGrant before, CancellationToken token)
    {
        if (before.Device.ExpiresAt <= DateTimeOffset.UtcNow) { _current = null; throw Expired(); }
        token.ThrowIfCancellationRequested();
        var request = new HttpRequestMessage(HttpMethod.Post, "v1/sessions/refresh");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", before.RefreshToken);
        try
        {
            var next = await new WorksServiceTransport(_http, "device").ReadAsync(request,
                WorksProtocolJson.Default.DeviceGrant, token).ConfigureAwait(false);
            Validate(next, before);
            _current = next;
            return next;
        }
        catch
        {
            // A lost response may already have consumed the grant. Never resend it automatically.
            _current = null;
            throw;
        }
    }

    private static void Validate(DeviceGrant grant, DeviceGrant? previous)
    {
        if (grant is not { Device: { Name.Length: > 0 and <= 64 }, AccessToken.Length: 64, RefreshToken.Length: 64 } ||
            !grant.AccessToken.All(Uri.IsHexDigit) || !grant.RefreshToken.All(Uri.IsHexDigit) ||
            grant.AccessToken == grant.RefreshToken || grant.SubjectId == Guid.Empty || grant.TenantId == Guid.Empty ||
            grant.Device.Id == Guid.Empty || grant.AccessExpiresAt > grant.Device.ExpiresAt ||
            grant.Device.RefreshedAt < grant.Device.SignedInAt || grant.AccessExpiresAt <= grant.Device.RefreshedAt ||
            previous is not null && (grant.Device.Id != previous.Device.Id || grant.TenantId != previous.TenantId ||
                grant.SubjectId != previous.SubjectId || grant.RefreshToken == previous.RefreshToken ||
                grant.AccessToken == previous.AccessToken || grant.Device.ExpiresAt != previous.Device.ExpiresAt))
            throw WorksSdk.Error("INVALID_RESPONSE", "device", "设备会话响应无效。", "请重新登录。");
    }

    /// <summary>Revokes this device on the service and clears its local credentials even when the network fails.</summary>
    public async Task SignOutAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_current is not { } grant || grant.Device.ExpiresAt <= DateTimeOffset.UtcNow) return;
            if (grant.AccessExpiresAt <= DateTimeOffset.UtcNow)
                grant = await RotateAsync(grant, token).ConfigureAwait(false);
            var request = new HttpRequestMessage(HttpMethod.Delete, $"v1/sessions/{DeviceId:D}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.AccessToken);
            await new WorksServiceTransport(_http, "device").DeleteAsync(request, token).ConfigureAwait(false);
        }
        catch (WorksSdkException e) when (e.Diagnostic.Code is "AUTH_REQUIRED" or "SESSION_EXPIRED" or "DEVICE_NOT_FOUND") { }
        finally
        {
            _current = null;
            _http.Dispose();
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await SignOutAsync(timeout.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is HttpRequestException or WorksSdkException or OperationCanceledException or IOException)
        {
            _http.Dispose();
            _current = null;
        }
    }

    private static WorksSdkException Expired() => WorksSdk.Error("SESSION_EXPIRED", "device",
        "登录已失效，请重新连接。", "请重新登录后继续。");
}
