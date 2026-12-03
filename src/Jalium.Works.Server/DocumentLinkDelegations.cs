using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    private const int MaximumLinkDelegations = 200;

    internal Task<RemoteLinkDelegationList> ListLinkDelegationsAsync(ServicePrincipal caller, Guid id, CancellationToken token) =>
        Locked(async () =>
        {
            var (record, _) = await Authorize(caller, id, RemoteDocumentRole.Owner, token);
            return DescribeDelegations(record.LinkDelegations);
        }, token);

    internal Task<RemoteLinkDelegation> GrantLinkDelegationAsync(ServicePrincipal caller, Guid id, RemoteLinkDelegationRequest request,
        CancellationToken token) => Locked(async () =>
    {
        var (record, _) = await Authorize(caller, id, RemoteDocumentRole.Owner, token);
        if (record.Kind == DocumentKind.Pdf && request.AccessLimit == RemoteLinkAccess.Edit)
            throw Invalid("PDF 的链接权限上限为批注。");
        var change = SetLinkDelegation(caller, record.LinkDelegations, record.Links, request);
        if (change.Delegations != record.LinkDelegations)
            await Commit(record with { LinkDelegations = change.Delegations, Links = change.Links }, null, token);
        return change.Grant;
    }, token);

    internal Task<bool> RevokeLinkDelegationAsync(ServicePrincipal caller, Guid id, Guid delegationId, CancellationToken token) =>
        Locked(async () =>
        {
            var (record, _) = await Authorize(caller, id, RemoteDocumentRole.Owner, token);
            var grant = record.LinkDelegations.Values.FirstOrDefault(item => item.Id == delegationId);
            if (grant is null) return false;
            await Commit(record with
            {
                LinkDelegations = record.LinkDelegations.Remove(grant.SubjectId),
                Links = RemoveDelegatedLinks(record.Links, grant.Id)
            }, null, token);
            return true;
        }, token);

    internal Task<RemoteLinkDelegationList> ListFolderLinkDelegationsAsync(ServicePrincipal caller, Guid id, CancellationToken token) =>
        Locked(async () =>
        {
            var state = await ReadFileSpaceAsync(caller.TenantId, token);
            var folder = RequireManagedFolder(state, caller.SubjectId, id);
            return DescribeDelegations(folder.LinkDelegations);
        }, token);

    internal Task<RemoteLinkDelegation> GrantFolderLinkDelegationAsync(ServicePrincipal caller, Guid id, RemoteLinkDelegationRequest request,
        CancellationToken token) => Locked(async () =>
    {
        var state = await ReadFileSpaceAsync(caller.TenantId, token);
        var folder = RequireManagedFolder(state, caller.SubjectId, id);
        var change = SetLinkDelegation(caller, folder.LinkDelegations, folder.Links, request);
        if (change.Delegations != folder.LinkDelegations)
            await SaveFolder(state, caller.TenantId, folder, folder with { LinkDelegations = change.Delegations, Links = change.Links }, token);
        return change.Grant;
    }, token);

    internal Task<bool> RevokeFolderLinkDelegationAsync(ServicePrincipal caller, Guid id, Guid delegationId, CancellationToken token) =>
        Locked(async () =>
        {
            var state = await ReadFileSpaceAsync(caller.TenantId, token);
            var folder = RequireManagedFolder(state, caller.SubjectId, id);
            var grant = folder.LinkDelegations.Values.FirstOrDefault(item => item.Id == delegationId);
            if (grant is null) return false;
            await SaveFolder(state, caller.TenantId, folder, folder with
            {
                LinkDelegations = folder.LinkDelegations.Remove(grant.SubjectId),
                Links = RemoveDelegatedLinks(folder.Links, grant.Id)
            }, token);
            return true;
        }, token);

    private async Task<(ArchiveDocument Document, RemoteLinkDelegation? Grant)> RequireDocumentLinkManager(
        ServicePrincipal caller, Guid id, CancellationToken token)
    {
        var record = await ReadAsync(caller.TenantId, id, token);
        if (record is null || await IsFileTrashedAsync(caller.TenantId, id, token)) throw Missing();
        if (record.Owner == caller.SubjectId) return (record, null);
        if (ActiveDelegation(caller.TenantId, caller.SubjectId, record.LinkDelegations) is { } grant) return (record, grant);
        if (RoleFor(record, caller) is not null)
            throw Error(403, "PERMISSION_DENIED", "当前账户没有此文件的分享权。", "请文件所有者授予分享权限。");
        throw Missing();
    }

    private (FileSpaceFolder Folder, RemoteLinkDelegation? Grant) RequireFolderLinkManager(
        FileSpaceState state, ServicePrincipal caller, Guid id)
    {
        var folder = state.Folders.FirstOrDefault(value => value.Id == id) ?? throw FileSpaceMissing();
        if (ActiveDelegation(caller.TenantId, caller.SubjectId, folder.LinkDelegations) is { } grant) return (folder, grant);
        return (RequireManagedFolder(state, caller.SubjectId, id), null);
    }

    private Task SaveFolder(FileSpaceState state, Guid tenant, FileSpaceFolder old, FileSpaceFolder updated, CancellationToken token) =>
        CommitFileSpaceAsync(tenant, state with { Folders = state.Folders.Replace(old, updated) }, token);

    private RemoteLinkDelegation? ActiveDelegation(Guid tenant, Guid subject, ImmutableDictionary<Guid, RemoteLinkDelegation> available) =>
        available.TryGetValue(subject, out var grant) && grant.ExpiresAt > DateTimeOffset.UtcNow &&
        _configuration.ContainsSubject(tenant, subject) ? grant : null;

    private bool LinkDelegationIsLive(Guid tenant, ArchiveLink entry, ImmutableDictionary<Guid, RemoteLinkDelegation> available) =>
        entry.DelegationId is null ||
        entry.Public.DelegatedBy is { } subject && ActiveDelegation(tenant, subject, available) is { } grant &&
        grant.Id == entry.DelegationId && Covers(grant, entry.Public.Audience, entry.Public.Access, entry.Public.ExpiresAt, entry.Public.CanDownload);

    private static void CheckLinkLimits(RemoteLinkDelegation? grant, RemoteLinkOptions options)
    {
        if (grant is not null && !Covers(grant, options.Audience, options.Access, options.ExpiresAt, options.CanDownload))
            throw LinkForbidden("此链接超出授权允许的共享范围、权限或到期时间。");
    }

    private static bool Covers(RemoteLinkDelegation grant, RemoteLinkAudience audience, RemoteLinkAccess access,
        DateTimeOffset expiresAt, bool canDownload) =>
        audience <= grant.AudienceLimit && access <= grant.AccessLimit && expiresAt <= grant.ExpiresAt &&
        (!canDownload || grant.CanDownload);

    private static ArchiveLink BindDelegation(ArchiveLink entry, RemoteLinkDelegation? planned, RemoteLinkDelegation? current)
    {
        if (planned?.Id != current?.Id)
            throw Error(409, "LINK_DELEGATION_CONFLICT", "分享授权已更新。", "刷新权限后重新创建链接。", true);
        return current is null ? entry : entry with
        {
            DelegationId = current.Id,
            Public = entry.Public with { DelegatedBy = current.SubjectId }
        };
    }

    private static bool CanManageLink(RemoteLinkDelegation? grant, ArchiveLink entry) => grant is null || entry.DelegationId == grant.Id;

    private static RemoteLinkDelegationList DescribeDelegations(ImmutableDictionary<Guid, RemoteLinkDelegation> grants) =>
        new([.. grants.Values.OrderBy(value => value.SubjectId)]);

    private DelegationChange SetLinkDelegation(ServicePrincipal owner, ImmutableDictionary<Guid, RemoteLinkDelegation> grants,
        ImmutableDictionary<Guid, ArchiveLink> links, RemoteLinkDelegationRequest request)
    {
        if (request.SubjectId == owner.SubjectId || !_configuration.ContainsSubject(owner.TenantId, request.SubjectId) ||
            !Enum.IsDefined(request.AudienceLimit) || !Enum.IsDefined(request.AccessLimit) ||
            request.ExpiresAt <= DateTimeOffset.UtcNow || request.ExpectedId == Guid.Empty)
            throw Invalid("请选择同组织的其他账户、有效期限和权限上限。");
        var previous = grants.GetValueOrDefault(request.SubjectId);
        var desired = new RemoteLinkDelegation(previous?.Id ?? Guid.NewGuid(), request.SubjectId, request.AudienceLimit, request.AccessLimit,
            request.ExpiresAt.ToUniversalTime(), request.CanDownload);
        if (desired == previous)
            return new(grants, links, desired);
        if (request.ExpectedId != previous?.Id)
            throw Error(409, "LINK_DELEGATION_CONFLICT", "分享授权已更新。", "刷新委派列表后重试。", true);
        if (previous is null && grants.Count >= MaximumLinkDelegations)
            throw Limit("分享委派已达到数量上限。");
        if (previous is not null)
        {
            desired = desired with { Id = Guid.NewGuid() };
            links = RemoveDelegatedLinks(links, previous.Id);
        }
        return new(grants.SetItem(desired.SubjectId, desired), links, desired);
    }

    private static ImmutableDictionary<Guid, ArchiveLink> RemoveDelegatedLinks(ImmutableDictionary<Guid, ArchiveLink> links, Guid id) =>
        links.RemoveRange(links.Where(pair => pair.Value.DelegationId == id).Select(pair => pair.Key));

    internal static bool ValidLinkStore(Guid owner, ImmutableDictionary<Guid, ArchiveLink> links,
        ImmutableDictionary<Guid, RemoteLinkDelegation> grants)
    {
        if (links.Count > MaximumAccessLinks || grants.Count > MaximumLinkDelegations) return false;
        var ids = new HashSet<Guid>();
        foreach (var (subject, grant) in grants)
        {
            if (subject == Guid.Empty || subject == owner || grant is null || grant.SubjectId != subject ||
                grant.Id == Guid.Empty || !ids.Add(grant.Id) || grant.ExpiresAt == default || grant.ExpiresAt.Offset != TimeSpan.Zero ||
                !Enum.IsDefined(grant.AudienceLimit) || !Enum.IsDefined(grant.AccessLimit))
                return false;
        }
        foreach (var (id, entry) in links)
        {
            if (!ValidStoredLink(id, entry)) return false;
            if (entry.DelegationId is { } grantId &&
                (entry.Public.DelegatedBy is not { } author || !grants.TryGetValue(author, out var grant) || grant.Id != grantId ||
                !Covers(grant, entry.Public.Audience, entry.Public.Access, entry.Public.ExpiresAt, entry.Public.CanDownload)))
                return false;
        }
        return true;
    }

    private sealed record DelegationChange(ImmutableDictionary<Guid, RemoteLinkDelegation> Delegations,
        ImmutableDictionary<Guid, ArchiveLink> Links, RemoteLinkDelegation Grant);
}
