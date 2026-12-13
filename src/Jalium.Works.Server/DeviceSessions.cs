using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

/// <summary>Process-local sessions. A restart also invalidates every outstanding grant.</summary>
internal sealed class DeviceSessions(TimeProvider clock, TimeSpan accessLifetime, TimeSpan sessionLifetime)
{
    private const int MaxDevices = 12;
    private const int MaxRotations = 256;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _devices = [];
    private readonly Dictionary<string, Entry> _access = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> _refresh = new(StringComparer.Ordinal);

    private sealed class Entry(ServicePrincipal owner, RemoteDevice device)
    {
        internal readonly ServicePrincipal Owner = owner;
        internal RemoteDevice Device = device;
        internal string? AccessDigest;
        internal DateTimeOffset AccessExpiresAt;
        internal string? RefreshDigest;
        internal readonly List<string> Grants = [];
    }

    internal static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    internal DeviceGrant Issue(ServicePrincipal owner, string name, DateTimeOffset? organizationExpiry = null, bool mfa = false)
    {
        if (name is not { Length: >= 1 and <= 64 } || name.Trim() != name || name.Any(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw DocumentArchive.Invalid("设备名称应为 1 至 64 个可见字符。");

        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var stale in _devices.Values.Where(e => now >= e.Device.ExpiresAt).ToArray()) Remove(stale);
            var expires = now + sessionLifetime;
            if (organizationExpiry is { } limit && limit < expires) expires = limit;
            if (expires <= now) throw InvalidGrant();
            if (_devices.Values.Count(e => e.Owner == owner) >= MaxDevices || _devices.Count >= 4096)
                throw ConversionQueue.Failure(429, "DEVICE_LIMIT", "登录设备数量已达上限。", "请在已登录的设备上注销不用的会话。");
            var entry = new Entry(owner, new(Guid.NewGuid(), name, organizationExpiry.HasValue, mfa, now, now, expires));
            _devices.Add(entry.Device.Id, entry);
            return Rotate(entry, now);
        }
    }

    internal ServicePrincipal? Authenticate(string digest, out Guid? deviceId)
    {
        lock (_gate)
        {
            deviceId = null;
            if (!_access.TryGetValue(digest, out var entry) || clock.GetUtcNow() >= entry.AccessExpiresAt) return null;
            deviceId = entry.Device.Id;
            return entry.Owner;
        }
    }

    internal bool IsActive(Guid id)
    {
        lock (_gate) return _devices.TryGetValue(id, out var entry) && entry.Device.ExpiresAt > clock.GetUtcNow();
    }

    internal DeviceGrant Refresh(string digest)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (!_refresh.TryGetValue(digest, out var entry)) throw InvalidGrant();
            // Remember spent digests until sign-out or expiration. Reuse revokes the entire device,
            // including any access and refresh tokens already issued to a concurrent caller.
            if (now >= entry.Device.ExpiresAt || entry.RefreshDigest != digest || entry.Grants.Count > MaxRotations)
            {
                Remove(entry);
                throw InvalidGrant();
            }
            return Rotate(entry, now);
        }
    }

    internal RemoteDeviceDirectory List(ServicePrincipal owner, Guid? current)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            return new(owner.TenantId, owner.SubjectId, current,
                [.. _devices.Values.Where(e => e.Owner == owner && e.Device.ExpiresAt > now).Select(e => e.Device)
                    .OrderByDescending(d => d.Id == current).ThenByDescending(d => d.RefreshedAt)]);
        }
    }

    internal void Revoke(ServicePrincipal owner, Guid id)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(id, out var entry) || entry.Owner != owner)
                throw ConversionQueue.Failure(404, "DEVICE_NOT_FOUND", "该设备已注销或不可见。", "刷新设备列表。");
            Remove(entry);
        }
    }

    internal void RevokeOthers(ServicePrincipal owner, Guid? current)
    {
        lock (_gate)
        {
            if (current is not { } id || !_devices.TryGetValue(id, out var entry) || entry.Owner != owner ||
                clock.GetUtcNow() >= entry.Device.ExpiresAt) throw InvalidGrant();
            foreach (var other in _devices.Values.Where(e => e.Owner == owner && e != entry).ToArray()) Remove(other);
        }
    }

    private DeviceGrant Rotate(Entry entry, DateTimeOffset now)
    {
        var access = Secret();
        var refresh = Secret();
        if (entry.AccessDigest is { } old) _access.Remove(old);
        entry.Device = entry.Device with { RefreshedAt = now };
        entry.AccessExpiresAt = now + accessLifetime < entry.Device.ExpiresAt ? now + accessLifetime : entry.Device.ExpiresAt;
        _access.Add(entry.AccessDigest = Digest(access), entry);
        _refresh.Add(entry.RefreshDigest = Digest(refresh), entry);
        entry.Grants.Add(entry.RefreshDigest);
        return new(entry.Owner.TenantId, entry.Owner.SubjectId, entry.Device, entry.AccessExpiresAt, access, refresh);
    }

    private void Remove(Entry entry)
    {
        _devices.Remove(entry.Device.Id);
        if (entry.AccessDigest is not null) _access.Remove(entry.AccessDigest);
        foreach (string digest in entry.Grants) _refresh.Remove(digest);
    }

    internal static JobFailure InvalidGrant() => ConversionQueue.Failure(401, "SESSION_EXPIRED",
        "登录已失效，请重新连接。", "使用组织登录或服务令牌重新登录。");
}
