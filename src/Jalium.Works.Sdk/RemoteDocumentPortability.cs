using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RemotePortabilityRequest(ImmutableArray<Guid> DocumentIds, bool AllowLoss = false)
{
    public const int MaximumDocuments = 8;
}

[JsonConverter(typeof(JsonStringEnumConverter<RemotePortabilityPart>))]
public enum RemotePortabilityPart { Document, Original, Current, CurrentStandard, IntermediateHistory }

[JsonConverter(typeof(JsonStringEnumConverter<RemotePortabilityOmissionCode>))]
public enum RemotePortabilityOmissionCode { Unavailable, ArtifactMissing, IntegrityFailed, SizeBudget, LossBlocked, Unsupported, OutsideScope }

public sealed record RemotePortabilityOmission(RemotePortabilityPart Part, RemotePortabilityOmissionCode Code,
    ImmutableArray<string> CompatibilityCodes);

public sealed record RemotePortabilityFile(string Entry, long Revision,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DocumentFormat>))] DocumentFormat Format,
    long Bytes, string Sha256, ImmutableArray<string> CompatibilityCodes);

public sealed record RemotePortabilityDocument(Guid DocumentId, string? Name, DocumentKind? Kind,
    Guid? OwnerId, long? CurrentRevision, bool? IsTrashed,
    RemotePortabilityFile? Original, RemotePortabilityFile? Current, RemotePortabilityFile? CurrentStandard,
    ImmutableArray<RemoteShare> Permissions, ImmutableArray<RemotePortabilityOmission> Omissions);

public sealed record RemotePortabilityManifest(int Version, Guid TraceId, DateTimeOffset CreatedAt, string ResourcePolicy,
    ImmutableArray<RemotePortabilityDocument> Documents);
