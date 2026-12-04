using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

[JsonConverter(typeof(JsonStringEnumConverter<RemoteDocumentRole>))]
public enum RemoteDocumentRole { Reader = 1, Editor, Owner }

public sealed record RemoteSourceFileProperties(DateTimeOffset LastModifiedAt, bool IsReadOnly);

public sealed record RemoteDocumentVersion(long Revision, string Name, Guid ModelId, DateTimeOffset CreatedAt, Guid CreatedBy,
    string Sha256, long Bytes, [property: JsonConverter(typeof(JsonStringEnumConverter<DocumentFormat>))] DocumentFormat Format,
    long? RestoredFrom = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<Guid> Targets = default)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RebasedFromRevision { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteSourceFileProperties? SourceFile { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ConflictOf { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ConflictBaseRevision { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RestoredOverRevision { get; init; }
}

public sealed record RemoteDocument(Guid Id, string Name,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DocumentKind>))] DocumentKind Kind, RemoteDocumentRole Role,
    RemoteDocumentVersion CurrentVersion, ImmutableArray<CompatibilityNotice> Compatibility);

public sealed record RemoteApplyRequest(long BaseRevision, Guid IdempotencyKey, ImmutableArray<DocumentEdit> Edits, bool AllowLoss = false);
public sealed record RemoteRestoreRequest(long BaseRevision, long SourceRevision, Guid IdempotencyKey);
public sealed record RemoteShareRequest(Guid SubjectId, RemoteDocumentRole Role, DateTimeOffset? ExpiresAt = null);
public sealed record RemoteShare(Guid SubjectId, RemoteDocumentRole Role, DateTimeOffset? ExpiresAt);

public sealed record RemoteVersionPage(ImmutableArray<RemoteDocumentVersion> Versions, long NextRevision, bool HasMore);
public sealed record RemoteDocumentCapabilities(int ProtocolVersion, ImmutableArray<WorksCapability> Capabilities);
