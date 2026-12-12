using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed class DocumentUploadStore : BackgroundService
{
    internal const int ChunkBytes = 4 * 1024 * 1024;
    private const int MaximumUploads = 128;
    private const int MaximumAccountUploads = 8;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _bodies = new(8, 8);
    private readonly HashSet<Guid> _committing = [];
    private readonly string _root;
    private readonly ServiceConfiguration _configuration;
    private readonly DocumentArchive _documents;
    private readonly ILogger<DocumentUploadStore> _logger;

    public DocumentUploadStore(ServiceConfiguration configuration, DocumentArchive documents, ILogger<DocumentUploadStore> logger)
    {
        _configuration = configuration;
        _root = Path.Combine(configuration.Root, "document-uploads");
        _documents = documents;
        _logger = logger;
    }

    internal Task<RemoteDocumentUpload> BeginAsync(ServicePrincipal caller, RemoteBeginDocumentUpload request, CancellationToken token)
    {
        request = ValidateRequest(caller, request);
        var source = request.Source;
        var id = UploadId(caller, request.Key, request.RevisionTarget?.DocumentId);
        return Locked(async () =>
        {
            if (request.RevisionTarget is not null)
            {
                if (await _documents.ReadRevisionUploadAsync(caller, id, request, token) is { } receipt)
                {
                    if (!_committing.Contains(id)) TryRemove(id);
                    return new RemoteDocumentUpload(id, source.Bytes, source.Bytes, ChunkBytes, null)
                    { PublishedRevision = receipt, RevisionTarget = request.RevisionTarget };
                }
            }
            else if (await _documents.ReadCompletedUploadAsync(caller, id, source, token) is { } document)
            {
                if (!_committing.Contains(id)) TryRemove(id);
                return new RemoteDocumentUpload(id, source.Bytes, source.Bytes, ChunkBytes, null, document);
            }

            var now = DateTimeOffset.UtcNow;
            if (await ReadAsync(id, token) is { } existing && (existing.ExpiresAt > now || _committing.Contains(id)))
            {
                RequireOwner(existing, caller);
                RequireSamePlan(existing, request);
                return Status(existing);
            }

            Directory.CreateDirectory(_root);
            var active = await SweepAsync(now, token);
            long tenantLimit = (long)_configuration.Administration.RequireSubmission(caller, upload: true).UploadStorageMiB << 20;
            if (active.Count >= MaximumUploads ||
                active.Count(item => item.Tenant == caller.TenantId && item.Owner == caller.SubjectId) >= MaximumAccountUploads ||
                active.Sum(item => item.Source.Bytes) > _configuration.UploadStoreBytes - source.Bytes ||
                active.Where(item => item.Tenant == caller.TenantId).Sum(item => item.Source.Bytes) > tenantLimit - source.Bytes)
                throw Failure(507, "UPLOAD_QUOTA", "待上传文件已达到服务暂存配额。", "完成或放弃部分上传后再试。", retryable: true);

            var entry = new PendingDocumentUpload(id, caller.TenantId, caller.SubjectId, request.Key, Guid.NewGuid(), source, 0, now + Lifetime)
            { RevisionTarget = request.RevisionTarget };
            await WriteAsync(entry, token);
            return Status(entry);
        }, token);
    }

    internal async Task<RemoteDocumentUpload> AppendAsync(ServicePrincipal caller, Guid id, long offset, long? length,
        string digest, Stream input, CancellationToken token)
    {
        if (length is not (> 0 and <= ChunkBytes) || !ValidDigest(digest))
            throw DocumentArchive.Invalid("上传分块需要有效的长度和 SHA-256 摘要。");
        int count = (int)length.Value;
        Guid attempt = await Locked(async () =>
        {
            var entry = await RequireAsync(caller, id, token);
            ValidateOffset(entry, offset, count);
            if (entry.RevisionTarget is { } target) await _documents.CheckRevisionUploadAsync(caller, target, token);
            return entry.Attempt;
        }, token);
        if (!await _bodies.WaitAsync(0, token))
            throw Busy();

        byte[] buffer = ArrayPool<byte>.Shared.Rent(count);
        try
        {
            try { await input.ReadExactlyAsync(buffer.AsMemory(0, count), token); }
            catch (EndOfStreamException)
            { throw Failure(400, "UPLOAD_CHUNK_INCOMPLETE", "上传分块未接收完整。", "从已确认的位置继续上传。", retryable: true); }
            if (!string.Equals(digest, Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, count))), StringComparison.OrdinalIgnoreCase))
                throw Failure(422, "UPLOAD_CHUNK_INTEGRITY", "上传分块的摘要与请求不符。", "检查文件后重新发送该分块。");

            return await Locked(async () =>
            {
                var entry = await RequireAsync(caller, id, token);
                if (entry.Attempt != attempt)
                    throw Failure(409, "UPLOAD_RESTARTED", "等待分块期间上传已重新开始。", "重新打开上传后继续。", retryable: true);
                ValidateOffset(entry, offset, count);
                if (entry.RevisionTarget is { } target) await _documents.CheckRevisionUploadAsync(caller, target, token);
                await using var part = OpenPart(entry);
                part.Position = offset;
                if (offset < entry.ConfirmedBytes)
                {
                    if (!await MatchesAsync(part, buffer.AsMemory(0, count), token))
                        throw Failure(409, "UPLOAD_CHUNK_CONFLICT", "已确认的分块与重试内容不同。", "使用原始文件继续上传。");
                    return Status(entry);
                }

                await part.WriteAsync(buffer.AsMemory(0, count), token);
                part.Flush(flushToDisk: true);
                var next = entry with { ConfirmedBytes = offset + count, ExpiresAt = DateTimeOffset.UtcNow + Lifetime };
                await WriteAsync(next, token);
                return Status(next);
            }, token);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            _bodies.Release();
        }
    }

    internal async Task<RemoteDocument> CompleteAsync(ServicePrincipal caller, Guid id, CancellationToken token)
    {
        var state = await Locked<(PendingDocumentUpload? Entry, RemoteDocument? Document)>(async () =>
        {
            var pending = await ReadAsync(id, token);
            if (pending is not null) RequireOwner(pending, caller);
            if (pending?.RevisionTarget is not null)
                throw DocumentArchive.Invalid("此上传需要提交离线修订。");
            if (await _documents.ReadCompletedUploadAsync(caller, id, pending?.Source, token) is { } existing)
            {
                if (!_committing.Contains(id)) TryRemove(id);
                return (null, existing);
            }

            var entry = RequireActive(caller, pending, id);
            BeginCommit(entry);
            return (entry, null);
        }, token);
        if (state.Document is { } document) return document;
        var staged = state.Entry!;
        return await CommitStagedAsync(staged, part => _documents.CreateAsync(caller, staged.Source.Name, staged.Key, part,
            staged.Source.SourceFile, token, expectedDigest: staged.Source.Sha256));
    }

    internal async Task<RemoteRevisionUploadReceipt> CompleteRevisionAsync(ServicePrincipal caller, Guid id,
        RemoteBeginDocumentUpload request, CancellationToken token)
    {
        request = ValidateRequest(caller, request);
        if (request.RevisionTarget is not { } target || UploadId(caller, request.Key, target.DocumentId) != id)
            throw DocumentArchive.Invalid("离线修订的上传标识与提交计划不匹配。");
        var state = await Locked<(PendingDocumentUpload? Entry, RemoteRevisionUploadReceipt? Receipt)>(async () =>
        {
            if (await _documents.ReadRevisionUploadAsync(caller, id, request, token) is { } prior)
            {
                if (!_committing.Contains(id)) TryRemove(id);
                return (null, prior);
            }
            var entry = await RequireAsync(caller, id, token);
            RequireSamePlan(entry, request);
            BeginCommit(entry);
            return (entry, null);
        }, token);
        if (state.Receipt is { } receipt) return receipt;
        return await CommitStagedAsync(state.Entry!, part => _documents.CommitRevisionUploadAsync(caller, id, request, part, token));
    }

    private void BeginCommit(PendingDocumentUpload entry)
    {
        if (entry.ConfirmedBytes != entry.Source.Bytes)
            throw Failure(409, "UPLOAD_INCOMPLETE", "上传文件还有未确认的字节。", "继续上传缺失内容后再提交。", retryable: true);
        _committing.Add(entry.Id);
    }

    private async Task<T> CommitStagedAsync<T>(PendingDocumentUpload entry, Func<Stream, Task<T>> commit)
    {
        bool committed = false;
        try
        {
            await using var part = OpenPart(entry);
            var result = await commit(part);
            committed = true;
            return result;
        }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                _committing.Remove(entry.Id);
                if (committed) TryRemove(entry.Id);
            }
            finally { _gate.Release(); }
        }
    }

    internal Task<bool> CancelAsync(ServicePrincipal caller, Guid id, CancellationToken token) => Locked(async () =>
    {
        if (await ReadAsync(id, token) is not { } entry) return true;
        RequireOwner(entry, caller);
        if (_committing.Contains(id)) throw Busy();
        Remove(id);
        return true;
    }, token);

    internal Guid CancelId(ServicePrincipal caller, RemoteCancelDocumentUpload request)
    {
        if (request.Key == Guid.Empty || request.TargetDocumentId == Guid.Empty)
            throw DocumentArchive.Invalid("取消上传需要原始幂等键。");
        RequireAccount(caller, request.Account);
        return UploadId(caller, request.Key, request.TargetDocumentId);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (true)
            {
                try
                {
                    await Locked(() => SweepAsync(DateTimeOffset.UtcNow, stoppingToken), stoppingToken);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or JobFailure)
                {
                    _logger.LogWarning("Works resumable upload sweep did not complete: {ErrorKind}", error.GetType().Name);
                }
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task<PendingDocumentUpload> RequireAsync(ServicePrincipal caller, Guid id, CancellationToken token)
        => RequireActive(caller, await ReadAsync(id, token), id);

    private PendingDocumentUpload RequireActive(ServicePrincipal caller, PendingDocumentUpload? entry, Guid id)
    {
        if (entry is null) throw Missing();
        RequireOwner(entry, caller);
        if (_committing.Contains(id)) throw Busy();
        if (entry.ExpiresAt <= DateTimeOffset.UtcNow)
            throw Failure(410, "UPLOAD_EXPIRED", "暂存的上传已过期。", "从原文件重新开始上传。", retryable: true);
        return entry;
    }

    private static void RequireOwner(PendingDocumentUpload entry, ServicePrincipal caller)
    {
        if (entry.Tenant != caller.TenantId || entry.Owner != caller.SubjectId) throw Missing();
    }

    private static void RequireAccount(ServicePrincipal caller, RemoteUploadAccount? account)
    {
        if (account is not null && (account.TenantId != caller.TenantId || account.SubjectId != caller.SubjectId))
            throw Failure(403, "UPLOAD_ACCOUNT_CHANGED", "待上传文件属于另一个服务账户。", "连接原账户后再继续。");
    }

    private static void ValidateOffset(PendingDocumentUpload entry, long offset, int count)
    {
        if (offset < 0 || offset > entry.Source.Bytes - count)
            throw DocumentArchive.Invalid("分块范围超出了待上传文件。");
        if (offset > entry.ConfirmedBytes || offset < entry.ConfirmedBytes && offset + count > entry.ConfirmedBytes)
            throw Failure(409, "UPLOAD_OFFSET_MISMATCH", "分块起始位置与服务记录不一致。", "重新读取已确认的位置后继续。", retryable: true);
    }

    private FileStream OpenPart(PendingDocumentUpload entry)
    {
        var output = new FileStream(Part(entry.Id), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 65_536, FileOptions.Asynchronous);
        try
        {
            if (output.Length < entry.ConfirmedBytes)
                throw Failure(503, "UPLOAD_STATE_CORRUPT", "暂存文件短于已确认的上传。", "移除该项后从原文件重新上传。");
            if (output.Length > entry.ConfirmedBytes) output.SetLength(entry.ConfirmedBytes);
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    private static async Task<bool> MatchesAsync(FileStream part, ReadOnlyMemory<byte> expected, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(65_536, expected.Length));
        try
        {
            while (!expected.IsEmpty)
            {
                int count = Math.Min(65_536, expected.Length);
                await part.ReadExactlyAsync(buffer.AsMemory(0, count), token);
                if (!buffer.AsSpan(0, count).SequenceEqual(expected.Span[..count])) return false;
                expected = expected[count..];
            }
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal Task<(int Count, long Bytes)> ReservationsAsync(Guid tenant, CancellationToken token) => Locked(async () =>
    {
        var active = (await SweepAsync(DateTimeOffset.UtcNow, token, clean: false)).Where(item => item.Tenant == tenant).ToArray();
        return (active.Length, active.Sum(item => item.Source.Bytes));
    }, token);

    private async Task<List<PendingDocumentUpload>> SweepAsync(DateTimeOffset now, CancellationToken token, bool clean = true)
    {
        var active = new List<PendingDocumentUpload>();
        if (!Directory.Exists(_root)) return active;
        foreach (string path in Directory.EnumerateFiles(_root, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) ||
                await ReadAsync(id, token) is not { } entry) continue;
            if (entry.ExpiresAt > now || _committing.Contains(id) || clean && !TryRemove(id))
                active.Add(entry);
        }
        if (!clean) return active;
        foreach (string path in Directory.EnumerateFiles(_root, ".jalium-*.tmp"))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(path);
            if (name.StartsWith(".jalium-", StringComparison.Ordinal) && Guid.TryParseExact(name[8..], "N", out _) &&
                File.GetLastWriteTimeUtc(path) <= (now - Lifetime).UtcDateTime)
                ConversionQueue.Clean(path);
        }
        return active;
    }

    private async Task<PendingDocumentUpload?> ReadAsync(Guid id, CancellationToken token)
    {
        string path = Index(id);
        if (!File.Exists(path)) return null;
        await using var input = File.OpenRead(path);
        if (input.Length > 8192) throw new InvalidDataException("暂存上传记录超出大小限制。");
        var entry = await JsonSerializer.DeserializeAsync(input, ServiceJson.Default.PendingDocumentUpload, token);
        if (entry is null || entry.Id != id || entry.Tenant == Guid.Empty || entry.Owner == Guid.Empty ||
            entry.Key == Guid.Empty || entry.Attempt == Guid.Empty ||
            UploadId(new(entry.Tenant, entry.Owner), entry.Key, entry.RevisionTarget?.DocumentId) != id ||
            entry.RevisionTarget is { } target && !IsValidTarget(target) ||
            entry.Source is null || entry.Source.Bytes is < 1 or > ConversionQueue.MaximumInputBytes ||
            entry.ConfirmedBytes < 0 || entry.ConfirmedBytes > entry.Source.Bytes || !ValidDigest(entry.Source.Sha256))
            throw new InvalidDataException("暂存上传记录无效。");
        return entry;
    }

    private Task WriteAsync(PendingDocumentUpload entry, CancellationToken token) =>
        AtomicFile.WriteAsync(Index(entry.Id), JsonSerializer.SerializeToUtf8Bytes(entry, ServiceJson.Default.PendingDocumentUpload), overwrite: true, token);

    private void Remove(Guid id)
    {
        File.Delete(Part(id));
        File.Delete(Index(id));
    }

    private bool TryRemove(Guid id)
    {
        try { Remove(id); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Works could not clear a staged upload: {ErrorKind}", error.GetType().Name);
            return false;
        }
    }

    private async Task<T> Locked<T>(Func<Task<T>> action, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { return await action(); }
        finally { _gate.Release(); }
    }

    private static RemoteDocumentUploadSource Validate(RemoteDocumentUploadSource source)
    {
        if (source.Bytes < 1 || !ValidDigest(source.Sha256))
            throw DocumentArchive.Invalid("上传文件需要非空内容和完整 SHA-256 摘要。");
        if (source.Bytes > ConversionQueue.MaximumInputBytes)
            throw Failure(413, "RESOURCE_LIMIT", "上传文件超过 96 MB。", "拆分输入后重试。");
        if (source.SourceFile is { } original &&
            (original.LastModifiedAt.Offset != TimeSpan.Zero || original.LastModifiedAt.UtcDateTime < DateTime.FromFileTimeUtc(0)))
            throw DocumentArchive.Invalid("原始文件修改时间无效。");
        return source with { Name = DocumentArchive.ImportName(source.Name), Sha256 = source.Sha256.ToUpperInvariant() };
    }

    private static RemoteBeginDocumentUpload ValidateRequest(ServicePrincipal caller, RemoteBeginDocumentUpload request)
    {
        if (request.Key == Guid.Empty || request.Source is null)
            throw DocumentArchive.Invalid("开始上传需要文件信息和幂等键。");
        RequireAccount(caller, request.Account);
        if (request.RevisionTarget is { } target)
        {
            if (!IsValidTarget(target)) throw DocumentArchive.Invalid("离线修订需要有效的文档和基线摘要。");
            request = request with { RevisionTarget = target with { BaseSha256 = target.BaseSha256.ToUpperInvariant() } };
        }
        return request with { Source = Validate(request.Source) };
    }

    private static bool IsValidTarget(RemoteRevisionUploadTarget target) =>
        target.DocumentId != Guid.Empty && target.BaseRevision >= 0 && ValidDigest(target.BaseSha256);

    private static void RequireSamePlan(PendingDocumentUpload entry, RemoteBeginDocumentUpload request)
    {
        if (entry.Source != request.Source || entry.RevisionTarget != request.RevisionTarget)
            throw Failure(409, "IDEMPOTENCY_CONFLICT", "此上传已关联其他文件或修订基线。", "使用原上传计划，或开始新的上传。");
    }

    private static Guid UploadId(ServicePrincipal caller, Guid key, Guid? target) =>
        target is { } document ? DocumentArchive.NewRevisionUploadId(caller, key, document) : DocumentArchive.NewDocumentId(caller, key);

    private static bool ValidDigest(string? digest) => digest is { Length: 64 } && digest.All(Uri.IsHexDigit);
    private static RemoteDocumentUpload Status(PendingDocumentUpload entry) =>
        new(entry.Id, entry.ConfirmedBytes, entry.Source.Bytes, ChunkBytes, entry.ExpiresAt) { RevisionTarget = entry.RevisionTarget };
    private string Index(Guid id) => Path.Combine(_root, id.ToString("N") + ".json");
    private string Part(Guid id) => Path.Combine(_root, id.ToString("N") + ".part");

    private static JobFailure Missing() =>
        Failure(404, "UPLOAD_NOT_FOUND", "找不到该暂存上传。", "核对账户后从原文件重新开始上传。");
    private static JobFailure Busy() =>
        Failure(429, "UPLOAD_BUSY", "上传处理暂时繁忙。", "保留待上传文件，稍后继续。", retryable: true);
    private static JobFailure Failure(int status, string code, string message, string action, bool retryable = false) =>
        new(status, WorksSdk.Diagnostic(code, "document-upload", message, action, retryable));
}

internal sealed record PendingDocumentUpload(Guid Id, Guid Tenant, Guid Owner, Guid Key, Guid Attempt, RemoteDocumentUploadSource Source,
    long ConfirmedBytes, DateTimeOffset ExpiresAt)
{
    public RemoteRevisionUploadTarget? RevisionTarget { get; init; }
}
