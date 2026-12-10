using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Jalium.Works.Sdk;

[JsonConverter(typeof(JsonStringEnumConverter<RemoteInboxEventKind>))]
public enum RemoteInboxEventKind { DocumentShared = 1, ReviewMention, ReviewTaskAssigned, ApprovalRequested, ApprovalDecided, SyncConflict }

public enum RemoteSyncConflictKind { OfflineCopy = 1, SharedMerge }

/// <summary>The base revision and the newer server revision compared during a conflicting synchronization.</summary>
public sealed record RemoteSyncConflict(RemoteSyncConflictKind Kind, long BaseRevision, long ComparedRevision);

/// <summary>An event references an accessible document revision. It carries no share secret or comment text.</summary>
public sealed record RemoteInboxItem(Guid Id, RemoteInboxEventKind Kind, Guid DocumentId, string DocumentName,
    long Revision, string Sender, DateTimeOffset CreatedAt, bool IsRead)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ReviewTaskId => Kind == RemoteInboxEventKind.ReviewTaskAssigned ? Id : null;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ApprovalId { get; init; }

    /// <summary>For an offline branch the item opens the preserved copy. For a shared merge it references the competing revision.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteSyncConflict? Conflict { get; init; }
}

[method: JsonConstructor]
public sealed record RemoteInboxPreferences(bool DocumentShares = true, bool ReviewMentions = true,
    DateTimeOffset? QuietUntil = null, bool ReviewTasks = true, bool Approvals = true, bool SyncConflicts = true)
{
    public RemoteInboxPreferences(bool documentShares, bool reviewMentions, DateTimeOffset? quietUntil)
        : this(documentShares, reviewMentions, quietUntil, ReviewTasks: true) { }

    public RemoteInboxPreferences(bool documentShares, bool reviewMentions, DateTimeOffset? quietUntil, bool reviewTasks)
        : this(documentShares, reviewMentions, quietUntil, reviewTasks, Approvals: true) { }

    public RemoteInboxPreferences(bool documentShares, bool reviewMentions, DateTimeOffset? quietUntil, bool reviewTasks, bool approvals)
        : this(documentShares, reviewMentions, quietUntil, reviewTasks, approvals, SyncConflicts: true) { }

    public void Deconstruct(out bool documentShares, out bool reviewMentions, out DateTimeOffset? quietUntil) =>
        (documentShares, reviewMentions, quietUntil) = (DocumentShares, ReviewMentions, QuietUntil);

    public void Deconstruct(out bool documentShares, out bool reviewMentions, out DateTimeOffset? quietUntil, out bool reviewTasks) =>
        (documentShares, reviewMentions, quietUntil, reviewTasks) = (DocumentShares, ReviewMentions, QuietUntil, ReviewTasks);

    public void Deconstruct(out bool documentShares, out bool reviewMentions, out DateTimeOffset? quietUntil, out bool reviewTasks, out bool approvals) =>
        (documentShares, reviewMentions, quietUntil, reviewTasks, approvals) = (DocumentShares, ReviewMentions, QuietUntil, ReviewTasks, Approvals);
}

/// <summary>The currently delivered notifications and the account's delivery preferences.</summary>
public sealed record RemoteInboxSnapshot(long PreferencesVersion, RemoteInboxPreferences Preferences, int UnreadCount,
    ImmutableArray<RemoteInboxItem> Items);

public sealed record RemoteInboxPreferenceChange(long BaseVersion, RemoteInboxPreferences Preferences);

/// <summary>Marks the supplied notifications or all currently delivered notifications as read.</summary>
public sealed record RemoteInboxReadRequest(bool All = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<Guid> Ids = default);

/// <summary>Accesses the notification inbox of the authenticated service account.</summary>
public sealed class WorksInboxClient
{
    private const string Route = "v1/inbox";
    private readonly WorksServiceTransport _transport;

    public WorksInboxClient(HttpClient client, WorksServiceCredentials? credentials = null) =>
        _transport = new(client, "inbox", credentials);

    public Task<RemoteInboxSnapshot> GetAsync(CancellationToken cancellationToken = default) =>
        _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Get, Route), WorksProtocolJson.Default.RemoteInboxSnapshot, cancellationToken);

    public Task<RemoteInboxSnapshot> SetPreferencesAsync(RemoteInboxPreferenceChange change, CancellationToken cancellationToken = default) =>
        WriteAsync(HttpMethod.Put, "/preferences", change, WorksProtocolJson.Default.RemoteInboxPreferenceChange, cancellationToken);

    public Task<RemoteInboxSnapshot> MarkReadAsync(RemoteInboxReadRequest request, CancellationToken cancellationToken = default) =>
        WriteAsync(HttpMethod.Post, "/read", request, WorksProtocolJson.Default.RemoteInboxReadRequest, cancellationToken);

    private Task<RemoteInboxSnapshot> WriteAsync<T>(HttpMethod method, string path, T value, JsonTypeInfo<T> type,
        CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        var request = new HttpRequestMessage(method, Route + path) { Content = JsonContent.Create(value, type) };
        return _transport.ReadAsync(request, WorksProtocolJson.Default.RemoteInboxSnapshot, cancellationToken);
    }
}
