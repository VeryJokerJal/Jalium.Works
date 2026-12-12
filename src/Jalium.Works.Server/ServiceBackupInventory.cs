using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed record BackupSource(string FilePath, long Bytes, string? Digest = null);

internal sealed class ServiceBackupInventory(string root)
{
    internal const string PrincipalsPath = "configuration/principals.json";
    private const int MaximumMetadataBytes = 32 * 1024 * 1024;
    private const int MaximumFiles = 250_000;
    private readonly Dictionary<string, BackupSource> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<(Guid Tenant, Guid Id), JobRecord> _jobs = [];
    private readonly HashSet<(Guid Tenant, Guid Subject, Guid Key)> _jobRequests = [];
    private readonly Dictionary<(Guid Tenant, Guid Id), Guid> _documentOwners = [];

    internal async Task<Dictionary<string, BackupSource>> ReadAsync(string? keys, CancellationToken token)
    {
        foreach (var tenant in Directories(Path.Combine(root, "documents")))
        {
            foreach (var document in Directories(tenant.Folder))
                await ReadDocumentAsync(tenant.Id, document.Id, token);
            await ReadFileSpaceAsync(tenant.Id, token);
            await ReadInboxAccountsAsync(tenant.Id, token);
        }
        foreach (var tenant in Directories(root))
        {
            foreach (var job in Directories(tenant.Folder))
                await ReadJobAsync(tenant.Id, job.Id, token);
        }
        foreach (var record in _jobs.Values)
        {
            if (record.Status.ReplayedFromJobId is { } prior &&
                (prior == record.Status.Id || !_jobs.TryGetValue((record.TenantId, prior), out var original) ||
                 record.SubjectId != original.SubjectId ||
                 original.Status.State is not (WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings)))
                throw InvalidData();
        }
        await ReadAuditAsync(token);
        string policies = Path.Combine(root, "policies");
        if (Directory.Exists(policies))
        {
            RejectLink(policies);
            foreach (string file in Directory.EnumerateFiles(policies, "*.json"))
            {
                if (!CanonicalId(Path.GetFileNameWithoutExtension(file), out Guid tenant)) throw InvalidData();
                var ledger = await ReadRecordAsync($"policies/{tenant:N}.json", ServiceJson.Default.TenantPolicyLedger, token);
                if (!ledger.Valid(tenant)) throw InvalidData();
            }
        }
        if (keys is not null)
        {
            var file = Register(PrincipalsPath, keys);
            try { _ = ServiceConfiguration.ReadKeyEntries(file.FilePath); }
            catch (InvalidOperationException) { throw InvalidData(); }
        }
        return _files;
    }

    private async Task ReadDocumentAsync(Guid tenant, Guid document, CancellationToken token)
    {
        string prefix = $"documents/{tenant:N}/{document:N}";
        string path = prefix + "/versions.json";
        if (!File.Exists(FullPath(root, path))) return;
        var record = await ReadRecordAsync(path, ServiceJson.Default.ArchiveDocument, token);
        if (record.Tenant != tenant || record.Id != document || record.Owner == Guid.Empty ||
            record.Versions.IsDefaultOrEmpty || record.Versions.Length > 128 || record.Shares is null ||
            !DocumentArchive.ValidLinkStore(record.Owner, record.Links, record.LinkDelegations) ||
            !DocumentArchive.ValidReviewTasks(record) || !DocumentArchive.ValidApprovals(record) ||
            !DocumentArchive.ValidSharedConflictNoticeIds(record) || !DocumentArchive.ValidInboxEvents(record) ||
            record.Shares.Any(pair => pair.Value is null || pair.Key == Guid.Empty || pair.Key == record.Owner ||
                pair.Key != pair.Value.SubjectId || pair.Value.Role is not (RemoteDocumentRole.Reader or RemoteDocumentRole.Editor)))
            throw InvalidData();
        _documentOwners.Add((tenant, document), record.Owner);
        for (int revision = 0; revision < record.Versions.Length; revision++)
        {
            var version = record.Versions[revision];
            if (version?.Public is not { } value || value.Revision != revision || value.CreatedBy == Guid.Empty ||
                value.Bytes < 0 || !IsDigest(value.Sha256) || value.ModelId == Guid.Empty ||
                (value.RestoredFrom is { } prior && (prior < 0 || prior >= revision)))
                throw InvalidData();
            Register($"{prefix}/{value.Sha256}.snapshot", expectedBytes: value.Bytes, digest: value.Sha256);
        }
    }

