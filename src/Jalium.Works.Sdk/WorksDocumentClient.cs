using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;

namespace Jalium.Works.Sdk;

/// <summary>Client for versioned documents and ACLs in a Works v1 service. The caller owns the HttpClient.</summary>
public sealed partial class WorksDocumentClient
{
    private const string Root = "v1/documents";
    private readonly WorksServiceTransport _transport;

    public WorksDocumentClient(HttpClient client) => _transport = new(client, "documents");

    public WorksDocumentClient(HttpClient client, WorksServiceCredentials credentials) =>
        _transport = new(client, "documents", credentials ?? throw new ArgumentNullException(nameof(credentials)));

    public Task<RemoteDocument> ImportAsync(Stream input, string fileName, Guid idempotencyKey, CancellationToken token = default)
        => ImportAsync(input, fileName, idempotencyKey, sourceFile: null, token);

    /// <summary>Imports a file with the last modification time and read-only attribute of the original.</summary>
    public async Task<RemoteDocument> ImportFileAsync(string path, Guid idempotencyKey, CancellationToken cancellationToken = default)
    {
        var file = new FileInfo(path);
        await using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536, FileOptions.Asynchronous);
        return await ImportAsync(input, file.Name, idempotencyKey, new(file.LastWriteTimeUtc, file.IsReadOnly), cancellationToken).ConfigureAwait(false);
    }

    private Task<RemoteDocument> ImportAsync(Stream input, string fileName, Guid idempotencyKey,
        RemoteSourceFileProperties? sourceFile, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (!input.CanRead || idempotencyKey == Guid.Empty || fileName.Length > 160)
            throw new ArgumentException("文档导入参数无效。");
        var request = new HttpRequestMessage(HttpMethod.Post, Root) { Content = new BorrowedInputContent(input) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("Idempotency-Key", idempotencyKey.ToString("D"));
        request.Headers.Add("X-Works-Filename", Uri.EscapeDataString(Path.GetFileName(fileName)));
        if (sourceFile is not null)
        {
            request.Headers.Add("X-Works-File-Modified", FormattableString.Invariant($"{sourceFile.LastModifiedAt:O}"));
            request.Headers.Add("X-Works-File-ReadOnly", sourceFile.IsReadOnly ? "1" : "0");
        }
        return _transport.ReadAsync(request, WorksProtocolJson.Default.RemoteDocument, token);
    }

    public Task<RemoteDocument> GetAsync(Guid id, CancellationToken token = default)
        => Read(DocumentPath(id), WorksProtocolJson.Default.RemoteDocument, token);

    public Task<RemoteDocumentCapabilities> GetCapabilitiesAsync(Guid id, CancellationToken token = default)
        => Read(DocumentPath(id) + "/capabilities", WorksProtocolJson.Default.RemoteDocumentCapabilities, token);

    /// <summary>Search has its own recovery state. File reads, version history and edits never use this circuit.</summary>
    public WorksServiceCircuit SearchCircuit { get; } = new(retryLimit: null, initialDelay: TimeSpan.FromMilliseconds(500),
        maximumDelay: TimeSpan.FromSeconds(30));

    public async Task<RemoteDocumentSearchResult> SearchAsync(RemoteDocumentSearchQuery query, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        // This POST is a read-only query. Recreate the request once on the first transient failure.
        // Never replay a submission, upload or a response that has started writing to a caller's stream.
        Task<RemoteDocumentSearchResult> Query(CancellationToken ct) => Post(Root + "/search", query,
            WorksProtocolJson.Default.RemoteDocumentSearchQuery, WorksProtocolJson.Default.RemoteDocumentSearchResult, ct);
        try { return await SearchCircuit.ExecuteAsync(Query, token).ConfigureAwait(false); }
        catch (Exception error) when (!token.IsCancellationRequested && WorksServiceCircuit.IsTransient(error))
        {
            var state = SearchCircuit.Snapshot;
            if (state.ConsecutiveFailures != 1 || state.State != WorksCircuitState.CoolingDown) throw;
            await Task.Delay(state.RetryAfter + TimeSpan.FromMilliseconds(5), token).ConfigureAwait(false);
            return await SearchCircuit.ExecuteAsync(Query, token).ConfigureAwait(false);
        }
    }

    public Task<RemoteSearchNavigation> ResolveSearchHitAsync(RemoteDocumentSearchHit hit, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(hit);
        return Post(DocumentPath(hit.DocumentId) + "/search/resolve", new RemoteSearchNavigationRequest(hit.Revision, hit.Location),
            WorksProtocolJson.Default.RemoteSearchNavigationRequest, WorksProtocolJson.Default.RemoteSearchNavigation, token);
    }

    public Task<RemoteDocumentVersion> ApplyCommandsAsync(Guid id, RemoteApplyRequest request, CancellationToken token = default)
        => Post(DocumentPath(id) + "/commands", request,
            WorksProtocolJson.Default.RemoteApplyRequest, WorksProtocolJson.Default.RemoteDocumentVersion, token);

    public Task<RemoteVersionPage> ListVersionsAsync(Guid id, long after = -1, int limit = 50, CancellationToken token = default)
        => Read(FormattableString.Invariant($"{DocumentPath(id)}/versions?after={after}&limit={limit}"), WorksProtocolJson.Default.RemoteVersionPage, token);

    public Task<RemoteVersionPage> ReadChangesAsync(Guid id, long after, int limit = 50, CancellationToken token = default)
        => Read(FormattableString.Invariant($"{DocumentPath(id)}/changes?after={after}&limit={limit}"), WorksProtocolJson.Default.RemoteVersionPage, token);

    public Task DownloadAsync(Guid id, Stream output, long? revision = null, CancellationToken token = default)
        => _transport.DownloadAsync(revision is { } version ? FormattableString.Invariant($"{DocumentPath(id)}/versions/{version}/artifact")
            : DocumentPath(id) + "/artifact", output, token);

    public Task<RemoteDocumentVersion> RestoreAsync(Guid id, RemoteRestoreRequest request, CancellationToken token = default)
        => Post(DocumentPath(id) + "/versions/restore", request,
            WorksProtocolJson.Default.RemoteRestoreRequest, WorksProtocolJson.Default.RemoteDocumentVersion, token);

    public Task<RemoteShare> ShareAsync(Guid id, RemoteShareRequest request, CancellationToken token = default)
        => Post(DocumentPath(id) + "/shares", request, WorksProtocolJson.Default.RemoteShareRequest, WorksProtocolJson.Default.RemoteShare, token);

    public Task RevokeAsync(Guid id, Guid subjectId, CancellationToken token = default)
        => _transport.DeleteAsync($"{DocumentPath(id)}/shares/{subjectId:D}", token);

    public Task<RemoteCreatedLink> CreateLinkAsync(Guid id, RemoteLinkOptions options, CancellationToken token = default)
        => Post(DocumentPath(id) + "/links", options, WorksProtocolJson.Default.RemoteLinkOptions,
            WorksProtocolJson.Default.RemoteCreatedLink, token);

    public Task<RemoteDocumentLinks> ListLinksAsync(Guid id, CancellationToken token = default)
        => Read(DocumentPath(id) + "/links", WorksProtocolJson.Default.RemoteDocumentLinks, token);

    public Task RevokeLinkAsync(Guid id, Guid linkId, CancellationToken token = default)
        => _transport.DeleteAsync($"{DocumentPath(id)}/links/{linkId:D}", token);

    /// <summary>Read the latest audit events while the caller has owner access to the document.</summary>
    public Task<RemoteDocumentAuditPage> ListAuditAsync(Guid id, Guid? after = null, int limit = 50, CancellationToken token = default)
        => Read(FormattableString.Invariant($"{DocumentPath(id)}/audit?limit={limit}") +
            (after is { } cursor ? $"&after={cursor:D}" : ""), WorksProtocolJson.Default.RemoteDocumentAuditPage, token);

    /// <summary>Inspect a redacted service diagnostics snapshot for the authenticated caller.</summary>
    public Task<RemoteServiceDiagnostics> GetServiceDiagnosticsAsync(CancellationToken token = default)
        => Read("v1/diagnostics", WorksProtocolJson.Default.RemoteServiceDiagnostics, token);

    public Task DownloadServiceDiagnosticsAsync(Stream output, CancellationToken token = default)
        => _transport.DownloadAsync("v1/diagnostics?download=true", output, token);

    private static string DocumentPath(Guid id) => $"{Root}/{id:D}";

    private Task<T> Read<T>(string path, JsonTypeInfo<T> resultType, CancellationToken token) where T : class
        => _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Get, path), resultType, token);

    private Task<TResult> Post<TRequest, TResult>(string path, TRequest value,
        JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TResult> resultType, CancellationToken token)
        where TRequest : class where TResult : class
    {
        ArgumentNullException.ThrowIfNull(value);
        return _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(value, requestType) }, resultType, token);
    }
}
