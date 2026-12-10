using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    private const int PresentationLeaseSeconds = 15;
    private const int PresentationLeaseLimit = 256;
    private readonly Dictionary<(Guid Tenant, Guid Document), PresentationLease> _presentationLeases = [];

    internal Task<RemotePresentationWriteLease> AcquirePresentationLeaseAsync(ServicePrincipal caller, Guid id, LinkTicket? ticket,
        RemotePresentationWriteLeaseRequest request, CancellationToken token) => Locked(async () =>
    {
        var record = await AuthorizePresentationWriter(caller, id, ticket, token);
        if (request.IdempotencyKey == Guid.Empty || request.BaseRevision < 0)
            throw Invalid("演示编辑锁需要有效的基线修订和幂等键。");
        RequireRevision(record, request.BaseRevision);
        var active = await ActivePresentationLeaseAsync(record, token);
        if (active is not null && (active.Lease.IdempotencyKey != request.IdempotencyKey || !active.Authority.Matches(caller, ticket)))
            throw PresentationLocked();

        var now = DateTimeOffset.UtcNow;
        foreach (var entry in _presentationLeases.Where(pair => pair.Value.Lease.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
            _presentationLeases.Remove(entry);
        var scope = (record.Tenant, record.Id);
        if (!_presentationLeases.ContainsKey(scope) && _presentationLeases.Count >= PresentationLeaseLimit)
            throw Error(429, "PRESENTATION_LOCK_LIMIT", "服务当前的演示编辑锁已满。", "稍后重试。", true);
        var expires = now.AddSeconds(PresentationLeaseSeconds);
        if (ticket is not null && ticket.ExpiresAt < expires) expires = ticket.ExpiresAt;
        var lease = new RemotePresentationWriteLease(request.IdempotencyKey, record.Current.Revision, expires);
        _presentationLeases[scope] = new(new(caller, ticket), lease);
        return lease;
    }, token);

    internal Task ReleasePresentationLeaseAsync(ServicePrincipal caller, Guid id, LinkTicket? ticket, Guid key,
        CancellationToken token) => Locked(async () =>
    {
        var record = await AuthorizePresentationWriter(caller, id, ticket, token);
        var scope = (record.Tenant, record.Id);
        var active = _presentationLeases.GetValueOrDefault(scope);
        if (active?.Lease.IdempotencyKey == key && active.Authority.Matches(caller, ticket))
            _presentationLeases.Remove(scope);
        return true;
    }, token);

    private async Task<ArchiveDocument> AuthorizePresentationWriter(ServicePrincipal caller, Guid id, LinkTicket? ticket,
        CancellationToken token)
    {
        var record = ticket is null ? (await Authorize(caller, id, RemoteDocumentRole.Editor, token)).Record
            : await RequireSharedEditor(ticket, token);
        if (record.Kind != DocumentKind.Presentation) throw Invalid("只有演示文稿支持此短期编辑锁。");
        return record;
    }

    private async Task<PresentationLease?> ActivePresentationLeaseAsync(ArchiveDocument record, CancellationToken token)
    {
        var scope = (record.Tenant, record.Id);
        if (record.Kind != DocumentKind.Presentation || !_presentationLeases.TryGetValue(scope, out var active)) return null;

        var now = DateTimeOffset.UtcNow;
        if (active.Lease.ExpiresAt > now && active.Lease.BaseRevision == record.Current.Revision)
        {
            var space = active.Authority.Ticket is { IsFolderGrant: true } ? await ReadFileSpaceAsync(record.Tenant, token) : null;
            var access = PresenceAccess(record, space, active.Authority, now);
            if (access is { } allowed && active.Authority.Ticket is { } shared)
                access = SharedAdmissionAccess(record, shared, allowed, now);
            if (access == RemoteLinkAccess.Edit) return active;
        }

        _presentationLeases.Remove(scope);
        return null;
    }

    private async Task RequirePresentationWriteAsync(ArchiveDocument record, Guid actor, Guid key, LinkTicket? ticket,
        CancellationToken token)
    {
        var active = await ActivePresentationLeaseAsync(record, token);
        if (active is not null && (active.Lease.IdempotencyKey != key ||
            !active.Authority.Matches(new(record.Tenant, actor), ticket))) throw PresentationLocked();
    }

    private static JobFailure PresentationLocked() => Error(409, "PRESENTATION_LOCKED",
        "另一位协作者正在提交演示文稿的结构修改。", "稍后重试，当前编辑会保留在草稿中。", true);

    private sealed record PresentationLease(PresenceAuthority Authority, RemotePresentationWriteLease Lease);
}