    private async Task ReadFileSpaceAsync(Guid tenant, CancellationToken token)
    {
        string path = $"documents/{tenant:N}/{FileSpaceStore.Name}";
        if (!File.Exists(FullPath(root, path))) return;
        var registered = Register(path);
        var state = await FileSpaceStore.ReadAsync(registered.FilePath, token);
        var folders = state.Folders.ToDictionary(folder => folder.Id);
        foreach (var placement in state.Placements)
        {
            if (!_documentOwners.TryGetValue((tenant, placement.DocumentId), out var owner) ||
                placement.TeamId is null && placement.FolderId is { } folder && folders[folder].Owner != owner) throw InvalidData();
        }
        if (state.Activity.Any(value => !_documentOwners.ContainsKey((tenant, value.DocumentId)))) throw InvalidData();
    }

    private async Task ReadInboxAccountsAsync(Guid tenant, CancellationToken token)
    {
        string prefix = $"documents/{tenant:N}/{InboxAccountStore.DirectoryName}";
        string folder = FullPath(root, prefix);
        if (!Directory.Exists(folder)) return;
        RejectLink(folder);
        foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
        {
            if (!CanonicalId(Path.GetFileNameWithoutExtension(file), out Guid subject)) continue;
            var registered = Register($"{prefix}/{subject:N}.json");
            _ = await InboxAccountStore.ReadAsync(registered.FilePath, subject, token);
        }
    }

    private async Task ReadJobAsync(Guid tenant, Guid job, CancellationToken token)
    {
        string prefix = $"{tenant:N}/{job:N}";
        string path = prefix + "/job.json";
        if (!File.Exists(FullPath(root, path))) return;
        var record = await ReadRecordAsync(path, ServiceJson.Default.JobRecord, token);
        if (record.Status is not { } status || record.TenantId != tenant || status.Id != job || record.SubjectId == Guid.Empty ||
            record.Key == Guid.Empty || !Enum.IsDefined(status.State) || !record.HasValidOutput() ||
            !ConversionQueue.IsExtension(record.InputExtension) || !IsDigest(record.Digest) ||
            record.PublishedAttempt is { } attempt && (attempt < 1 || attempt != status.Attempt ||
                status.State is not (WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings)) ||
            !_jobRequests.Add((tenant, record.SubjectId, record.Key)))
            throw InvalidData();
        _jobs.Add((tenant, job), record);
        Register(prefix + "/input" + record.InputExtension, digest: record.Digest);
        if (status.State is WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings)
        {
            if (status.Bytes is not >= 0 || !IsDigest(status.Sha256)) throw InvalidData();
            Register(prefix + "/" + record.ArtifactFileName(), expectedBytes: status.Bytes, digest: status.Sha256);
        }
    }

    private async Task ReadAuditAsync(CancellationToken token)
    {
        string folder = Path.Combine(root, "audit");
        if (!Directory.Exists(folder)) return;
        RejectLink(folder);
        const string integrityKey = "audit/integrity.key";
        var journal = new ServiceAuditJournal(root);
        if (File.Exists(FullPath(root, integrityKey))) Register(integrityKey, expectedBytes: 32);
        foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
        {
            if (!CanonicalId(Path.GetFileNameWithoutExtension(file), out Guid tenant)) continue;
            if (!_files.ContainsKey(integrityKey)) throw InvalidData();
            Register($"audit/{tenant:N}.json");
            try { _ = await journal.ReadAsync(tenant, token); }
            catch (JobFailure error) { throw new ServiceBackupFailure(error.Issue.Code, "审计存储未通过验证。"); }
        }
    }

    private async Task<T> ReadRecordAsync<T>(string path, JsonTypeInfo<T> type, CancellationToken token) where T : class
    {
        var file = Register(path);
        if (file.Bytes is <= 0 or > MaximumMetadataBytes) throw InvalidData();
        await using var stream = File.OpenRead(file.FilePath);
        return await JsonSerializer.DeserializeAsync(stream, type, token) ?? throw InvalidData();
    }

