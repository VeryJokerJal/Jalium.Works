using System.Net.Http.Json;

namespace Jalium.Works.Sdk;

public sealed partial class WorksFileSpaceClient
{
    /// <summary>Creates a link to a managed folder and its eligible descendant files.</summary>
    public Task<RemoteCreatedLink> CreateFolderLinkAsync(Guid folderId, RemoteLinkOptions options, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Post, LinkRoute(folderId))
        {
            Content = JsonContent.Create(options, WorksProtocolJson.Default.RemoteLinkOptions)
        }, WorksProtocolJson.Default.RemoteCreatedLink, token);
    }

    public Task<RemoteFolderLinks> ListFolderLinksAsync(Guid folderId, CancellationToken token = default) =>
        _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Get, LinkRoute(folderId)), WorksProtocolJson.Default.RemoteFolderLinks, token);

    public Task RevokeFolderLinkAsync(Guid folderId, Guid linkId, CancellationToken token = default) =>
        _transport.DeleteAsync(LinkRoute(folderId) + "/" + linkId.ToString("D"), token);

    private static string LinkRoute(Guid folderId) => Route + "/folders/" + folderId.ToString("D") + "/links";
}
