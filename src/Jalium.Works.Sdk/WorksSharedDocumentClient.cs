using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;

namespace Jalium.Works.Sdk;

/// <summary>Opens a revocable document link on its originating service. The caller owns the HttpClient.</summary>
public sealed class WorksSharedDocumentClient
{
    internal const string Root = "v1/shared";
    internal const string Entry = "share/";
    private readonly Uri _service;
    private readonly WorksServiceTransport _unlock;
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly WorksServiceTransport _transport;

    public WorksSharedDocumentClient(HttpClient client, WorksServiceCredentials? credentials = null)
    {
        _unlock = new(client, "shared-document", credentials);
        _transport = new(client, "shared-document");
        _service = client.BaseAddress!;
    }

    /// <summary>Constructs the recipient URL with its secret in the fragment.</summary>
    public static Uri GetLinkAddress(Uri serviceAddress, RemoteCreatedLink created) => CreateAddress(serviceAddress, created, "");

    internal static Uri CreateAddress(Uri serviceAddress, RemoteCreatedLink created, string prefix)
    {
        ArgumentNullException.ThrowIfNull(created);
        if (!WorksServiceCredentials.IsServiceAddress(serviceAddress) || !serviceAddress.AbsolutePath.EndsWith('/') || !IsKey(created.Key))
            throw new ArgumentException("共享链接地址或密钥无效。");
        return new UriBuilder(new Uri(serviceAddress, Entry)) { Fragment = prefix + created.Key }.Uri;
    }

    public static bool TryGetServiceAddress(Uri? link, [NotNullWhen(true)] out Uri? serviceAddress) =>
        TryGetSharedAddress(link, "", out serviceAddress);

    internal static bool TryGetSharedAddress(Uri? link, string prefix, [NotNullWhen(true)] out Uri? serviceAddress)
    {
        serviceAddress = null;
        if (link is not { IsAbsoluteUri: true } || link.UserInfo.Length != 0 || link.Query.Length != 0 ||
            !link.AbsolutePath.EndsWith("/" + Entry, StringComparison.Ordinal) ||
            !link.Fragment.StartsWith("#" + prefix, StringComparison.Ordinal) ||
            !IsKey(link.Fragment[(1 + prefix.Length)..])) return false;
        var address = new UriBuilder(link) { Path = link.AbsolutePath[..^Entry.Length], Fragment = "" }.Uri;
        if (!WorksServiceCredentials.IsServiceAddress(address)) return false;
        serviceAddress = address;
        return true;
    }

    public async Task<WorksSharedDocumentSession> OpenAsync(Uri link, string? password = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (!TryGetServiceAddress(link, out var service) || service != _service)
            throw new ArgumentException("共享链接需要使用与其服务地址一致的连接。", nameof(link));
        var request = new HttpRequestMessage(HttpMethod.Post, Root + "/open")
        {
            Content = JsonContent.Create(new RemoteLinkUnlock(link.Fragment[1..], password) { SessionId = _sessionId },
                WorksProtocolJson.Default.RemoteLinkUnlock)
        };
        var grant = await _unlock.ReadAsync(request, WorksProtocolJson.Default.RemoteLinkGrant, token).ConfigureAwait(false);
        return new(_transport, grant);
    }

    private static bool IsKey(string? key) => key is { Length: 107 } &&
        key.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');
}

/// <summary>A short-lived grant bound to one link. The server checks the link on each operation.</summary>
public sealed partial class WorksSharedDocumentSession
{
    private const string Root = WorksSharedDocumentClient.Root;
    private readonly WorksServiceTransport _transport;
    private readonly string _ticket;

    internal WorksSharedDocumentSession(WorksServiceTransport transport, RemoteLinkGrant grant)
    {
        _transport = transport;
        _ticket = grant.Ticket;
        Document = grant.Document;
        ExpiresAt = grant.ExpiresAt;
        DraftScope = grant.DraftScope;
    }

    public RemoteSharedDocument Document { get; }
    public DateTimeOffset ExpiresAt { get; }
    internal Uri ServiceAddress => _transport.ServiceAddress;
    internal Guid? DraftScope { get; }

    public Task<RemoteSharedDocument> GetAsync(CancellationToken token = default) =>
        Read(Request(HttpMethod.Get, ""), WorksProtocolJson.Default.RemoteSharedDocument, token);

    /// <summary>Releases this document's capacity slot. Services without a configured capacity policy need no release.</summary>
    public Task ReleaseCapacityAsync(CancellationToken token = default) =>
        Document.Capacity is null ? Task.CompletedTask : _transport.DeleteAsync(Request(HttpMethod.Delete, "/admission"), token);

    public Task<RemoteSharedPreview> PreparePreviewAsync(CancellationToken token = default) =>
        Read(Request(HttpMethod.Post, "/preview"), WorksProtocolJson.Default.RemoteSharedPreview, token);

    public Task DownloadPreviewAsync(long revision, Stream output, CancellationToken token = default) =>
        _transport.DownloadAsync(Request(HttpMethod.Get, FormattableString.Invariant($"/preview/{revision}")), output, token);

    public Task DownloadAsync(Stream output, CancellationToken token = default) =>
        _transport.DownloadAsync(Request(HttpMethod.Get, "/artifact"), output, token);

