using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Jalium.Works.Sdk;

/// <summary>Opens a revocable folder link using an HTTP client owned by the caller.</summary>
public sealed class WorksSharedFolderClient
{
    internal const string Root = "v1/shared-folder";
    private const string Prefix = "folder.";
    private readonly Uri _service;
    private readonly WorksServiceTransport _unlock;
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly WorksServiceTransport _transport;

    public WorksSharedFolderClient(HttpClient client, WorksServiceCredentials? credentials = null)
    {
        _unlock = new(client, "shared-folder", credentials);
        _transport = new(client, "shared-folder");
        _service = client.BaseAddress!;
    }

    public static Uri GetLinkAddress(Uri serviceAddress, RemoteCreatedLink created) =>
        WorksSharedDocumentClient.CreateAddress(serviceAddress, created, Prefix);

    public static bool TryGetServiceAddress(Uri? link, [NotNullWhen(true)] out Uri? serviceAddress) =>
        WorksSharedDocumentClient.TryGetSharedAddress(link, Prefix, out serviceAddress);

    public async Task<WorksSharedFolderSession> OpenAsync(Uri link, string? password = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (!TryGetServiceAddress(link, out var service) || service != _service)
            throw new ArgumentException("共享链接需要使用与其服务地址一致的连接。", nameof(link));
        var request = new HttpRequestMessage(HttpMethod.Post, Root + "/open")
        {
            Content = JsonContent.Create(new RemoteLinkUnlock(link.Fragment[(1 + Prefix.Length)..], password) { SessionId = _sessionId },
                WorksProtocolJson.Default.RemoteLinkUnlock)
        };
        var grant = await _unlock.ReadAsync(request, WorksProtocolJson.Default.RemoteFolderLinkGrant, token).ConfigureAwait(false);
        return new(_transport, grant);
    }
}

/// <summary>Lists a folder and opens files scoped to its current link authorization.</summary>
public sealed class WorksSharedFolderSession
{
    private readonly WorksServiceTransport _transport;
    private readonly string _ticket;

    internal WorksSharedFolderSession(WorksServiceTransport transport, RemoteFolderLinkGrant grant)
    {
        _transport = transport;
        _ticket = grant.Ticket;
        Folder = grant.Folder;
        ExpiresAt = grant.ExpiresAt;
    }

    public RemoteSharedFolder Folder { get; }
    public DateTimeOffset ExpiresAt { get; }

    public Task<RemoteSharedFolderSnapshot> GetAsync(CancellationToken token = default) =>
        _transport.ReadAsync(Request(HttpMethod.Get, ""), WorksProtocolJson.Default.RemoteSharedFolderSnapshot, token);

    public async Task<WorksSharedDocumentSession> OpenFileAsync(Guid documentId, CancellationToken token = default)
    {
        if (documentId == Guid.Empty) throw new ArgumentException("请选择共享文件夹中的文件。", nameof(documentId));
        var request = Request(HttpMethod.Post, "/files/" + documentId.ToString("D"));
        var grant = await _transport.ReadAsync(request, WorksProtocolJson.Default.RemoteLinkGrant, token).ConfigureAwait(false);
        return new(_transport, grant);
    }

    private HttpRequestMessage Request(HttpMethod method, string suffix)
    {
        var request = new HttpRequestMessage(method, WorksSharedFolderClient.Root + suffix);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _ticket);
        return request;
    }
}
