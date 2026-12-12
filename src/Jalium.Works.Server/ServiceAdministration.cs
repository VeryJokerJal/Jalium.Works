using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TenantPolicyLedger(int Schema, Guid TenantId, ImmutableArray<RemotePolicyRevision> History)
{
    internal const int MaxHistory = 64;
    internal const int MaxBytes = 2 * 1024 * 1024;
    private static readonly RemoteTenantPolicy Maximum = new(64, 65536, 4096, true, true, []);

    internal bool Valid(Guid tenant)
    {
        if (Schema != 1 || tenant != TenantId || tenant == Guid.Empty ||
            History.IsDefaultOrEmpty || History.Length > MaxHistory || History[0] is not { Revision: > 0 and < long.MaxValue } head ||
            History.Length != Math.Min(head.Revision + 1, MaxHistory)) return false;
        var ids = new HashSet<Guid>();
        for (int i = 0; i < History.Length; i++)
        {
            var item = History[i];
            if (item is null || item.Revision != head.Revision - i || item.Policy is null || !item.Policy.Fits(Maximum) ||
                !ids.Add(item.RequestId) || item.RestoredFrom is { } from && (from < 0 || from >= item.Revision)) return false;
            if (item.Revision == 0)
            {
                if (item.ActorId != Guid.Empty || item.RequestId != Guid.Empty || item.TraceId != Guid.Empty ||
                    item.RestoredFrom.HasValue || !item.Policy.JobsEnabled || !item.Policy.UploadsEnabled ||
                    !item.Policy.SuspendedMembers.IsEmpty) return false;
            }
            else if (item.ActorId == Guid.Empty || item.RequestId == Guid.Empty || item.TraceId == Guid.Empty || item.Time == default)
                return false;
        }
        return true;
    }
}

/// <summary>One durable record contains both the current rule and its revision history.
/// The storage lease is held for the lifetime of the service. Readers only see published snapshots.</summary>
internal sealed class ServiceAdministration
{
    private readonly ServiceConfiguration _configuration;
    private readonly string _folder;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly ConcurrentDictionary<Guid, TenantPolicyLedger> _ledgers = [];
    private readonly ImmutableArray<RemotePolicyRevision> _baseline;
    internal RemoteTenantPolicy Ceiling { get; }

    internal ServiceAdministration(ServiceConfiguration configuration)
    {
        _configuration = configuration;
        _folder = Path.Combine(configuration.Root, "policies");
        Ceiling = new(configuration.JobTenantActive, (int)(configuration.JobTenantBytes >> 20),
            (int)(configuration.UploadTenantBytes >> 20), true, true, []);
        _baseline = [new(0, DateTimeOffset.UnixEpoch, Guid.Empty, Guid.Empty, Guid.Empty, null, Ceiling)];
    }

    internal async Task LoadAsync(CancellationToken token)
    {
        if (!Directory.Exists(_folder)) return;
        ServiceBackupInventory.RejectLink(_folder);
        foreach (var file in Directory.EnumerateFiles(_folder, "*.json"))
        {
            ServiceBackupInventory.RejectLink(file);
            if (!ServiceBackupInventory.CanonicalId(Path.GetFileNameWithoutExtension(file), out var tenant) ||
                new FileInfo(file).Length is <= 0 or > TenantPolicyLedger.MaxBytes) throw InvalidStore();
            await using var stream = File.OpenRead(file);
            var ledger = await JsonSerializer.DeserializeAsync(stream, ServiceJson.Default.TenantPolicyLedger, token);
            if (ledger is null || !ledger.Valid(tenant) || !_ledgers.TryAdd(tenant, ledger)) throw InvalidStore();
        }
        static InvalidDataException InvalidStore() => new("管理策略记录无效，请检查服务数据或从备份恢复。");
    }

    internal ImmutableArray<RemotePolicyRevision> History(Guid tenant) =>
        _ledgers.TryGetValue(tenant, out var ledger) ? ledger.History : _baseline;

    internal RemoteTenantPolicy Effective(Guid tenant) => Clamp(History(tenant)[0].Policy);

    internal RemoteTenantPolicy Clamp(RemoteTenantPolicy policy) =>
        policy.ActiveJobs <= Ceiling.ActiveJobs && policy.JobStorageMiB <= Ceiling.JobStorageMiB &&
        policy.UploadStorageMiB <= Ceiling.UploadStorageMiB ? policy : policy with
        {
            ActiveJobs = Math.Min(policy.ActiveJobs, Ceiling.ActiveJobs),
            JobStorageMiB = Math.Min(policy.JobStorageMiB, Ceiling.JobStorageMiB),
            UploadStorageMiB = Math.Min(policy.UploadStorageMiB, Ceiling.UploadStorageMiB)
        };