    /// <summary>Downloads the current authorized artifact with resumable staging and checksum verification.</summary>
    public async Task<WorksFileDownloadResult> DownloadFileAsync(string destination, long? expectedRevision = null, bool overwrite = false,
        IProgress<WorksDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var shared = await GetAsync(cancellationToken).ConfigureAwait(false);
        if (!shared.CanDownload)
            throw WorksSdk.Error("SHARE_PERMISSION_DENIED", "shared-download", "此链接未授予文件下载权限。", "请联系文件分享者。");
        var version = shared.Version;
        if (expectedRevision.HasValue && expectedRevision != version.Revision)
            throw WorksSdk.Error("REVISION_CONFLICT", "shared-download", "共享文件已有更新。", "重新获取当前文件后继续下载。", retryable: true);
        long reused = await WorksArtifactDownload.SaveAsync(_transport,
            () => Request(HttpMethod.Get, FormattableString.Invariant($"/artifact?revision={version.Revision}")),
            shared.DocumentId, version, destination, overwrite, restoreReadOnly: true, progress, cancellationToken).ConfigureAwait(false);
        return new(version, reused);
    }

    public Task DownloadEditingSnapshotAsync(long revision, Stream output, CancellationToken token = default)
    {
        var request = Request(HttpMethod.Get, FormattableString.Invariant($"/editing/{revision}"));
        if (Document.SupportsWorkbookReconciliation)
            request.Headers.Add("X-Works-Workbook-Coordinates", "1");
        return _transport.DownloadAsync(request, output, token, Jalium.Works.Engine.DocumentStore.MaximumFileBytes);
    }

    public Task<RemoteDocumentVersion> ApplyCommandsAsync(RemoteApplyRequest value, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        var request = Request(HttpMethod.Post, "/commands");
        request.Content = JsonContent.Create(value, WorksProtocolJson.Default.RemoteApplyRequest);
        return Read(request, WorksProtocolJson.Default.RemoteDocumentVersion, token);
    }

    public Task<RemoteDocumentVersion> SubmitEditingSnapshotAsync(Stream input, long baseRevision, Guid idempotencyKey,
        CancellationToken token = default) => SubmitSnapshotAsync("/editing", input, baseRevision, idempotencyKey, token);

    /// <summary>Rebases eligible body text changes from an older revision onto the current Word document.</summary>
    public Task<RemoteDocumentVersion> MergeWordEditingSnapshotAsync(Stream input, long baseRevision, Guid idempotencyKey,
        CancellationToken token = default) => SubmitSnapshotAsync("/editing/merge", input, baseRevision, idempotencyKey, token);

    /// <summary>Rebases a workbook's cell writes over the accepted worksheet coordinate history.</summary>
    public Task<RemoteDocumentVersion> MergeWorkbookEditingSnapshotAsync(Stream input, long baseRevision, Guid idempotencyKey,
        CancellationToken token = default) => SubmitSnapshotAsync("/editing/merge-workbook", input, baseRevision, idempotencyKey, token);

    /// <summary>Reconciles edits to stable presentation objects from an older revision.</summary>
    public Task<RemoteDocumentVersion> MergePresentationEditingSnapshotAsync(Stream input, long baseRevision, Guid idempotencyKey,
        CancellationToken token = default) => SubmitSnapshotAsync("/editing/merge-presentation", input, baseRevision, idempotencyKey, token);

    /// <summary>Reads exactly the merged revision, or its predecessor, using the submitting share and operation ID.</summary>
    public Task DownloadWordMergeSnapshotAsync(Guid idempotencyKey, Stream output, bool before = false,
        CancellationToken token = default) => DownloadMergeSnapshotAsync("/editing/merge", idempotencyKey, output, before, token);

    /// <summary>Reads a workbook merge result or its predecessor using the submitting share and operation ID.</summary>
    public Task DownloadWorkbookMergeSnapshotAsync(Guid idempotencyKey, Stream output, bool before = false,
        CancellationToken token = default) => DownloadMergeSnapshotAsync("/editing/merge-workbook", idempotencyKey, output, before, token);

    /// <summary>Reads the presentation merge result or its predecessor under the original edit grant.</summary>
    public Task DownloadPresentationMergeSnapshotAsync(Guid idempotencyKey, Stream output, bool before = false,
        CancellationToken token = default) => DownloadMergeSnapshotAsync("/editing/merge-presentation", idempotencyKey, output, before, token);

    private Task DownloadMergeSnapshotAsync(string path, Guid idempotencyKey, Stream output, bool before, CancellationToken token)
    {
        if (idempotencyKey == Guid.Empty) throw new ArgumentException("需要合并的幂等键。", nameof(idempotencyKey));
        return _transport.DownloadAsync(Request(HttpMethod.Get, $"{path}/{idempotencyKey:D}" + (before ? "?before=true" : "")),
            output, token, Jalium.Works.Engine.DocumentStore.MaximumFileBytes);
    }

    private Task<RemoteDocumentVersion> SubmitSnapshotAsync(string path, Stream input, long baseRevision, Guid idempotencyKey,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead || baseRevision < 0 || idempotencyKey == Guid.Empty)
            throw new ArgumentException("提交共享修订需要可读的 JWORK、有效基线和幂等键。");
        var request = Request(HttpMethod.Put, path);
        request.Headers.Add("X-Works-Base-Revision", baseRevision.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("Idempotency-Key", idempotencyKey.ToString("D"));
        request.Content = new BorrowedInputContent(input);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return Read(request, WorksProtocolJson.Default.RemoteDocumentVersion, token);
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, Root + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _ticket);
        return request;
    }

    private Task<T> Read<T>(HttpRequestMessage request, JsonTypeInfo<T> type, CancellationToken token) where T : class =>
        _transport.ReadAsync(request, type, token);
}
