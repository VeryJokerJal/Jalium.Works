using System.Collections.Immutable;
using System.Net.Http.Json;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

/// <summary>Sets the ceiling for links another account may create on a single resource.</summary>
public sealed record RemoteLinkDelegationRequest(Guid SubjectId, RemoteLinkAudience AudienceLimit, RemoteLinkAccess AccessLimit,
    DateTimeOffset ExpiresAt, bool CanDownload = false, Guid? ExpectedId = null);

public sealed record RemoteLinkDelegation(Guid Id, Guid SubjectId, RemoteLinkAudience AudienceLimit, RemoteLinkAccess AccessLimit,
    DateTimeOffset ExpiresAt, bool CanDownload);

public sealed record RemoteLinkDelegationList(ImmutableArray<RemoteLinkDelegation> Delegations);

/// <summary>Describes an explicitly delegated file or folder. A folder has no DocumentKind.</summary>
public sealed record RemoteDelegatedLinkTarget(Guid TargetId, string Name, DocumentKind? DocumentKind, RemoteLinkDelegation Delegation);

public sealed partial class WorksDocumentClient
{
    public Task<RemoteLinkDelegationList> ListLinkDelegationsAsync(Guid id, CancellationToken token = default) =>
        Read(DocumentPath(id) + "/link-delegations", WorksProtocolJson.Default.RemoteLinkDelegationList, token);

    public Task<RemoteLinkDelegation> GrantLinkDelegationAsync(Guid id, RemoteLinkDelegationRequest request, CancellationToken token = default) =>
        Post(DocumentPath(id) + "/link-delegations", request,
            WorksProtocolJson.Default.RemoteLinkDelegationRequest, WorksProtocolJson.Default.RemoteLinkDelegation, token);

    public Task RevokeLinkDelegationAsync(Guid id, Guid delegationId, CancellationToken token = default) =>
        _transport.DeleteAsync($"{DocumentPath(id)}/link-delegations/{delegationId:D}", token);
}

public sealed partial class WorksFileSpaceClient
{
    public Task<RemoteLinkDelegationList> ListFolderLinkDelegationsAsync(Guid id, CancellationToken token = default) =>
        _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Get, FolderDelegationPath(id)), WorksProtocolJson.Default.RemoteLinkDelegationList, token);

    public Task<RemoteLinkDelegation> GrantFolderLinkDelegationAsync(Guid id, RemoteLinkDelegationRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Post, FolderDelegationPath(id))
        {
            Content = JsonContent.Create(request, WorksProtocolJson.Default.RemoteLinkDelegationRequest)
        }, WorksProtocolJson.Default.RemoteLinkDelegation, token);
    }

    public Task RevokeFolderLinkDelegationAsync(Guid id, Guid delegationId, CancellationToken token = default) =>
        _transport.DeleteAsync($"{FolderDelegationPath(id)}/{delegationId:D}", token);

    private static string FolderDelegationPath(Guid id) => $"{Route}/folders/{id:D}/link-delegations";
}
