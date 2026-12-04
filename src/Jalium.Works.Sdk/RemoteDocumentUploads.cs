namespace Jalium.Works.Sdk;

public sealed record RemoteDocumentUploadSource(string Name, long Bytes, string Sha256, RemoteSourceFileProperties? SourceFile = null);

public sealed record RemoteUploadAccount(Guid TenantId, Guid SubjectId);

public sealed record RemoteRevisionUploadTarget(Guid DocumentId, long BaseRevision, string BaseSha256);

public sealed record RemoteBeginDocumentUpload(Guid Key, RemoteDocumentUploadSource Source, RemoteUploadAccount? Account = null)
{
    public RemoteRevisionUploadTarget? RevisionTarget { get; init; }
}

public sealed record RemoteCancelDocumentUpload(Guid Key, RemoteUploadAccount? Account = null)
{
    public Guid? TargetDocumentId { get; init; }
}

public sealed record RemoteRevisionUploadReceipt(Guid DocumentId, RemoteDocumentVersion Version, bool IsConflictCopy);

public sealed record RemoteDocumentUpload(Guid Id, long ConfirmedBytes, long TotalBytes, int ChunkBytes, DateTimeOffset? ExpiresAt,
    RemoteDocument? Document = null)
{
    public RemoteRevisionUploadReceipt? PublishedRevision { get; init; }
    public RemoteRevisionUploadTarget? RevisionTarget { get; init; }
}

public readonly record struct WorksUploadProgress(long ConfirmedBytes, long TotalBytes);

public sealed record WorksFileUploadResult(RemoteDocument Document, long ReusedBytes);

public sealed record WorksRevisionUploadResult(RemoteRevisionUploadReceipt Receipt, long ReusedBytes);
