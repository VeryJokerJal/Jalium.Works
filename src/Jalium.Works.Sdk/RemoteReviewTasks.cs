using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Sdk;

/// <summary>A thread selected from a particular page of shared review.</summary>
public sealed record RemoteReviewTaskAnchor(int Position, Guid TargetId, Guid ThreadId, string? Cell = null, int Offset = 0);

public sealed record RemoteReviewTaskAssignment(long BaseRevision, Guid IdempotencyKey, RemoteReviewTaskAnchor Anchor,
    Guid AssigneeId, string Title, DateOnly? Due = null)
{
    public const int MaximumTitleLength = 160;
}

/// <summary>A frozen original comment location and context, available with access to the document.</summary>
public sealed record RemoteReviewTaskSource(long Revision, RemoteReviewTaskAnchor Anchor, string Location, string Author, string Excerpt);

public sealed record RemoteReviewTask(Guid Id, Guid DocumentId, string DocumentName, string Title, DateOnly? Due,
    RemoteReviewTaskSource Source, string Creator, string Assignee, DateTimeOffset CreatedAt, long Version,
    DateTimeOffset? CompletedAt, bool IsAssignedToMe, bool IsCreatedByMe)
{
    public bool IsCompleted => CompletedAt.HasValue;
}

public enum RemoteReviewTaskScope { All, AssignedToMe, CreatedByMe }

public sealed record RemoteReviewTaskList(ImmutableArray<RemoteReviewTask> Tasks, int Total, int Offset)
{
    internal const int PageSize = 40;
    public int? PreviousOffset => Offset > 0 ? Math.Max(0, Offset - PageSize) : null;
    public int? NextOffset => Offset + Tasks.Length < Total ? Offset + Tasks.Length : null;
}

/// <summary>Changes task workflow state without modifying its source document revision.</summary>
public sealed record RemoteReviewTaskState(long BaseVersion, [property: JsonRequired] bool Completed);

/// <summary>Lists and updates the review tasks available to an authenticated account.</summary>
public sealed class WorksReviewTaskClient
{
    private const string Route = "v1/review-tasks";
    private readonly WorksServiceTransport _transport;

    public WorksReviewTaskClient(HttpClient client, WorksServiceCredentials? credentials = null) =>
        _transport = new(client, "review-tasks", credentials);

    public Task<RemoteReviewTaskList> GetAsync(RemoteReviewTaskScope scope = RemoteReviewTaskScope.All, bool? completed = null,
        int offset = 0, Guid? reveal = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        string path = FormattableString.Invariant($"{Route}?scope={(int)scope}&offset={offset}");
        if (completed.HasValue) path += completed.Value ? "&completed=true" : "&completed=false";
        if (reveal.HasValue) path += $"&reveal={reveal.Value:D}";
        return _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Get, path), WorksProtocolJson.Default.RemoteReviewTaskList, cancellationToken);
    }

    public Task<RemoteReviewTask> SetStateAsync(Guid documentId, Guid taskId, RemoteReviewTaskState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        var request = new HttpRequestMessage(HttpMethod.Post, $"{Route}/{documentId:D}/{taskId:D}/state")
        { Content = JsonContent.Create(state, WorksProtocolJson.Default.RemoteReviewTaskState) };
        return _transport.ReadAsync(request, WorksProtocolJson.Default.RemoteReviewTask, cancellationToken);
    }
}

public sealed partial class WorksSharedDocumentSession
{
    /// <summary>Assigns a task using the source thread and revision obtained from shared review.</summary>
    public Task<RemoteReviewTask> AssignReviewTaskAsync(RemoteReviewTaskAssignment assignment, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var request = Request(HttpMethod.Post, "/review/tasks");
        request.Content = JsonContent.Create(assignment, WorksProtocolJson.Default.RemoteReviewTaskAssignment);
        return Read(request, WorksProtocolJson.Default.RemoteReviewTask, cancellationToken);
    }
}