    private BackupSource Register(string path, string? external = null, long? expectedBytes = null, string? digest = null)
    {
        string full = external ?? FullPath(root, path);
        if (!File.Exists(full)) throw new ServiceBackupFailure("BACKUP_REFERENCE_MISSING", "服务状态引用了缺失的文件。");
        RejectLinks(full);
        long length = new FileInfo(full).Length;
        if (length > MaximumPayloadSize(path) || expectedBytes is { } expected && expected != length) throw InvalidData();
        var value = new BackupSource(full, length, digest?.ToUpperInvariant());
        if (_files.TryGetValue(path, out var earlier) && earlier != value) throw InvalidData();
        _files[path] = value;
        if (_files.Count > MaximumFiles) throw InvalidData();
        return value;
    }

    private static IEnumerable<(Guid Id, string Folder)> Directories(string parent)
    {
        if (!Directory.Exists(parent)) yield break;
        RejectLink(parent);
        foreach (string folder in Directory.EnumerateDirectories(parent))
        {
            if (!CanonicalId(Path.GetFileName(folder), out Guid id)) continue;
            RejectLink(folder);
            yield return (id, folder);
        }
    }

    internal static bool IsPayloadPath(string? path)
    {
        if (path is null || path.Length > 190) return false;
        string[] components = path.Split('/');
        return components switch
        {
            ["configuration", "principals.json"] or ["audit", "integrity.key"] => true,
            ["audit", var ledger] => ledger.EndsWith(".json", StringComparison.Ordinal) && CanonicalId(ledger[..^5], out _),
            ["policies", var policy] => policy.EndsWith(".json", StringComparison.Ordinal) && CanonicalId(policy[..^5], out _),
            ["documents", var tenant, FileSpaceStore.Name] => CanonicalId(tenant, out _),
            ["documents", var tenant, InboxAccountStore.DirectoryName, var state] => CanonicalId(tenant, out _) &&
                state.EndsWith(".json", StringComparison.Ordinal) && CanonicalId(state[..^5], out _),
            ["documents", var tenant, var doc, var file] => CanonicalId(tenant, out _) && CanonicalId(doc, out _) &&
                (file == "versions.json" || file.EndsWith(".snapshot", StringComparison.Ordinal) && IsDigest(file[..^9])),
            [var tenant, var job, var file] => CanonicalId(tenant, out _) && CanonicalId(job, out _) && IsJobFile(file),
            _ => false
        };
    }

    private static bool IsJobFile(string file) =>
        file == "job.json" || file.StartsWith("input", StringComparison.Ordinal) && ConversionQueue.IsExtension(file[5..]) ||
        IsJobArtifact(file);

    private static bool IsJobArtifact(string file)
    {
        if (!file.StartsWith("result", StringComparison.Ordinal)) return false;
        int extension = file.IndexOf('.');
        if (extension < 0 || extension != 6 && !ConversionQueue.IsAttemptArtifactStem(file.AsSpan(0, extension))) return false;
        var suffix = file.AsSpan(extension);
        return extension > 6 && (suffix.SequenceEqual(".png") || suffix.SequenceEqual(".json")) ||
            Enum.GetValues<DocumentFormat>().Any(format => file.AsSpan(extension).SequenceEqual(DocumentStore.Extension(format)));
    }

    internal static bool CanonicalId(string value, out Guid id) => Guid.TryParseExact(value, "N", out id) &&
        id != Guid.Empty && value == id.ToString("N");

    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    internal static long MaximumPayloadSize(string path) => path switch
    {
        PrincipalsPath => 1024 * 1024,
        "audit/integrity.key" => 32,
        _ when path.StartsWith("policies/", StringComparison.Ordinal) => TenantPolicyLedger.MaxBytes,
        _ when path.EndsWith("/" + FileSpaceStore.Name, StringComparison.Ordinal) => FileSpaceStore.MaximumBytes,
        _ when path.StartsWith("documents/", StringComparison.Ordinal) &&
            path.Contains("/" + InboxAccountStore.DirectoryName + "/", StringComparison.Ordinal) => InboxAccountStore.MaximumBytes,
        _ when path.EndsWith(".json", StringComparison.Ordinal) => MaximumMetadataBytes,
        _ when path.EndsWith(".snapshot", StringComparison.Ordinal) => 512L * 1024 * 1024,
        _ => ConversionQueue.MaximumInputBytes
    };

    internal static string FullPath(string root, string relative) => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    internal static void RejectLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new ServiceBackupFailure("BACKUP_PATH_LINK", "备份或还原的路径包含符号链接或重解析点。");
    }

    internal static void RejectLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            RejectLink(current);
    }

    internal static ServiceBackupFailure InvalidData() => new("BACKUP_INVALID_DATA", "备份或服务数据的结构或校验值无效。");
}
