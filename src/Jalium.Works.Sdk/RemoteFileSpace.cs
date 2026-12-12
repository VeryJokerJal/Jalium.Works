using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public sealed record RemoteFileTeam(Guid Id, string Name, bool CanManage, ImmutableArray<Guid> Members);
public sealed record RemoteFileFolder(Guid Id, Guid? TeamId, Guid? ParentId, string Name, bool CanManage);

public sealed record RemoteSpaceFile(Guid DocumentId, string Name, DocumentKind Kind, RemoteDocumentRole Role, long DocumentRevision,
    long Bytes, DateTimeOffset ModifiedAt, Guid? TeamId, Guid? FolderId, bool Favorite, DateTimeOffset? LastOpenedAt, DateTimeOffset? TrashedAt);

public sealed record RemoteFileSpaceSnapshot(long Revision, Guid SubjectId, ImmutableArray<RemoteFileTeam> Teams,
    ImmutableArray<RemoteFileFolder> Folders, ImmutableArray<RemoteSpaceFile> Files)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid TenantId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanAdministerService { get; init; }
    public ImmutableArray<RemoteDelegatedLinkTarget> ReceivedLinkDelegations { get; init; } = [];
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "operation")]
[JsonDerivedType(typeof(CreateFileTeam), "create-team")]
[JsonDerivedType(typeof(SetFileTeamMember), "set-team-member")]
[JsonDerivedType(typeof(CreateRemoteFileFolder), "create-folder")]
[JsonDerivedType(typeof(RenameRemoteFileFolder), "rename-folder")]
[JsonDerivedType(typeof(DeleteRemoteFileFolder), "delete-folder")]
[JsonDerivedType(typeof(MoveRemoteFile), "move-file")]
[JsonDerivedType(typeof(SetRemoteFileTrash), "set-trash")]
[JsonDerivedType(typeof(SetRemoteFileFavorite), "set-favorite")]
[JsonDerivedType(typeof(MarkRemoteFileOpened), "mark-opened")]
public abstract record RemoteFileSpaceChange;

public sealed record CreateFileTeam(string Name) : RemoteFileSpaceChange;
public sealed record SetFileTeamMember(Guid TeamId, Guid SubjectId, bool IsMember) : RemoteFileSpaceChange;
public sealed record CreateRemoteFileFolder(Guid? TeamId, Guid? ParentId, string Name) : RemoteFileSpaceChange;
public sealed record RenameRemoteFileFolder(Guid FolderId, string Name) : RemoteFileSpaceChange;
public sealed record DeleteRemoteFileFolder(Guid FolderId) : RemoteFileSpaceChange;
public sealed record MoveRemoteFile(Guid DocumentId, Guid? TeamId, Guid? FolderId, string? Name = null) : RemoteFileSpaceChange;
public sealed record SetRemoteFileTrash(Guid DocumentId, bool InTrash) : RemoteFileSpaceChange;
public sealed record SetRemoteFileFavorite(Guid DocumentId, bool IsFavorite) : RemoteFileSpaceChange;
public sealed record MarkRemoteFileOpened(Guid DocumentId) : RemoteFileSpaceChange;

public sealed record RemoteFileSpaceRequest(long BaseRevision, RemoteFileSpaceChange Change);
public sealed record RemoteFileSpaceResult(long Revision, Guid AffectedId, string? DisplayName = null);

/// <summary>Manages file-space metadata while document bytes and access remain in WorksDocumentClient.</summary>
public sealed partial class WorksFileSpaceClient
{
    private const string Route = "v1/files";
    private readonly WorksServiceTransport _transport;

    public WorksFileSpaceClient(HttpClient client) => _transport = new(client, "file-space");

    public WorksFileSpaceClient(HttpClient client, WorksServiceCredentials credentials) =>
        _transport = new(client, "file-space", credentials ?? throw new ArgumentNullException(nameof(credentials)));

    internal WorksServiceTransport OfflineTransport => _transport;

    public Task<RemoteFileSpaceSnapshot> GetAsync(CancellationToken cancellationToken = default) =>
        _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Get, Route), FileSpaceProtocolJson.Default.RemoteFileSpaceSnapshot, cancellationToken);

    public Task<RemoteFileSpaceResult> ApplyAsync(RemoteFileSpaceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Change);
        if (request.BaseRevision < 0) throw new ArgumentOutOfRangeException(nameof(request));
        return _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Post, Route + "/changes")
        {
            Content = JsonContent.Create(request, FileSpaceProtocolJson.Default.RemoteFileSpaceRequest)
        }, FileSpaceProtocolJson.Default.RemoteFileSpaceResult, cancellationToken);
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, AllowOutOfOrderMetadataProperties = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RemoteFileSpaceSnapshot))]
[JsonSerializable(typeof(RemoteFileSpaceRequest))]
[JsonSerializable(typeof(RemoteFileSpaceResult))]
internal sealed partial class FileSpaceProtocolJson : JsonSerializerContext;
