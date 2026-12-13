using System.Diagnostics;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    private const int SharedCapacityRoomLimit = 256;
    private const int SharedRateBudgetLimit = 65_536;
    private readonly Dictionary<(Guid Tenant, Guid Document), Dictionary<Guid, SharedAdmission>> _sharedCapacity = [];
    private readonly Dictionary<(Guid Tenant, Guid Document, Guid Subject), SharedOperationBudget> _sharedOperationRates = [];
    private DateTimeOffset _nextCapacitySweep;

    private async Task<LinkTicket> AdmitSharedAsync(ArchiveDocument record, ArchiveLink link, LinkTicket ticket,
        Guid? clientSessionId, CancellationToken token)
    {
        if (_configuration.SharedCapacityFor(record.Kind) is not { } policy) return ticket;

        var now = DateTimeOffset.UtcNow;
        if (now >= _nextCapacitySweep)
        {
            foreach (var (scope, sessions) in _sharedCapacity.ToArray())
                foreach (var (id, admission) in sessions.ToArray())
                    if (!admission.IsOccupied(now)) RemoveSharedAdmission(scope, sessions, id);
            foreach (var expired in _sharedOperationRates.Where(entry => entry.Value.CanRemove()).Select(entry => entry.Key).ToArray())
                _sharedOperationRates.Remove(expired);
            _nextCapacitySweep = now.AddSeconds(1);
        }

        var key = (record.Tenant, record.Id);
        if (_sharedCapacity.TryGetValue(key, out var room))
        {
            var space = room.Values.Any(admission => admission.Ticket.IsFolderGrant)
                ? await ReadFileSpaceAsync(record.Tenant, token) : null;
            now = DateTimeOffset.UtcNow;
            foreach (var (id, admission) in room.ToArray())
            {
                if (PresenceAccess(record, space, new(admission.Ticket.Principal, admission.Ticket), now) is null)
                    admission.Release();
                if (!admission.IsOccupied(now)) RemoveSharedAdmission(key, room, id);
            }
        }
        if (ticket.ExpiresAt <= now) throw SharedAdmissionExpired();

        if (clientSessionId is { } client && client != Guid.Empty && room is not null)
        {
            var admitted = room.Values.FirstOrDefault(admission => admission.ClientSessionId == client &&
                admission.IsActive(now) && SameSharedAuthority(admission.Ticket, ticket));
            if (admitted is not null)
            {
                var renewed = ticket with { CapacityId = admitted.Ticket.CapacityId };
                admitted.Renew(renewed);
                return renewed;
            }
        }

        var requested = link.Public.Access;
        var effective = requested;
        int viewers = room?.Values.Count(admission => admission.EffectiveAccess == RemoteLinkAccess.View) ?? 0;
        int writers = (room?.Count ?? 0) - viewers;
        if (requested != RemoteLinkAccess.View && writers >= policy.Editors) effective = RemoteLinkAccess.View;
        if (effective == RemoteLinkAccess.View && viewers >= policy.Viewers) throw SharedCapacityFull();
        if ((room is null || room.Count == 0) && _sharedCapacity.Count >= SharedCapacityRoomLimit) throw SharedCapacityFull();
        var operations = effective == RemoteLinkAccess.View ? null : ReserveSharedOperations(record, ticket.Subject, policy.WritesPerMinute);
        if (room is null || room.Count == 0)
        {
            room = [];
            _sharedCapacity.Add(key, room);
        }

        Guid session = Guid.NewGuid();
        var issued = ticket with { CapacityId = session };
        room.Add(session, new(issued, clientSessionId, requested, effective, policy.IdleSeconds, operations, _configuration.Devices));
        return issued;
    }

    private SharedOperationBudget ReserveSharedOperations(ArchiveDocument record, Guid subject, int writesPerMinute)
    {
        var key = (record.Tenant, record.Id, subject);
        if (!_sharedOperationRates.TryGetValue(key, out var budget))
        {
            if (_sharedOperationRates.Count >= SharedRateBudgetLimit) throw SharedCapacityFull();
            budget = new(writesPerMinute);
            _sharedOperationRates.Add(key, budget);
        }
        budget.Reserve();
        return budget;
    }

    private SharedAdmission? FindSharedAdmission(ArchiveDocument record, LinkTicket ticket, DateTimeOffset now) =>
        ticket.CapacityId is { } id && _sharedCapacity.TryGetValue((record.Tenant, record.Id), out var room) &&
        room.TryGetValue(id, out var admission) && SameSharedAuthority(admission.Ticket, ticket) &&
        admission.IsActive(now) ? admission : null;

    private ArchiveLink ApplySharedAdmission(ArchiveDocument record, ArchiveLink link, LinkTicket ticket)
    {
        if (_configuration.SharedCapacityFor(record.Kind) is null) return link;
        var admission = FindSharedAdmission(record, ticket, DateTimeOffset.UtcNow) ?? throw SharedAdmissionExpired();
        admission.Touch();
        return admission.EffectiveAccess < link.Public.Access
            ? link with { Public = link.Public with { Access = admission.EffectiveAccess } } : link;
    }

    private RemoteLinkAccess? SharedAdmissionAccess(ArchiveDocument record, LinkTicket ticket, RemoteLinkAccess allowed,
        DateTimeOffset now)
    {
        if (_configuration.SharedCapacityFor(record.Kind) is null) return allowed;
        var admission = FindSharedAdmission(record, ticket, now);
        return admission is null ? null : admission.EffectiveAccess < allowed ? admission.EffectiveAccess : allowed;
    }

    internal Task<IDisposable?> CheckSharedOperationAsync(LinkTicket ticket, RemoteLinkAccess minimum, CancellationToken token)
    {
        // Configured documents always have a signed admission on their document grants.
        if (ticket.CapacityId is null) return Task.FromResult<IDisposable?>(null);
        return Locked<IDisposable?>(async () =>
        {
            var (record, link) = await RequireLink(ticket, token);
            if (_configuration.SharedCapacityFor(record.Kind) is null) return null;
            var admission = FindSharedAdmission(record, ticket, DateTimeOffset.UtcNow) ?? throw SharedAdmissionExpired();
            if (link.Public.Access < minimum)
                throw LinkForbidden(admission.EffectiveAccess < admission.RequestedAccess
                    ? "此会话因编辑名额已满而进入只读模式。"
                    : "此链接未授予该操作的权限。");
            return admission.BeginWrite();
        }, token);
    }

    internal Task ReleaseSharedCapacityAsync(LinkTicket ticket, CancellationToken token) => Locked(() =>
    {
        var key = (ticket.Identity.Tenant, ticket.ResourceId);
        if ((!ticket.IsFolderGrant || ticket.FolderFileId.HasValue) && ticket.CapacityId is { } id &&
            _sharedCapacity.TryGetValue(key, out var room) && room.TryGetValue(id, out var admission) &&
            SameSharedAuthority(admission.Ticket, ticket))
        {
            admission.Release();
            // Reject the old ticket immediately. Its finalizing write keeps the seat until the request has unwound.
            if (!admission.IsOccupied(DateTimeOffset.UtcNow)) RemoveSharedAdmission(key, room, id);
        }
        return Task.FromResult(true);
    }, token);

    private void RemoveSharedAdmission((Guid Tenant, Guid Document) key, Dictionary<Guid, SharedAdmission> room, Guid id)
    {
        if (!room.Remove(id, out var removed)) return;
        removed.ReleaseOperations();
        if (room.Count == 0) _sharedCapacity.Remove(key);
        if (_presenceRooms.TryGetValue(key, out var present))
        {
            foreach (var connection in present.Where(entry => entry.Value.Authority.Ticket?.CapacityId == id)
                         .Select(entry => entry.Key).ToArray())
                present.Remove(connection);
            if (present.Count == 0) _presenceRooms.Remove(key);
        }
        if (_presentationLeases.GetValueOrDefault(key)?.Authority.Ticket?.CapacityId == id) _presentationLeases.Remove(key);
    }

    private static bool SameSharedAuthority(LinkTicket issued, LinkTicket current) =>
        issued.Identity == current.Identity && issued.Subject == current.Subject && issued.DeviceId == current.DeviceId &&
        issued.IsFolderGrant == current.IsFolderGrant && issued.FolderFileId == current.FolderFileId;

    private static JobFailure SharedCapacityFull() =>
        Error(429, "SHARE_CAPACITY_FULL", "当前共享文档的可用席位已满。", "已有会话离开后，重新打开链接。", true);

    private static JobFailure SharedAdmissionExpired() =>
        Error(401, "SHARE_SESSION_EXPIRED", "当前共享会话的席位已释放。", "重新打开链接后继续。", true);

    private sealed class SharedOperationBudget(int writesPerMinute)
    {
        private long _lastRefill = Stopwatch.GetTimestamp();
        private long _lastRelease = Stopwatch.GetTimestamp();
        private double _remaining = writesPerMinute;
        private int _holders;

        internal void Reserve() => _holders++;

        internal void Release()
        {
            _holders--;
            _lastRelease = Stopwatch.GetTimestamp();
        }

        // Keep budget state across an exit and rejoin until the previous rate could have fully replenished.
        internal bool CanRemove() => _holders == 0 && Stopwatch.GetElapsedTime(_lastRelease) >= TimeSpan.FromMinutes(1);

        internal void Consume()
        {
            long now = Stopwatch.GetTimestamp();
            _remaining = Math.Min(writesPerMinute,
                _remaining + Stopwatch.GetElapsedTime(_lastRefill, now).TotalMinutes * writesPerMinute);
            _lastRefill = now;
            if (_remaining < 1)
                throw Error(429, "SHARE_OPERATION_RATE", "共享编辑操作过于频繁。", "稍后重试，避免重复提交。", true);
            _remaining--;
        }
    }

    private sealed class SharedAdmission(LinkTicket ticket, Guid? clientSessionId, RemoteLinkAccess requested,
        RemoteLinkAccess effective, int idleSeconds, SharedOperationBudget? operations, DeviceSessions devices)
    {
        private long _lastActivity = Stopwatch.GetTimestamp();
        private int _activeWrites;
        private bool _released;

        internal LinkTicket Ticket { get; private set; } = ticket;
        internal Guid? ClientSessionId { get; } = clientSessionId;
        internal RemoteLinkAccess RequestedAccess { get; } = requested;
        internal RemoteLinkAccess EffectiveAccess { get; } = effective;

        internal bool IsActive(DateTimeOffset now) => !_released && Ticket.ExpiresAt > now &&
            (Ticket.DeviceId is not { } device || devices.IsActive(device)) &&
            (Volatile.Read(ref _activeWrites) > 0 ||
             Stopwatch.GetElapsedTime(Volatile.Read(ref _lastActivity)).TotalSeconds < idleSeconds);

        internal bool IsOccupied(DateTimeOffset now) => Volatile.Read(ref _activeWrites) > 0 || IsActive(now);

        internal void Touch() => Volatile.Write(ref _lastActivity, Stopwatch.GetTimestamp());

        internal void Release() => _released = true;

        internal void ReleaseOperations() => operations?.Release();

        internal void Renew(LinkTicket renewed)
        {
            Ticket = renewed;
            Touch();
        }

        internal IDisposable BeginWrite()
        {
            if (operations is null) throw LinkForbidden("此链接未授予该操作的权限。");
            operations.Consume();
            Interlocked.Increment(ref _activeWrites);
            return new ActiveWrite(this);
        }

        private sealed class ActiveWrite(SharedAdmission admission) : IDisposable
        {
            private SharedAdmission? _admission = admission;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _admission, null) is not { } active) return;
                active.Touch();
                Interlocked.Decrement(ref active._activeWrites);
            }
        }
    }
}
