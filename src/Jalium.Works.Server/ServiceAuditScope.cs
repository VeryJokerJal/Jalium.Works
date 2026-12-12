using System.Diagnostics;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed record ServiceAuditOperation(RemoteServiceOperation Value);

internal sealed class ServiceAuditScope(ServicePrincipal principal, RemoteServiceOperation operation, Guid? resource, long? revision)
{
    private static readonly object ItemKey = new();
    private readonly long _start = Stopwatch.GetTimestamp();
    private Guid? _resource = resource;
    private long? _revision = revision;
    private Guid? _relatedSubject;
    private RemoteDocumentRole? _grantedRole;
    private Guid TraceId { get; } = Guid.NewGuid();
    private Guid TenantId => principal.TenantId;
    internal string Trace => TraceId.ToString("N");

    internal static ServiceAuditScope? ForRequest(HttpContext context, ServicePrincipal principal)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<ServiceAuditOperation>() is not { } metadata)
            return null;
        Guid? resource = Guid.TryParse(context.Request.RouteValues["id"]?.ToString(), out var id) && id != Guid.Empty ? id : null;
        long? revision = long.TryParse(context.Request.RouteValues["revision"]?.ToString(), out long value) && value >= 0 ? value : null;
        return new(principal, metadata.Value, resource, revision);
    }

    internal async Task StartAsync(HttpContext context, ServiceAuditJournal journal)
    {
        context.Response.Headers["X-Works-Trace-Id"] = Trace;
        await journal.AppendAsync(principal.TenantId, Entry(RemoteAuditStage.Accepted, null, null, null), context.RequestAborted);
        context.Items[ItemKey] = this;
    }

    internal Task CompleteAsync(ServiceAuditJournal journal, int status, string? diagnostic, bool disconnected)
    {
        var stage = disconnected ? RemoteAuditStage.Disconnected : RemoteAuditStage.Responded;
        long duration = (long)Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        return journal.AppendAsync(principal.TenantId, Entry(stage, disconnected ? null : status, SafeCode(diagnostic), duration), CancellationToken.None);
    }

    internal static void SetResource(HttpContext context, Guid id, long? revision = null,
        Guid? relatedSubject = null, RemoteDocumentRole? grantedRole = null)
    {
        if (context.Items[ItemKey] is ServiceAuditScope scope)
        {
            scope._resource = id == Guid.Empty ? null : id;
            scope._revision = revision is >= 0 ? revision : null;
            scope._relatedSubject = relatedSubject == Guid.Empty ? null : relatedSubject;
            scope._grantedRole = grantedRole;
        }
    }

    internal static Guid? GetTraceId(HttpContext context) => (context.Items[ItemKey] as ServiceAuditScope)?.TraceId;

    internal static Task RecordPortabilityAsync(HttpContext context, ServiceAuditJournal journal,
        RemotePortabilityDocument document, CancellationToken token)
    {
        if (context.Items[ItemKey] is not ServiceAuditScope scope)
            throw new InvalidOperationException("缺少导出审计上下文。");
        string? outcome = document.Omissions.IsEmpty ? null : "PORTABILITY_PARTIAL";
        var entry = scope.Entry(RemoteAuditStage.PortabilityPrepared, null, outcome, null) with
        {
            ResourceId = document.DocumentId,
            Revision = document.CurrentRevision
        };
        return journal.AppendAsync(scope.TenantId, entry, token);
    }

    private AuditEntry Entry(RemoteAuditStage stage, int? status, string? diagnostic, long? duration)
        => new(0, Guid.NewGuid(), TraceId, principal.SubjectId, _resource, _revision, operation, stage, DateTimeOffset.UtcNow,
            status, diagnostic, duration, _relatedSubject, _grantedRole, "");

    internal static string? SafeCode(string? code) => code switch
    {
        null => null,
        "ADMIN_REQUIRED" or "POLICY_DENIED" or "POLICY_VERSION_EXPIRED" or "POLICY_UNAVAILABLE" or
            "APPROVAL_CLOSED" or "APPROVAL_CONFLICT" or "APPROVAL_EXISTS" or "APPROVAL_NOT_ALLOWED" or
            "APPROVAL_NOT_FOUND" or "APPROVAL_RECIPIENT_UNAVAILABLE" or
            "ARTIFACT_MISSING" or "ARTIFACT_NOT_READY" or "AUDIT_CURSOR_EXPIRED" or "AUDIT_INTEGRITY_FAILED" or
            "AUDIT_UNAVAILABLE" or "CELL_VALIDATION_FAILED" or "DOCUMENTS_BUSY" or "DOCUMENT_CORRUPT" or
            "DOCUMENT_NOT_FOUND" or "EXPORT_LOSS_BLOCKED" or "FEATURE_UNSUPPORTED" or "FIXED_ARRAY_EDIT_CONFLICT" or
            "FORMAT_UNSUPPORTED" or "IDEMPOTENCY_CONFLICT" or "INGRESS_BUSY" or "INTERNAL_ERROR" or "INVALID_ARGUMENT" or
            "JOB_NOT_FOUND" or "JOB_STORE_STORAGE_LIMIT" or "JOB_TENANT_INGRESS_BUSY" or "JOB_TENANT_QUEUE_LIMIT" or
            "JOB_TENANT_STORAGE_LIMIT" or "MERGED_CELL_CONFLICT" or "PERMISSION_DENIED" or "PIVOT_EDIT_CONFLICT" or
            "OFFLINE_BASE_CHANGED" or "OFFLINE_EDIT_UNAVAILABLE" or
            "QUEUE_FULL" or "REPLAY_INPUT_CHANGED" or "REPLAY_INPUT_MISSING" or "REPLAY_NOT_AVAILABLE" or
            "RENDER_ENVIRONMENT_MISMATCH" or "RESOURCE_LIMIT" or "REVISION_CONFLICT" or "SEARCH_LOCATION_NOT_FOUND" or
            "SHARE_AUTH_BUSY" or "SHARE_CAPACITY_FULL" or "SHARE_OPERATION_RATE" or "SHARE_PASSWORD_REQUIRED" or
            "SHARE_PERMISSION_DENIED" or "SHARE_SESSION_EXPIRED" or
            "SHARE_SESSION_REQUIRED" or "SHARE_UNAVAILABLE" or "SHARE_PREVIEW_UNSUPPORTED" or
            "SOURCE_NOT_FOUND" or "SPILL_DESTINATION_READ_ONLY" or "STORAGE_QUOTA" or "TASK_TIMEOUT" or "VERSION_NOT_FOUND" or "VERSION_LABEL_CONFLICT" or
            "UPLOAD_ACCOUNT_CHANGED" or "UPLOAD_BUSY" or "UPLOAD_CHUNK_CONFLICT" or "UPLOAD_CHUNK_INCOMPLETE" or
            "UPLOAD_CHUNK_INTEGRITY" or "UPLOAD_EXPIRED" or "UPLOAD_INCOMPLETE" or "UPLOAD_INTEGRITY" or "UPLOAD_NOT_FOUND" or
            "UPLOAD_OFFSET_MISMATCH" or "UPLOAD_QUOTA" or "UPLOAD_RESTARTED" or "UPLOAD_STATE_CORRUPT" or
            "WORKER_CPU_LIMIT" or "WORKER_FAILED" or "WORKER_INPUT_FAILED" or "WORKER_MEMORY_LIMIT" or
            "WORKER_OUTPUT_LIMIT" or "WORKER_REPORT_INVALID" or "WORKER_STOP_UNCONFIRMED" or "WORKSHEET_PROTECTED" => code,
        _ => "UNCLASSIFIED"
    };

}

internal static class ServiceAuditEndpoints
{
    internal static RouteHandlerBuilder WithAudit(this RouteHandlerBuilder route, RemoteServiceOperation operation)
        => route.WithMetadata(new ServiceAuditOperation(operation));
}
