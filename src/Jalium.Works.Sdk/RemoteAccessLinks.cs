using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public enum RemoteLinkAudience { Person, Organization, Anyone }
public enum RemoteLinkAccess { View, Comment, Edit }

/// <summary>Policy assigned to one file or folder link. The lifetime is evaluated by the service.</summary>
public sealed record RemoteLinkOptions(RemoteLinkAudience Audience, RemoteLinkAccess Access, DateTimeOffset ExpiresAt,
    bool CanDownload = false, Guid? SubjectId = null, string? Password = null)
{
    public override string ToString() => $"{Audience} · {Access} · {ExpiresAt:O}";
}

public sealed record RemoteAccessLink(Guid Id, RemoteLinkAudience Audience, RemoteLinkAccess Access,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, bool CanDownload, Guid? SubjectId, bool HasPassword)
{
    public Guid? DelegatedBy { get; init; }
}

/// <summary>The service returns the link secret once. The owner may retain the resulting URL.</summary>
public sealed record RemoteCreatedLink(RemoteAccessLink Link, string Key)
{
    public override string ToString() => Link.ToString();
}

public sealed record RemoteDocumentLinks(ImmutableArray<RemoteAccessLink> Links);

public sealed record RemoteFolderLinks(ImmutableArray<RemoteAccessLink> Links);

public sealed record RemoteSharedFolder(Guid FolderId, string Name, RemoteLinkAccess Access, bool CanDownload);
public sealed record RemoteSharedSubfolder(Guid Id, Guid ParentId, string Name);
public sealed record RemoteSharedFolderFile(Guid DocumentId, Guid FolderId, string Name, DocumentKind Kind, long Revision, long Bytes);
public sealed record RemoteSharedFolderSnapshot(long FileSpaceRevision, RemoteSharedFolder Folder,
    ImmutableArray<RemoteSharedSubfolder> Subfolders, ImmutableArray<RemoteSharedFolderFile> Files);

/// <summary>The original share rights and the inactivity allowance for a capacity-managed session.</summary>
public sealed record RemoteSharedCapacity(RemoteLinkAccess RequestedAccess, int IdleSeconds);

public sealed record RemoteSharedDocument(Guid DocumentId, string Name, DocumentKind Kind, RemoteLinkAccess Access,
    bool CanDownload, RemoteDocumentVersion Version)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsWordReconciliation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsWorkbookReconciliation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsPresentationReconciliation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteSharedCapacity? Capacity { get; init; }

    /// <summary>Whether the service admitted this session as a viewer because active sharing is at capacity.</summary>
    [JsonIgnore]
    public bool IsCapacityReadOnly => Access == RemoteLinkAccess.View && Capacity is { RequestedAccess: not RemoteLinkAccess.View };
}

public sealed record RemoteSharedPreview(long Revision, WorksJobState State, WorksDiagnostic? Error = null);

internal sealed record RemoteLinkUnlock(string Key, string? Password = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SessionId { get; init; }

    public override string ToString() => nameof(RemoteLinkUnlock);
}

internal sealed record RemoteLinkGrant(RemoteSharedDocument Document, DateTimeOffset ExpiresAt, string Ticket, Guid? DraftScope = null)
{
    public override string ToString() => $"{nameof(RemoteLinkGrant)} · {ExpiresAt:O}";
}

internal sealed record RemoteFolderLinkGrant(RemoteSharedFolder Folder, DateTimeOffset ExpiresAt, string Ticket)
{
    public override string ToString() => $"{nameof(RemoteFolderLinkGrant)} · {ExpiresAt:O}";
}
