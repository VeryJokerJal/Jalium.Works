using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class ConversionQueue
{
    private readonly Dictionary<Guid, long> _reservedOutputs = [];
    private readonly Dictionary<string, long> _recoveredStages = new(StringComparer.Ordinal);
    private static readonly HashSet<string> JobOutputExtensions = new(
        Enum.GetValues<DocumentFormat>().Select(DocumentStore.Extension).Append(".png").Append(".json"),
        StringComparer.Ordinal);

    private long OutputBudget(JobRecord job) => job.IsValidation
        ? Math.Min(_configuration.JobOutputBytes, ValidationJobReport.MaximumBytes) : _configuration.JobOutputBytes;

    private void SettleOutputReservation(JobRecord job, bool stagingRemoved)
    {
        if (IsActive(job) || !stagingRemoved || !_reservedOutputs.Remove(job.Status.Id, out long reserved)) return;
        long published = IsSuccessful(job) ? job.Status.Bytes.GetValueOrDefault() : 0;
        _payloadQuota.Release(job.TenantId, Math.Max(0, reserved - published));
    }

    private void RecoverPayloadCharges(Guid tenant, string jobRoot, JobRecord? job)
    {
        foreach (string path in Directory.EnumerateFiles(jobRoot))
        {
            if (!IsJobPayload(Path.GetFileName(path))) continue;
            var file = new FileInfo(path);
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            long length = file.Length;
            _payloadQuota.Restore(tenant, length);
            if (job is not null && length > 0 && IsUncommittedAttempt(job, file.Name))
                _recoveredStages.Add(path, length);
        }
        if (job is not null && IsActive(job) && job.OutputBudgetBytes is { } budget)
        {
            _payloadQuota.Restore(tenant, budget);
            _reservedOutputs.Add(job.Status.Id, budget);
        }
    }

    private void RecoverUploadStages(Guid tenant, string tenantRoot)
    {
        foreach (string path in Directory.EnumerateFiles(tenantRoot, ".upload-*"))
        {
            var name = Path.GetFileName(path);
            if (name.Length != 40 || !name.StartsWith(".upload-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(name.AsSpan(8), "N", out _))
                continue;
            var file = new FileInfo(path);
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (!TryDeleteStage(path))
                _payloadQuota.Restore(tenant, file.Length);
        }
    }

    private static bool IsJobPayload(string name)
    {
        if (name.StartsWith("input", StringComparison.Ordinal) && IsExtension(name[5..])) return true;
        if (IsAtomicStage(name)) return true;
        int dot = name.LastIndexOf('.');
        if (dot <= 0 || !JobOutputExtensions.Contains(name[dot..])) return false;
        var stem = name.AsSpan(0, dot);
        return stem.SequenceEqual("result") || IsAttemptArtifactStem(stem) || IsAttemptStage(stem);
    }

    private static bool IsAtomicStage(string name) =>
        name.Length == 44 && name.StartsWith(".jalium-", StringComparison.Ordinal) &&
        name.EndsWith(".tmp", StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(8, 32), "N", out _);

    private static bool IsAttemptStage(ReadOnlySpan<char> stem) =>
        stem.StartsWith(".result-", StringComparison.Ordinal) && Guid.TryParseExact(stem[8..], "N", out _);

    private static bool IsUncommittedAttempt(JobRecord entry, string name)
    {
        if (IsAtomicStage(name)) return true;
        if (IsSuccessful(entry) && name == entry.ArtifactFileName()) return false;
        string extension = entry.OutputExtension();
        if (!name.EndsWith(extension, StringComparison.Ordinal)) return false;
        var stem = name.AsSpan(0, name.Length - extension.Length);
        return IsAttemptStage(stem) || IsAttemptArtifactStem(stem);
    }

    private static bool TryDeleteStage(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool StageAbsent(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private sealed class JobPayloadQuota(long storeLimit, ServiceAdministration administration)
    {
        private const int MaximumTenantUploads = 4;
        private readonly object _sync = new();
        private readonly Dictionary<Guid, long> _tenants = [];
        private readonly Dictionary<Guid, int> _uploads = [];
        private long _total;

        internal bool BeginUpload(Guid tenant)
        {
            lock (_sync)
            {
                int active = _uploads.GetValueOrDefault(tenant);
                if (active >= MaximumTenantUploads) return false;
                _uploads[tenant] = active + 1;
                return true;
            }
        }

        internal void EndUpload(Guid tenant)
        {
            lock (_sync)
            {
                int active = _uploads[tenant];
                if (active == 1) _uploads.Remove(tenant);
                else _uploads[tenant] = active - 1;
            }
        }

        internal long Usage(Guid tenant)
        {
            lock (_sync) return _tenants.GetValueOrDefault(tenant);
        }

        internal void Reserve(Guid tenant, long amount)
        {
            lock (_sync)
            {
                long tenantBytes = _tenants.GetValueOrDefault(tenant);
                long tenantLimit = (long)administration.Effective(tenant).JobStorageMiB << 20;
                if (amount > tenantLimit - tenantBytes)
                    throw Failure(429, "JOB_TENANT_STORAGE_LIMIT", "该租户的作业存储已达到容量限制。", "取消待处理作业或请管理员归档已结束作业。", true);
                if (amount > storeLimit - _total)
                    throw Failure(429, "JOB_STORE_STORAGE_LIMIT", "服务的作业存储已达到容量限制。", "取消待处理作业或请管理员归档已结束作业。", true);
                _tenants[tenant] = tenantBytes + amount;
                _total += amount;
            }
        }

        internal void Restore(Guid tenant, long amount)
        {
            lock (_sync)
            {
                _total = checked(_total + amount);
                _tenants[tenant] = checked(_tenants.GetValueOrDefault(tenant) + amount);
            }
        }

        internal void Release(Guid tenant, long amount)
        {
            if (amount == 0) return;
            lock (_sync)
            {
                long remaining = _tenants[tenant] - amount;
                if (remaining < 0) throw new InvalidOperationException("Invalid conversion job storage accounting.");
                if (remaining == 0) _tenants.Remove(tenant);
                else _tenants[tenant] = remaining;
                _total -= amount;
            }
        }
    }
}
