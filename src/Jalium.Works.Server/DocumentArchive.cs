using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    private const int MaximumVersions = 128;
    private const int MaximumDocuments = 256;
    private const long MaximumDocumentBytes = 512L * 1024 * 1024;
    private readonly ServiceConfiguration _configuration;
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _work = new(4, 4);

    public DocumentArchive(ServiceConfiguration configuration)
    {
        _configuration = configuration;
        _root = Path.Combine(configuration.Root, "documents");
        if (Directory.Exists(_root))
            foreach (string scratch in Directory.EnumerateFiles(_root, ".upload-*"))
                if (Guid.TryParseExact(Path.GetFileName(scratch)[8..], "N", out _))
                    ConversionQueue.Clean(scratch);
    }

    internal async Task<RemoteDocument> CreateAsync(ServicePrincipal caller, string name, Guid key, Stream input,
        RemoteSourceFileProperties? sourceFile, CancellationToken token, string? expectedDigest = null)
    {
        if (key == Guid.Empty) throw Invalid("创建文档需要幂等键。");
        Guid id = NewDocumentId(caller, key);
        string temporary = await BeginWork(token);
        try
        {
            string sha256 = await ConversionQueue.WriteInput(input, temporary, token);
            if (expectedDigest is not null && !string.Equals(sha256, expectedDigest, StringComparison.Ordinal))
                throw Error(422, "UPLOAD_INTEGRITY", "上传文件的完整摘要与原始记录不符。", "放弃这项待上传文件，核对原文件后重新上传。");
            string signature = ImportSignature(name, sha256, sourceFile);
            var priorImport = await Locked(() => FindImportAsync(caller.TenantId, id, token), token);
            if (priorImport is not null) return ImportReplay(priorImport, caller, signature);
            await using var session = await OpenAsync(temporary, name, true, token);
            var format = session.SourceFormat ?? throw Invalid("无法识别上传文档的格式。");
            var version = new RemoteDocumentVersion(0, name, session.DocumentId, DateTimeOffset.UtcNow, caller.SubjectId,
                sha256, new FileInfo(temporary).Length, format, Targets: []) { SourceFile = sourceFile };
            var record = new ArchiveDocument(id, caller.TenantId, caller.SubjectId, name, session.Kind, session.Compatibility,
                [new ArchiveVersion(version, key, signature)], ImmutableDictionary<Guid, RemoteShare>.Empty);

            return await Locked(async () =>
            {
                if (await FindImportAsync(caller.TenantId, id, token) is { } prior)
                    return ImportReplay(prior, caller, signature);
                RequireDocumentCapacity(caller.TenantId);
                await Commit(record, temporary, token);
                return Describe(record, RemoteDocumentRole.Owner);
            }, token);
        }
        finally { EndWork(temporary); }
    }

    private void RequireDocumentCapacity(Guid tenantId)
    {
        string tenant = Tenant(tenantId);
        if (Directory.Exists(tenant) && Directory.EnumerateDirectories(tenant)
            .Where(folder => File.Exists(Path.Combine(folder, "versions.json"))).Take(MaximumDocuments).Count() >= MaximumDocuments)
            throw Limit("租户的文档数量已达到上限。");
    }

    internal Task<RemoteDocument> GetAsync(ServicePrincipal caller, Guid id, CancellationToken token) => Locked(async () =>
    {
        var (record, role) = await Authorize(caller, id, RemoteDocumentRole.Reader, token);
        return Describe(record, role);
    }, token);

    internal Task<RemoteVersionPage> VersionsAsync(ServicePrincipal caller, Guid id, long after, int limit, CancellationToken token,
        Action<long>? observedRevision = null)
        => Locked(async () =>
        {
            var (record, _) = await Authorize(caller, id, RemoteDocumentRole.Reader, token);
            observedRevision?.Invoke(record.Current.Revision);
            if (after < -1 || after > record.Current.Revision || limit is < 1 or > 100)
                throw Invalid("版本游标或页大小超出范围。");
            var values = record.Versions.Select(value => value.Public).Where(value => value.Revision > after).Take(limit).ToImmutableArray();
            long next = values.IsEmpty ? after : values[^1].Revision;
            return new RemoteVersionPage(values, next, next < record.Current.Revision);
        }, token);

    internal Task<(string Path, RemoteDocumentVersion Version)> ArtifactAsync(ServicePrincipal caller, Guid id, long? revision, CancellationToken token)
        => Locked(async () =>
        {
            var (record, _) = await Authorize(caller, id, RemoteDocumentRole.Reader, token);
            var version = revision is null ? record.Current : FindVersion(record, revision.Value);
            string path = Blob(record, version.Sha256);
            if (!File.Exists(path))
                throw Error(410, "ARTIFACT_MISSING", "此版本的制品已不可用。", "通过追踪标识联系服务管理员。");
            return (path, version);
        }, token);

    internal Task<RemoteDocumentVersion> ApplyAsync(ServicePrincipal caller, Guid id, RemoteApplyRequest request, CancellationToken token) =>
        ApplyCoreAsync(caller, id, request, async () => ((await Authorize(caller, id, RemoteDocumentRole.Editor, token)).Record, false), token);

    private Task<RemoteDocumentVersion> ApplyCoreAsync(ServicePrincipal caller, Guid id, RemoteApplyRequest request,
        Func<Task<(ArchiveDocument Record, bool CommentsOnly)>> authorize, CancellationToken token, LinkTicket? ticket = null)
    {
        if (request.IdempotencyKey == Guid.Empty || request.Edits.IsDefaultOrEmpty)
            throw Invalid("事务需要幂等键和编辑命令。");
        string actor = caller.SubjectId.ToString("N");
        string digest = WorksSession.Digest(new ApplyRequest(id, request.BaseRevision, request.IdempotencyKey, actor, request.Edits, "Remote"));
        return CommitCommandsAsync(caller, request.BaseRevision, request.IdempotencyKey, $"edit:{request.AllowLoss}:{digest}",
            request.AllowLoss, authorize, (document, commentsOnly) =>
            {
                if (commentsOnly) RequireAppendOnlyComments(document, request.Edits);
                return request.Edits;
            }, token, ticket);
    }

    private Task<RemoteDocumentVersion> CommitCommandsAsync(ServicePrincipal caller, long baseline, Guid key, string signature,
        bool allowLoss, Func<Task<(ArchiveDocument Record, bool CommentsOnly)>> authorize,
        Func<OfficeDocument, bool, ImmutableArray<DocumentEdit>> prepare, CancellationToken token, LinkTicket? ticket = null,
        ImmutableArray<Guid> mentionedSubjects = default) =>
        CommitPreparedVersionAsync(caller, baseline, key, signature, authorize, async (record, commentsOnly, temporary) =>
        {
            var before = record.Current;
            await using var session = await OpenAsync(Blob(record, before.Sha256), before.Name, false, token);
            var loaded = session.GetSnapshot().Document;
            await using var editing = loaded is WorkbookDocument { Coordinates: null }
                ? WorksSdk.FromDocument(EditingModel(loaded, before)) : null;
            var target = editing ?? session;
            var snapshot = target.GetSnapshot();
            var edits = prepare(snapshot.Document, commentsOnly);
            var result = target.ApplyCommands(new ApplyRequest(target.DocumentId, snapshot.Revision,
                key, caller.SubjectId.ToString("N"), edits, "Remote"));
            if (!result.Changed) return new(before.Name, before.Sha256, before.Bytes, before.Format, false, result.Targets);
            await using var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, FileOptions.Asynchronous);
            var output = await target.SaveCopyAsync(destination, DocumentFormat.Works, allowLoss, token);
            destination.Flush(flushToDisk: true);
            return new(Path.GetFileNameWithoutExtension(record.Name) + ".jwork", output.Sha256, output.ByteLength, output.Format,
                true, result.Targets);
        }, token, ticket, mentionedSubjects);

    private async Task<RemoteDocumentVersion> CommitPreparedVersionAsync(ServicePrincipal caller, long baseline, Guid key, string signature,
        Func<Task<(ArchiveDocument Record, bool CommentsOnly)>> authorize,
        Func<ArchiveDocument, bool, string, Task<PreparedVersion>> prepare, CancellationToken token, LinkTicket? ticket = null,
        ImmutableArray<Guid> mentionedSubjects = default)
    {
        var initial = await Locked(async () =>
        {
            var (record, commentsOnly) = await authorize();
            if (Replay(record, caller, key, signature) is { } prior)
                return (Record: record, commentsOnly, Replay: prior);
            RequireRevision(record, baseline);
            await RequirePresentationWriteAsync(record, caller.SubjectId, key, ticket, token);
            return (Record: record, commentsOnly, Replay: (RemoteDocumentVersion?)null);
        }, token);
        if (initial.Replay is { } replay) return replay;
        var before = initial.Record.Current;
        string temporary = await BeginWork(token);
        try
        {
            var output = await prepare(initial.Record, initial.commentsOnly, temporary);
            return await Locked(async () =>
            {
                var (record, _) = await authorize();
                if (Replay(record, caller, key, signature) is { } repeated) return repeated;
                RequireRevision(record, baseline);
                var version = new RemoteDocumentVersion(before.Revision + 1, output.Name, before.ModelId, DateTimeOffset.UtcNow,
                    caller.SubjectId, output.Sha256, output.Bytes, output.Format, Targets: output.Targets);
                if (!mentionedSubjects.IsDefaultOrEmpty)
                    record = await RecordReviewMentionsAsync(record, ticket!, version, mentionedSubjects, token);
                await Append(record, version, key, signature, output.HasOutput ? temporary : null, token, ticket);
                return version;
            }, token);
        }
        finally { EndWork(temporary); }
    }

    private sealed record PreparedVersion(string Name, string Sha256, long Bytes, DocumentFormat Format, bool HasOutput,
        ImmutableArray<Guid> Targets);

    internal Task<RemoteDocumentVersion> RestoreAsync(ServicePrincipal caller, Guid id, RemoteRestoreRequest request, CancellationToken token)
        => Locked(async () =>
        {
            if (request.IdempotencyKey == Guid.Empty) throw Invalid("恢复版本需要幂等键。");
            var (record, _) = await Authorize(caller, id, RemoteDocumentRole.Editor, token);
            string signature = $"restore:{request.BaseRevision}:{request.SourceRevision}";
            if (Replay(record, caller, request.IdempotencyKey, signature) is { } replay) return replay;
            RequireRevision(record, request.BaseRevision);
            var old = FindVersion(record, request.SourceRevision);
            if (!File.Exists(Blob(record, old.Sha256)))
                throw Error(410, "ARTIFACT_MISSING", "要恢复的版本制品已不可用。", "通过追踪标识联系服务管理员。");
            var version = old with
            {
                Revision = record.Current.Revision + 1, CreatedBy = caller.SubjectId, CreatedAt = DateTimeOffset.UtcNow,
                RestoredFrom = old.Revision, RestoredOverRevision = record.Current.Revision, Targets = [], Label = null
            };
            await Append(record, version, request.IdempotencyKey, signature, null, token);
            return version;
        }, token);

    internal Task<RemoteShare> ShareAsync(ServicePrincipal caller, Guid id, RemoteShareRequest request, CancellationToken token,
        Action<long>? observedRevision = null)
        => Locked(async () =>
        {
            var (record, _) = await Authorize(caller, id, RemoteDocumentRole.Owner, token);
            observedRevision?.Invoke(record.Current.Revision);
            if (request.SubjectId == caller.SubjectId || !_configuration.ContainsSubject(caller.TenantId, request.SubjectId) ||
                request.Role is not (RemoteDocumentRole.Reader or RemoteDocumentRole.Editor) ||
                request.ExpiresAt is { } expires && expires <= DateTimeOffset.UtcNow)
                throw Invalid("分享对象、权限或期限无效。");
            var grant = new RemoteShare(request.SubjectId, request.Role, request.ExpiresAt);
            if (record.Shares.GetValueOrDefault(grant.SubjectId) == grant) return grant;
            var updated = record with { Shares = record.Shares.SetItem(grant.SubjectId, grant) };
            if (RoleFor(record, new(caller.TenantId, grant.SubjectId)) is null)
                updated = updated with { InboxEvents = RemoveInboxEventsFor(record, grant.SubjectId) };
            await Commit(await RecordShareAsync(updated, grant.SubjectId, token), null, token);
            return grant;
        }, token);

    internal Task<bool> RevokeAsync(ServicePrincipal caller, Guid id, Guid subject, CancellationToken token,
        Action<long>? observedRevision = null)
        => Locked(async () =>
        {
            var (record, _) = await Authorize(caller, id, RemoteDocumentRole.Owner, token);
            observedRevision?.Invoke(record.Current.Revision);
            if (!record.Shares.ContainsKey(subject)) return false;
            await Commit(record with { Shares = record.Shares.Remove(subject), InboxEvents = RemoveInboxEventsFor(record, subject) }, null, token);
            return true;
        }, token);

    private async Task Append(ArchiveDocument record, RemoteDocumentVersion version, Guid key, string signature, string? temporary,
        CancellationToken token, LinkTicket? ticket = null)
    {
        await RequirePresentationWriteAsync(record, version.CreatedBy, key, ticket, token);
        if (record.Versions.Length >= MaximumVersions)
            throw Limit("当前文档已达到版本数量上限。");
        var versions = record.Versions.Add(new(version, key, signature));
        if (version.Bytes > ConversionQueue.MaximumInputBytes || versions.Select(entry => entry.Public)
            .DistinctBy(entry => entry.Sha256, StringComparer.Ordinal).Sum(entry => entry.Bytes) > MaximumDocumentBytes)
            throw Limit("当前文档已达到版本容量上限。");
        await Commit(record with { Versions = versions }, temporary, token);
        if (record.Kind == DocumentKind.Presentation) _presentationLeases.Remove((record.Tenant, record.Id));
    }

    private async Task Commit(ArchiveDocument record, string? temporary, CancellationToken token)
    {
        Directory.CreateDirectory(Folder(record.Tenant, record.Id));
        string blob = Blob(record, record.Current.Sha256);
        bool inserted = false;
        try
        {
            if (!File.Exists(blob))
            {
                if (temporary is null) throw new FileNotFoundException("当前版本缺失制品。");
                File.Move(temporary, blob);
                inserted = true;
            }
            if (new FileInfo(blob).Length != record.Current.Bytes)
                throw new InvalidDataException("文档制品的字节数与版本不符。");
            await AtomicFile.WriteAsync(Index(record.Tenant, record.Id),
                JsonSerializer.SerializeToUtf8Bytes(record, ServiceJson.Default.ArchiveDocument), true, token);
        }
        catch
        {
            if (inserted) ConversionQueue.Clean(blob);
            throw;
        }
    }

    private async Task<(ArchiveDocument Record, RemoteDocumentRole Role)> Authorize(ServicePrincipal caller, Guid id, RemoteDocumentRole required,
        CancellationToken token)
    {
        var record = await ReadAsync(caller.TenantId, id, token);
        if (record is null || RoleFor(record, caller) is not { } role || await IsFileTrashedAsync(caller.TenantId, id, token)) throw Missing();
        if ((int)role < (int)required)
            throw Error(403, "PERMISSION_DENIED", "当前访问权限不足。", "使用具有相应权限的账户。");
        return (record, role);
    }

    private async Task<ArchiveDocument?> FindImportAsync(Guid tenant, Guid id, CancellationToken token)
    {
        var record = await ReadAsync(tenant, id, token);
        if (record is not null && await IsFileTrashedAsync(tenant, id, token)) throw Missing();
        return record;
    }

    private static RemoteDocumentRole? RoleFor(ArchiveDocument record, ServicePrincipal caller)
    {
        if (record.Tenant != caller.TenantId) return null;
        if (record.Owner == caller.SubjectId) return RemoteDocumentRole.Owner;
        if (record.Shares.TryGetValue(caller.SubjectId, out var grant) && (grant.ExpiresAt is null || grant.ExpiresAt > DateTimeOffset.UtcNow))
            return grant.Role is RemoteDocumentRole.Reader or RemoteDocumentRole.Editor ? grant.Role : null;
        return null;
    }

    private async Task<ArchiveDocument?> ReadAsync(Guid tenant, Guid id, CancellationToken token)
    {
        string path = Index(tenant, id);
        if (!File.Exists(path)) return null;
        byte[] bytes = await File.ReadAllBytesAsync(path, token);
        var record = JsonSerializer.Deserialize(bytes, ServiceJson.Default.ArchiveDocument);
        if (record is null || record.Id != id || record.Tenant != tenant || record.Owner == Guid.Empty ||
            record.Versions.IsDefaultOrEmpty || record.Versions.Length > MaximumVersions ||
            record.Versions.Where((entry, position) => entry.Public.Revision != position || !IsDigest(entry.Public.Sha256)).Any() ||
            !ValidLinkStore(record.Owner, record.Links, record.LinkDelegations) || !ValidReviewTasks(record) ||
            !ValidApprovals(record) || !ValidSharedConflictNoticeIds(record) || !ValidInboxEvents(record))
            throw new InvalidDataException("版本索引无效。");
        return record;
    }

    private static RemoteDocument ImportReplay(ArchiveDocument record, ServicePrincipal caller, string signature)
    {
        if (record.Owner != caller.SubjectId || record.Versions[0].Signature != signature)
            throw Conflict();
        return Describe(record, RemoteDocumentRole.Owner);
    }

    internal Task<RemoteDocument?> ReadCompletedUploadAsync(ServicePrincipal caller, Guid id, RemoteDocumentUploadSource? expected,
        CancellationToken token) => Locked(async () =>
    {
        var record = await FindImportAsync(caller.TenantId, id, token);
        if (record is null || record.Owner != caller.SubjectId || NewDocumentId(caller, record.Versions[0].Key) != id)
            return null;
        if (expected is not null && (record.Versions[0].Public.Bytes != expected.Bytes ||
            record.Versions[0].Signature != ImportSignature(expected.Name, expected.Sha256, expected.SourceFile)))
            throw Conflict();
        return Describe(record, RemoteDocumentRole.Owner);
    }, token);

    private static string ImportSignature(string name, string sha256, RemoteSourceFileProperties? sourceFile) =>
        sourceFile is null ? $"import:{name}:{sha256}" :
            FormattableString.Invariant($"import:{name}:{sha256}:{sourceFile.LastModifiedAt.UtcTicks}:{sourceFile.IsReadOnly}");

    internal static string ImportName(string? name)
    {
        name = name?.Trim();
        if (name is not { Length: > 0 and <= 160 } || name is "." or ".." ||
            name.IndexOfAny(['/', '\\', ':', '<', '>', '"', '|', '?', '*']) >= 0 || name.Any(char.IsControl))
            throw Invalid("文件名提示无效。");
        return name;
    }

    private static RemoteDocumentVersion? Replay(ArchiveDocument record, ServicePrincipal caller, Guid key, string signature)
    {
        var previous = record.Versions.FirstOrDefault(version => version.Key == key && version.Public.CreatedBy == caller.SubjectId);
        if (previous is null) return null;
        if (previous.Signature != signature) throw Conflict();
        return previous.Public;
    }

    private static void RequireRevision(ArchiveDocument record, long baseline)
    {
        if (record.Current.Revision != baseline)
            throw Error(409, "REVISION_CONFLICT", "文档已有更新。", "读取新的文档版本后重新提交。", true);
    }

    private static RemoteDocumentVersion FindVersion(ArchiveDocument record, long revision)
        => revision >= 0 && revision < record.Versions.Length ? record.Versions[(int)revision].Public :
            throw Error(404, "VERSION_NOT_FOUND", "找不到该文档版本。", "读取当前文档的版本记录。");

    private static RemoteDocument Describe(ArchiveDocument record, RemoteDocumentRole role)
        => new(record.Id, record.Name, record.Kind, role, record.Current,
            record.Current.Format == DocumentFormat.Works ? [] : record.Compatibility);

    private static async Task<WorksSession> OpenAsync(string path, string name, bool readOnly, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536, FileOptions.Asynchronous);
        return await WorksSdk.OpenAsync(input, new WorksOpenOptions(name, readOnly), token);
    }

    private async Task<T> Locked<T>(Func<Task<T>> action, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { return await action(); }
        finally { _gate.Release(); }
    }

    private async Task<string> BeginWork(CancellationToken token)
    {
        if (!await _work.WaitAsync(0, token))
            throw Error(429, "DOCUMENTS_BUSY", "当前文档处理繁忙。", "稍后重试。", true);
        try
        {
            Directory.CreateDirectory(_root);
            return Path.Combine(_root, $".upload-{Guid.NewGuid():N}");
        }
        catch { _work.Release(); throw; }
    }

    private void EndWork(string path) { ConversionQueue.Clean(path); _work.Release(); }
    private string Tenant(Guid tenant) => Path.Combine(_root, tenant.ToString("N"));
    private string Folder(Guid tenant, Guid id) => Path.Combine(Tenant(tenant), id.ToString("N"));
    private string Index(Guid tenant, Guid id) => Path.Combine(Folder(tenant, id), "versions.json");
    private string Blob(ArchiveDocument doc, string digest) => Path.Combine(Folder(doc.Tenant, doc.Id), $"{digest}.snapshot");
    private static bool IsDigest(string digest) => digest is { Length: 64 } && digest.All(Uri.IsHexDigit);
    internal static Guid NewDocumentId(ServicePrincipal caller, Guid key)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes($"{caller.TenantId:N}/{caller.SubjectId:N}/{key:N}")).AsSpan(0, 16));

    internal static JobFailure Invalid(string message) => Error(400, "INVALID_ARGUMENT", message, "检查请求参数。");
    private static JobFailure Missing() => Error(404, "DOCUMENT_NOT_FOUND", "找不到该文档。", "检查文档和访问权限。");
    private static JobFailure Conflict() => Error(409, "IDEMPOTENCY_CONFLICT", "同一幂等键已关联其他请求。", "为新请求分配独立幂等键。");
    private static JobFailure Limit(string message) => Error(507, "STORAGE_QUOTA", message, "请管理员检查存储配额。");
    private static JobFailure Error(int status, string code, string message, string action, bool retryable = false)
        => new(status, WorksSdk.Diagnostic(code, "documents", message, action, retryable));

    internal sealed record ArchiveDocument(Guid Id, Guid Tenant, Guid Owner, string Name, DocumentKind Kind,
        ImmutableArray<CompatibilityNotice> Compatibility, ImmutableArray<ArchiveVersion> Versions, ImmutableDictionary<Guid, RemoteShare> Shares)
    {
        private readonly ImmutableDictionary<Guid, ArchiveLink> _links = ImmutableDictionary<Guid, ArchiveLink>.Empty;
        private readonly ImmutableDictionary<Guid, RemoteLinkDelegation> _linkDelegations = ImmutableDictionary<Guid, RemoteLinkDelegation>.Empty;
        private readonly ImmutableArray<ArchiveInboxEvent> _inboxEvents = [];
        private readonly ImmutableArray<ArchiveReviewTask> _reviewTasks = [];
        private readonly ImmutableArray<ArchiveApproval> _approvals = [];
        private readonly ImmutableArray<Guid> _sharedConflictNoticeIds = [];

        public ImmutableDictionary<Guid, ArchiveLink> Links
        {
            get => _links;
            init => _links = value ?? ImmutableDictionary<Guid, ArchiveLink>.Empty;
        }

        public ImmutableDictionary<Guid, RemoteLinkDelegation> LinkDelegations
        {
            get => _linkDelegations;
            init => _linkDelegations = value ?? ImmutableDictionary<Guid, RemoteLinkDelegation>.Empty;
        }

        public ImmutableArray<ArchiveInboxEvent> InboxEvents
        {
            get => _inboxEvents;
            init => _inboxEvents = value.IsDefault ? [] : value;
        }

        public ImmutableArray<ArchiveReviewTask> ReviewTasks
        {
            get => _reviewTasks;
            init => _reviewTasks = value.IsDefault ? [] : value;
        }

        public ImmutableArray<ArchiveApproval> Approvals
        {
            get => _approvals;
            init => _approvals = value.IsDefault ? [] : value;
        }

        public ImmutableArray<Guid> SharedConflictNoticeIds
        {
            get => _sharedConflictNoticeIds;
            init => _sharedConflictNoticeIds = value.IsDefault ? [] : value;
        }

        [JsonIgnore]
        public RemoteDocumentVersion Current => Versions[^1].Public;
    }

    internal sealed record ArchiveVersion(RemoteDocumentVersion Public, Guid Key, string Signature);
}
