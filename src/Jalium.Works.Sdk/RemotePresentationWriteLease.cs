using System.Net.Http.Json;

namespace Jalium.Works.Sdk;

public sealed record RemotePresentationWriteLeaseRequest(long BaseRevision, Guid IdempotencyKey);

/// <summary>A short lease for one presentation write. Only the holder and its operation key can commit during the lease.</summary>
public sealed record RemotePresentationWriteLease(Guid IdempotencyKey, long BaseRevision, DateTimeOffset ExpiresAt);

public sealed partial class WorksSharedDocumentSession
{
    /// <summary>Acquires or renews a lease before submitting with the matching idempotency key.</summary>
    public Task<RemotePresentationWriteLease> AcquirePresentationWriteLeaseAsync(long baseRevision, Guid idempotencyKey,
        CancellationToken token = default)
    {
        var request = Request(HttpMethod.Put, "/editing/presentation-lease");
        request.Content = JsonContent.Create(new RemotePresentationWriteLeaseRequest(baseRevision, idempotencyKey),
            WorksProtocolJson.Default.RemotePresentationWriteLeaseRequest);
        return Read(request, WorksProtocolJson.Default.RemotePresentationWriteLease, token);
    }

    public Task ReleasePresentationWriteLeaseAsync(Guid idempotencyKey, CancellationToken token = default) =>
        _transport.DeleteAsync(Request(HttpMethod.Delete, $"/editing/presentation-lease/{idempotencyKey:D}"), token);
}

public sealed partial class WorksDocumentClient
{
    /// <summary>Acquires or renews a lease under the caller's document edit permission.</summary>
    public Task<RemotePresentationWriteLease> AcquirePresentationWriteLeaseAsync(Guid documentId, long baseRevision,
        Guid idempotencyKey, CancellationToken token = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"v1/documents/{documentId:D}/presentation-lease");
        request.Content = JsonContent.Create(new RemotePresentationWriteLeaseRequest(baseRevision, idempotencyKey),
            WorksProtocolJson.Default.RemotePresentationWriteLeaseRequest);
        return _transport.ReadAsync(request, WorksProtocolJson.Default.RemotePresentationWriteLease, token);
    }

    public Task ReleasePresentationWriteLeaseAsync(Guid documentId, Guid idempotencyKey, CancellationToken token = default) =>
        _transport.DeleteAsync($"v1/documents/{documentId:D}/presentation-lease/{idempotencyKey:D}", token);
}
