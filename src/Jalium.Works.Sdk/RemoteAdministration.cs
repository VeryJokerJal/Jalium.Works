using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Sdk;

/// <summary>Admission policy for new conversion jobs and resumable uploads. Existing records and data are retained.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RemoteTenantPolicy(
    [property: JsonRequired] int ActiveJobs,
    [property: JsonRequired] int JobStorageMiB,
    [property: JsonRequired] int UploadStorageMiB,
    [property: JsonRequired] bool JobsEnabled,
    [property: JsonRequired] bool UploadsEnabled,
    [property: JsonRequired] ImmutableArray<Guid> SuspendedMembers)
{
    public bool Fits(RemoteTenantPolicy ceiling) =>
        ActiveJobs >= 1 && ActiveJobs <= ceiling.ActiveJobs &&
        JobStorageMiB >= 1 && JobStorageMiB <= ceiling.JobStorageMiB &&
        UploadStorageMiB >= 1 && UploadStorageMiB <= ceiling.UploadStorageMiB &&
        !SuspendedMembers.IsDefault && SuspendedMembers.Length <= 500 &&
        !SuspendedMembers.Contains(Guid.Empty) && SuspendedMembers.Distinct().Count() == SuspendedMembers.Length;

    internal bool Equivalent(RemoteTenantPolicy other) => !SuspendedMembers.IsDefault && !other.SuspendedMembers.IsDefault &&
        this == (other with { SuspendedMembers = SuspendedMembers }) &&
        SuspendedMembers.Order().SequenceEqual(other.SuspendedMembers.Order());
}

/// <summary>Supply either Policy or RestoreRevision. Bind the change to the organization and revision shown to the operator.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RemotePolicyChange(Guid TenantId, Guid RequestId, [property: JsonRequired] long BaseRevision,
    RemoteTenantPolicy? Policy = null, long? RestoreRevision = null);

public sealed record RemotePolicyRevision(long Revision, DateTimeOffset Time, Guid ActorId, Guid RequestId, Guid TraceId,
    long? RestoredFrom, RemoteTenantPolicy Policy);

public sealed record RemoteServiceMember(Guid Id, string? DisplayName, bool Administrator);

public sealed record RemoteServiceJob(Guid Id, Guid ActorId, string Format, WorksJobState State,
    DateTimeOffset UpdatedAt, int Attempt, string? ErrorCode, bool DeadLettered);

public sealed record RemoteServiceQueue(int Waiting, int Running, int Completed, int Failed, int Cancelled,
    long ReservedBytes, ImmutableArray<RemoteServiceJob> Recent);

public sealed record RemoteServiceActivity(DateTimeOffset Time, Guid ActorId, RemoteServiceOperation Operation,
    RemoteAuditStage Stage, int? Status, string? DiagnosticCode, Guid TraceId, long? Revision);

/// <summary>Tenant-local, redacted samples. History starts with the most recent policy. Quotas include reservations.</summary>
public sealed record RemoteAdministration(Guid TenantId, Guid SubjectId, DateTimeOffset SampledAt, string Version,
    bool WorkerAvailable, int WorkerSlots, int SharedEditors, int SharedViewers, int PendingUploads, long UploadReservedBytes,
    RemoteServiceQueue Queue, RemoteTenantPolicy Ceiling, RemoteTenantPolicy EffectivePolicy,
    ImmutableArray<RemotePolicyRevision> History, ImmutableArray<RemoteServiceMember> Members,
    ImmutableArray<RemoteServiceActivity> Activity)
{
    [JsonIgnore] public long Revision => History[0].Revision;

    public RemotePolicyChange PrepareChange(RemoteTenantPolicy policy, Guid requestId)
    {
        ArgumentNullException.ThrowIfNull(policy);
        Validate(policy, requestId);
        return new(TenantId, requestId, Revision, policy);
    }

    public RemotePolicyChange PrepareRestore(long revision, Guid requestId)
    {
        var source = History.FirstOrDefault(item => item.Revision == revision && revision < Revision)
            ?? throw new ArgumentOutOfRangeException(nameof(revision), "请选择保留的历史版本。");
        Validate(source.Policy, requestId);
        return new(TenantId, requestId, Revision, RestoreRevision: revision);
    }

    private void Validate(RemoteTenantPolicy policy, Guid requestId)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("需要独立的请求标识。", nameof(requestId));
        if (!policy.Fits(Ceiling)) throw new ArgumentException("配额须在 1 与部署上限之间，成员不能重复。");
        if (policy.SuspendedMembers.Any(id => !Members.Any(m => m.Id == id && !m.Administrator)))
            throw new ArgumentException("只能暂停本组织普通成员的提交权限。");
        if (EffectivePolicy.Equivalent(policy)) throw new ArgumentException("当前策略与所选内容一致。");
    }
}

public sealed partial class WorksDocumentClient
{
    public Task<RemoteAdministration> GetAdministrationAsync(CancellationToken token = default) =>
        Read("v1/administration", WorksProtocolJson.Default.RemoteAdministration, token);

    public Task<RemotePolicyRevision> ApplyPolicyAsync(RemotePolicyChange request, CancellationToken token = default) =>
        Post("v1/administration/policy", request, WorksProtocolJson.Default.RemotePolicyChange,
            WorksProtocolJson.Default.RemotePolicyRevision, token);
}
