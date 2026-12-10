using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Sdk;

public enum RemoteApprovalAction { Approve = 1, Return, Withdraw }
public enum RemoteApprovalStatus { Pending, Approved, Returned, Withdrawn, Superseded }

/// <summary>Requests approval of one archived revision by the given reviewers in order.</summary>
public sealed record RemoteApprovalSubmission([property: JsonRequired] long BaseRevision, Guid IdempotencyKey,
    ImmutableArray<Guid> Approvers, string Title)
{
    public const int MaximumApprovers = 8;
    public const int MaximumTitleLength = 160;
}

/// <summary>Records a workflow action against the version obtained from the approval board.</summary>
public sealed record RemoteApprovalDecision([property: JsonRequired] long BaseVersion, Guid IdempotencyKey,
    [property: JsonRequired] RemoteApprovalAction Action, string? Note = null)
{
    public const int MaximumNoteLength = 1024;
}

/// <summary>One reviewer and their recorded decision, in workflow order.</summary>
public sealed record RemoteApprovalStage(string Reviewer, bool IsMine, RemoteApprovalAction? Decision, string? Note,
    DateTimeOffset? DecidedAt);

/// <summary>The result and its exact source revision and content hash.</summary>
public sealed record RemoteApproval(Guid Id, long Revision, string Sha256, string Title, string SubmittedBy, DateTimeOffset CreatedAt,
    long Version, RemoteApprovalStatus Status, bool IsCurrent, ImmutableArray<RemoteApprovalStage> Stages, bool CanDecide,
    bool CanWithdraw, string? OutcomeNote = null)
{
    public string? ClosedBy { get; init; }
    public DateTimeOffset? ClosedAt { get; init; }
}

public sealed record RemoteApprovalBoard(RemoteDocumentVersion Current, ImmutableArray<RemoteApproval> Approvals,
    ImmutableArray<RemoteReviewRecipient> EligibleReviewers, bool CanSubmit);

/// <summary>Lists, submits and acts on approvals using a registered account with direct access to a document.</summary>
public sealed class WorksApprovalClient
{
    private readonly WorksServiceTransport _transport;

    public WorksApprovalClient(HttpClient client, WorksServiceCredentials? credentials = null) =>
        _transport = new(client, "approvals", credentials);

    public Task<RemoteApprovalBoard> GetAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Get, Route(documentId)), WorksProtocolJson.Default.RemoteApprovalBoard,
            cancellationToken);

    public Task<RemoteApproval> SubmitAsync(Guid documentId, RemoteApprovalSubmission submission, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(submission);
        var request = new HttpRequestMessage(HttpMethod.Post, Route(documentId))
        { Content = JsonContent.Create(submission, WorksProtocolJson.Default.RemoteApprovalSubmission) };
        return _transport.ReadAsync(request, WorksProtocolJson.Default.RemoteApproval, cancellationToken);
    }

    public Task<RemoteApproval> DecideAsync(Guid documentId, Guid approvalId, RemoteApprovalDecision decision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var request = new HttpRequestMessage(HttpMethod.Post, $"{Route(documentId)}/{approvalId:D}/decision")
        { Content = JsonContent.Create(decision, WorksProtocolJson.Default.RemoteApprovalDecision) };
        return _transport.ReadAsync(request, WorksProtocolJson.Default.RemoteApproval, cancellationToken);
    }

    private static string Route(Guid documentId) => $"v1/documents/{documentId:D}/approvals";
}
