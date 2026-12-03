using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public enum RemoteLinkAudience { Person, Organization, Anyone }
public enum RemoteLinkAccess { View, Comment, Edit }

/// <summary>Policy assigned to one document link. The lifetime is evaluated by the service.</summary>
public sealed record RemoteLinkOptions(RemoteLinkAudience Audience, RemoteLinkAccess Access, DateTimeOffset ExpiresAt,
    bool CanDownload = false, Guid? SubjectId = null, string? Password = null)
{
    public override string ToString() => $"{Audience} · {Access} · {ExpiresAt:O}";
}

public sealed record RemoteAccessLink(Guid Id, RemoteLinkAudience Audience, RemoteLinkAccess Access,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, bool CanDownload, Guid? SubjectId, bool HasPassword);

/// <summary>The service returns the link secret once. The owner may retain the resulting URL.</summary>
public sealed record RemoteCreatedLink(RemoteAccessLink Link, string Key)
{
    public override string ToString() => Link.ToString();
}

public sealed record RemoteDocumentLinks(ImmutableArray<RemoteAccessLink> Links);

public sealed record RemoteSharedDocument(Guid DocumentId, string Name, DocumentKind Kind, RemoteLinkAccess Access,
    bool CanDownload, RemoteDocumentVersion Version);

public sealed record RemoteSharedPreview(long Revision, WorksJobState State, WorksDiagnostic? Error = null);

internal sealed record RemoteLinkUnlock(string Key, string? Password = null)
{
    public override string ToString() => nameof(RemoteLinkUnlock);
}

internal sealed record RemoteLinkGrant(RemoteSharedDocument Document, DateTimeOffset ExpiresAt, string Ticket)
{
    public override string ToString() => $"{nameof(RemoteLinkGrant)} · {ExpiresAt:O}";
}
