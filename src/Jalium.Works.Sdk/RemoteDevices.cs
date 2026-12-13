using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Sdk;

/// <summary>One live sign-in. A device name is supplied by the caller and does not prove device ownership.</summary>
public sealed record RemoteDevice(Guid Id, string Name, bool Organization, bool MultiFactor,
    DateTimeOffset SignedInAt, DateTimeOffset RefreshedAt, DateTimeOffset ExpiresAt);

public sealed record RemoteDeviceDirectory(Guid TenantId, Guid SubjectId, Guid? CurrentId,
    ImmutableArray<RemoteDevice> Devices);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DeviceLogin(string DeviceName);

internal sealed record OrganizationLogin(Uri AuthorizeEndpoint, string Issuer, string ClientId,
    string Scope, bool RequireMfa);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record OrganizationCode(string DeviceName, int Port, string Code, string Verifier)
{
    public override string ToString() => nameof(OrganizationCode);
    internal static string Redirect(int port) => $"http://127.0.0.1:{port}/works/callback";
}

internal sealed record DeviceGrant(Guid TenantId, Guid SubjectId, RemoteDevice Device, DateTimeOffset AccessExpiresAt,
    string AccessToken, string RefreshToken)
{
    public override string ToString() => nameof(DeviceGrant);
}

public sealed partial class WorksDocumentClient
{
    /// <summary>Lists only the signed-in account's active devices.</summary>
    public Task<RemoteDeviceDirectory> GetDevicesAsync(CancellationToken token = default) =>
        _transport.ReadAsync(new(HttpMethod.Get, "v1/sessions"), WorksProtocolJson.Default.RemoteDeviceDirectory, token);

    /// <summary>Revokes an individual device, including its outstanding access and refresh credentials.</summary>
    public Task RevokeDeviceAsync(Guid id, CancellationToken token = default) =>
        id == Guid.Empty ? throw new ArgumentException("请选择要注销的设备。", nameof(id)) :
            _transport.DeleteAsync($"v1/sessions/{id:D}", token);

    public Task RevokeOtherDevicesAsync(CancellationToken token = default) =>
        _transport.DeleteAsync("v1/sessions/others", token);
}
