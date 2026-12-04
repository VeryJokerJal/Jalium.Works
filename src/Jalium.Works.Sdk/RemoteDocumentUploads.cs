namespace Jalium.Works.Sdk;

public sealed record RemoteDocumentUploadSource(string Name, long Bytes, string Sha256, RemoteSourceFileProperties? SourceFile = null);

public sealed record RemoteUploadAccount(Guid TenantId, Guid SubjectId);

public sealed record RemoteBeginDocumentUpload(Guid Key, RemoteDocumentUploadSource Source, RemoteUploadAccount? Account = null);

public sealed record RemoteCancelDocumentUpload(Guid Key, RemoteUploadAccount? Account = null);

public sealed record RemoteDocumentUpload(Guid Id, long ConfirmedBytes, long TotalBytes, int ChunkBytes, DateTimeOffset? ExpiresAt,
    RemoteDocument? Document = null);

public readonly record struct WorksUploadProgress(long ConfirmedBytes, long TotalBytes);

public sealed record WorksFileUploadResult(RemoteDocument Document, long ReusedBytes);