    internal void RequireAdministrator(ServicePrincipal caller)
    {
        if (!_configuration.CanAdminister(caller))
            throw ConversionQueue.Failure(403, "ADMIN_REQUIRED", "仅组织管理员可使用服务控制台。", "联系本组织的管理员。");
    }

    internal RemoteTenantPolicy RequireSubmission(ServicePrincipal caller, bool upload)
    {
        var policy = Effective(caller.TenantId);
        if (!(upload ? policy.UploadsEnabled : policy.JobsEnabled) ||
            policy.SuspendedMembers.Contains(caller.SubjectId) && !_configuration.CanAdminister(caller))
            throw ConversionQueue.Failure(403, "POLICY_DENIED", upload ? "当前策略已暂停新的分块上传。" : "当前策略已暂停提交新作业。",
                "联系本组织的管理员。");
        return policy;
    }

    internal async Task<RemotePolicyRevision> ChangeAsync(ServicePrincipal caller, RemotePolicyChange change, Guid traceId,
        CancellationToken token)
    {
        RequireAdministrator(caller);
        if (change.TenantId != caller.TenantId)
            throw ConversionQueue.Failure(403, "PERMISSION_DENIED", "当前连接与策略所属组织不一致。", "重新连接并核对组织。");
        if (change.RequestId == Guid.Empty || change.BaseRevision < 0 || change.RestoreRevision < 0 ||
            (change.Policy is null) == (change.RestoreRevision is null))
            throw DocumentArchive.Invalid("请指定请求标识、当前修订以及一份策略或一个历史版本。");

        await _writer.WaitAsync(token);
        try
        {
            var history = History(caller.TenantId);
            var previous = history.FirstOrDefault(r => r.RequestId == change.RequestId);
            if (previous is not null)
            {
                if (previous.ActorId != caller.SubjectId || previous.Revision - 1 != change.BaseRevision ||
                    previous.RestoredFrom != change.RestoreRevision || change.Policy is { } replay && !previous.Policy.Equivalent(replay))
                    throw ConversionQueue.Failure(409, "IDEMPOTENCY_CONFLICT", "请求标识已用于其他策略。", "为新操作分配独立标识。");
                return previous;
            }
            if (history[0].Revision != change.BaseRevision)
                throw ConversionQueue.Failure(409, "REVISION_CONFLICT", "策略已由其他管理员更新。", "刷新后重新核对修改。");
            var next = change.Policy ?? history.FirstOrDefault(r => r.Revision == change.RestoreRevision)?.Policy
                ?? throw ConversionQueue.Failure(410, "POLICY_VERSION_EXPIRED", "该版本不在可恢复的历史窗口内。", "刷新并选择保留的版本。");
            if (!next.Fits(Ceiling) || next.SuspendedMembers.Any(id => !_configuration.ContainsSubject(caller.TenantId, id) ||
                _configuration.CanAdminister(new(caller.TenantId, id))))
                throw DocumentArchive.Invalid("配额超出部署上限，或暂停列表包含无效成员。");
            if (Clamp(history[0].Policy).Equivalent(next)) throw DocumentArchive.Invalid("策略没有变化。");

            var revision = new RemotePolicyRevision(checked(change.BaseRevision + 1), DateTimeOffset.UtcNow,
                caller.SubjectId, change.RequestId, traceId, change.RestoreRevision, next);
            if (history.Length == TenantPolicyLedger.MaxHistory) history = history[..^1];
            var ledger = new TenantPolicyLedger(1, caller.TenantId, history.Insert(0, revision));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(ledger, ServiceJson.Default.TenantPolicyLedger);
            if (!ledger.Valid(caller.TenantId) || bytes.Length > TenantPolicyLedger.MaxBytes)
                throw DocumentArchive.Invalid("策略记录超出大小限制。");
            Directory.CreateDirectory(_folder);
            ServiceBackupInventory.RejectLink(_folder);
            await AtomicFile.WriteAsync(Path.Combine(_folder, $"{caller.TenantId:N}.json"), bytes, true, token);
            _ledgers[caller.TenantId] = ledger;
            return revision;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw ConversionQueue.Failure(503, "POLICY_UNAVAILABLE", "无法保存组织策略。", "检查服务存储，刷新查看当前版本。", true);
        }
        finally { _writer.Release(); }
    }

}
