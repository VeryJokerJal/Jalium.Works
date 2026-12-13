using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    internal async Task<RemoteCreatedLink> CreateFolderLinkAsync(ServicePrincipal caller, Guid id, RemoteLinkOptions request,
        CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        ValidateLinkOptions(caller, request, now);
        var planned = await Locked(async () =>
        {
            var state = await ReadFileSpaceAsync(caller.TenantId, token);
            var (_, grant) = RequireFolderLinkManager(state, caller, id);
            CheckLinkLimits(grant, request);
            return grant;
        }, token);

        var (entry, key) = await CreateAccessLinkAsync(caller.TenantId, id, request, now, token);
        return await Locked(async () =>
        {
            var state = await ReadFileSpaceAsync(caller.TenantId, token);
            var (folder, grant) = RequireFolderLinkManager(state, caller, id);
            var link = BindDelegation(entry, planned, grant);
            await SaveFolder(state, caller.TenantId, folder, folder with { Links = AddAccessLink(folder.Links, link) }, token);
            return new RemoteCreatedLink(link.Public, key);
        }, token);
    }

    internal Task<RemoteFolderLinks> ListFolderLinksAsync(ServicePrincipal caller, Guid id, CancellationToken token) => Locked(async () =>
    {
        var state = await ReadFileSpaceAsync(caller.TenantId, token);
        var (folder, grant) = RequireFolderLinkManager(state, caller, id);
        return new RemoteFolderLinks([.. folder.Links.Values.Where(entry => CanManageLink(grant, entry))
            .Select(entry => entry.Public).OrderByDescending(entry => entry.CreatedAt)]);
    }, token);

    internal Task<bool> RevokeFolderLinkAsync(ServicePrincipal caller, Guid id, Guid linkId, CancellationToken token) => Locked(async () =>
    {
        var state = await ReadFileSpaceAsync(caller.TenantId, token);
        var (folder, grant) = RequireFolderLinkManager(state, caller, id);
        if (!folder.Links.TryGetValue(linkId, out var entry) || !CanManageLink(grant, entry)) return false;
        await SaveFolder(state, caller.TenantId, folder, folder with { Links = folder.Links.Remove(linkId) }, token);
        return true;
    }, token);

    internal async Task<(RemoteFolderLinkGrant Grant, LinkTicket Ticket)> UnlockFolderLinkAsync(ServicePrincipal? caller,
        RemoteLinkUnlock request, CancellationToken token, Guid? deviceId = null)
    {
        var (identity, digest) = ReadAccessKey(request.Key);
        Guid actor = LinkActor(caller, identity);
        var entry = await Locked(async () =>
        {
            var share = await FindActiveFolderLinkAsync(identity, actor, token);
            RequireMatchingAccessKey(share.Link, digest);
            return share.Link;
        }, token);
        await RequireLinkPasswordAsync(entry, request.Password, token);
        return await Locked(async () =>
        {
            var share = await FindActiveFolderLinkAsync(identity, actor, token);
            var ticket = new LinkTicket(identity, actor, LinkSessionExpiry(share.Link), IsFolderGrant: true,
                CapacityId: request.SessionId == Guid.Empty ? null : request.SessionId, DeviceId: deviceId);
            var grant = new RemoteFolderLinkGrant(DescribeFolder(share), ticket.ExpiresAt, Sign(ticket));
            return (grant, ticket);
        }, token);
    }

    internal Task<RemoteSharedFolderSnapshot> GetSharedFolderAsync(LinkTicket ticket, CancellationToken token) => Locked(async () =>
    {
        var share = await RequireFolderRootAsync(ticket, token);
        var children = share.State.Folders.ToLookup(folder => folder.ParentId);
        var folders = new List<FileSpaceFolder> { share.Folder };
        for (int index = 0; index < folders.Count; index++)
            folders.AddRange(children[folders[index].Id].OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase).ThenBy(folder => folder.Id));

        var subfolders = folders.Skip(1).Select(folder => new RemoteSharedSubfolder(folder.Id, folder.ParentId!.Value, folder.Name));
        var visible = folders.Select(folder => folder.Id).ToHashSet();
        var files = ImmutableArray.CreateBuilder<RemoteSharedFolderFile>();
        foreach (var place in share.State.Placements)
        {
            if (place.TrashedAt.HasValue || place.FolderId is not { } folderId || !visible.Contains(folderId)) continue;
            var record = await ReadAsync(ticket.Identity.Tenant, place.DocumentId, token);
            if (record is null || record.Owner != share.Folder.Owner) continue;
            files.Add(new(record.Id, folderId, EffectiveName(record, place), record.Kind, record.Current.Revision, record.Current.Bytes));
        }
        return new RemoteSharedFolderSnapshot(share.State.Revision, DescribeFolder(share), [.. subfolders],
            [.. files.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase).ThenBy(file => file.DocumentId)]);
    }, token);

    internal Task<RemoteLinkGrant> OpenSharedFolderFileAsync(LinkTicket ticket, Guid fileId, CancellationToken token) => Locked(async () =>
    {
        if (!ticket.IsFolderGrant || ticket.FolderFileId.HasValue || fileId == Guid.Empty) throw LinkUnavailable();
        RequireLiveTicket(ticket);
        var child = ticket with { FolderFileId = fileId, CapacityId = null };
        var (record, link) = await RequireFolderFileAsync(child, token);
        var admitted = await AdmitSharedAsync(record, link, child, ticket.CapacityId, token);
        return CreateDocumentGrant(record, link, admitted);
    }, token);

    private Task<FolderShare> RequireFolderRootAsync(LinkTicket ticket, CancellationToken token)
    {
        if (!ticket.IsFolderGrant || ticket.FolderFileId.HasValue) throw LinkUnavailable();
        RequireLiveTicket(ticket);
        return FindActiveFolderLinkAsync(ticket.Identity, ticket.Subject, token);
    }

    private async Task<(ArchiveDocument Record, ArchiveLink Link)> RequireFolderFileAsync(LinkTicket ticket, CancellationToken token)
    {
        if (ticket.FolderFileId is not { } id) throw LinkUnavailable();
        var share = await FindActiveFolderLinkAsync(ticket.Identity, ticket.Subject, token);
        var place = Placement(share.State, id);
        if (place.TrashedAt.HasValue || !IsInSharedFolder(share, place.FolderId)) throw LinkUnavailable();
        var record = await ReadAsync(ticket.Identity.Tenant, id, token);
        if (record is null || record.Owner != share.Folder.Owner) throw LinkUnavailable();
        var access = FolderDocumentAccess(record.Kind, share.Link.Public.Access);
        return (record, access == share.Link.Public.Access
            ? share.Link : share.Link with { Public = share.Link.Public with { Access = access } });
    }

    private async Task<FolderShare> FindActiveFolderLinkAsync(LinkIdentity identity, Guid actor, CancellationToken token)
    {
        var state = await ReadFileSpaceAsync(identity.Tenant, token);
        return ActiveFolderLink(state, identity, actor, DateTimeOffset.UtcNow) ?? throw LinkUnavailable();
    }

    private FolderShare? ActiveFolderLink(FileSpaceState state, LinkIdentity identity, Guid actor, DateTimeOffset now)
    {
        var folder = state.Folders.FirstOrDefault(candidate => candidate.Id == identity.TargetId);
        return folder is not null && folder.Links.TryGetValue(identity.Link, out var link) &&
            link.Public.ExpiresAt > now && LinkDelegationIsLive(identity.Tenant, link, folder.LinkDelegations) &&
            MatchesAudience(link.Public, identity, actor) ? new(state, folder, link) : null;
    }

    private static RemoteLinkAccess FolderDocumentAccess(DocumentKind kind, RemoteLinkAccess access) =>
        kind == DocumentKind.Pdf && access == RemoteLinkAccess.Edit ? RemoteLinkAccess.Comment : access;

    private static bool IsInSharedFolder(FolderShare share, Guid? current)
    {
        while (current is { } id)
        {
            if (id == share.Folder.Id) return true;
            current = share.State.Folders.FirstOrDefault(folder => folder.Id == id)?.ParentId;
        }
        return false;
    }

    private static RemoteSharedFolder DescribeFolder(FolderShare share) =>
        new(share.Folder.Id, share.Folder.Name, share.Link.Public.Access, share.Link.Public.CanDownload);

    private sealed record FolderShare(FileSpaceState State, FileSpaceFolder Folder, ArchiveLink Link);
}
