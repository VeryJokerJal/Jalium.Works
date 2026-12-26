using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Sdk;

[JsonConverter(typeof(JsonStringEnumConverter<RemoteServiceOperation>))]
public enum RemoteServiceOperation
{
    ImportDocument = 1, ReadDocument, ReadHistory, DownloadDocument, EditDocument, RestoreDocument,
    GrantDocumentAccess, RevokeDocumentAccess, SearchDocuments, ResolveSearchHit, ReadDocumentAudit,
    SubmitJob, ReadJob, CancelJob, ReplayJob, DownloadJob, ExecuteConversion, ExportPortability,
    ReadFileSpace, ChangeFileSpace, CreateShareLink, RevokeShareLink, ListShareLinks, ReadSharedLink, PreviewSharedDocument,
    DownloadSharedDocument, EditSharedDocument, ReadSharedReview, PostSharedComment,
    GrantLinkDelegation, ListLinkDelegations, RevokeLinkDelegation, BeginDocumentUpload, AppendDocumentUpload, CancelDocumentUpload,
    NameDocumentVersion, CompareDocumentVersions, SetSharedReviewResolution, RepairSharedReviewAnchor,
    ReadInbox, UpdateInbox, ReadReviewRecipients, AssignReviewTask, ReadReviewTasks, UpdateReviewTask,
    ReadDocumentApprovals, SubmitDocumentApproval, DecideDocumentApproval, ReleaseSharedCapacity, RetryJob,
    ReadAdministration, ChangeTenantPolicy, SignIn, ReadDevices, RevokeDevice, RevokeOtherDevices, RefreshDevice,
    ReadDocumentExcerpts
}

[JsonConverter(typeof(JsonStringEnumConverter<RemoteAuditStage>))]
public enum RemoteAuditStage
{
    Accepted = 1, Responded, Disconnected, WorkerStarted, WorkerSucceeded, WorkerFailed, WorkerCancelled, WorkerDeferred,
    PortabilityPrepared
}

public sealed record RemoteDocumentAuditEvent(
    Guid Id, Guid TraceId, Guid ActorId, Guid DocumentId, long? Revision, RemoteServiceOperation Operation,
    RemoteAuditStage Stage, DateTimeOffset Time, int? HttpStatus, string? DiagnosticCode,
    Guid? RelatedSubjectId, RemoteDocumentRole? GrantedRole);

public sealed record RemoteDocumentAuditPage(ImmutableArray<RemoteDocumentAuditEvent> Events, Guid? NextCursor,
    string Integrity, int RetentionDays, int MaximumTenantEvents);

public sealed record RemoteServiceDiagnosticEvent(Guid TraceId, RemoteServiceOperation Operation, RemoteAuditStage Stage,
    DateTimeOffset Time, int? HttpStatus, string? DiagnosticCode, long? DurationMilliseconds);

public sealed record RemoteServiceDiagnostics(int SchemaVersion, string ServiceVersion, string RuntimeKind,
    string Platform, string Architecture, DateTimeOffset CreatedAt, string Integrity,
    int SuccessfulRequests, int RejectedRequests, int FailedRequests, int DisconnectedRequests,
    int SuccessfulConversions, int FailedConversions,
    ImmutableArray<RemoteServiceDiagnosticEvent> Events);
