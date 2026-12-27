using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public enum WorksSourceKind { Picture, WorkbookLink, DataConnection, RichValue }
public enum WorksSourceScope { File, Folder, NetworkShare, Web, Database, Resolver }
public enum WorksSourceStatus { AwaitingApproval, Reading, Completed, Denied, Canceled, Superseded, Failed }

/// <summary>A single read, with no source path, credentials, query text, payload or exception retained.</summary>
public sealed record WorksSourceRecord(Guid RequestId, Guid DocumentId, long Revision, Guid ObjectId,
    WorksSourceKind Kind, WorksSourceScope Scope, string? Origin, bool ExplicitBinding,
    WorksSourceStatus Status, DateTimeOffset RequestedAt, DateTimeOffset? FinishedAt = null)
{
    public DateTimeOffset? ApprovedAt { get; init; }
}

/// <summary>One request for one object and revision. Location is for review only and excludes web query strings.</summary>
public sealed class WorksSourceRequest
{
    internal WorksSourceRequest(WorksSourceRecord record, string? location)
        => (Record, Location) = (record, location);

    public WorksSourceRecord Record { get; }
    public string? Location { get; }
    public override string ToString() => $"{Record.Kind} / {Record.Scope} / {Record.RequestId:N}";
}

/// <summary>A per-document gate and bounded, in-memory activity log. No approval is reused on a later read.</summary>
public sealed class WorksSourceAccess
{
    private static readonly ConditionalWeakTable<DocumentSession, WorksSourceAccess> Sessions = new();
    private readonly object _gate = new();
    private readonly List<WorksSourceRecord> _records = [];
    private readonly Dictionary<Guid, CancellationTokenSource> _inFlight = [];
    private Func<WorksSourceRequest, CancellationToken, ValueTask<bool>>? _authorize;
    private long _generation;
    private const int HistoryLimit = 64;
    internal event Action? Changed;

    private WorksSourceAccess() { }
    internal static WorksSourceAccess For(DocumentSession session) => Sessions.GetValue(session, static _ => new());

    /// <summary>
    /// Optional host policy for each attempt. Without a policy, document-supplied picture links require
    /// interactive consent. A file selected by the user or a binding explicitly supplied by the host is
    /// already scoped to the requested operation. Replacing the policy revokes outstanding requests.
    /// </summary>
    public Func<WorksSourceRequest, CancellationToken, ValueTask<bool>>? AuthorizeAsync
    {
        get { lock (_gate) return _authorize; }
        set
        {
            CancellationTokenSource[] revoke;
            lock (_gate)
            {
                _authorize = value;
                _generation++;
                revoke = [.. _inFlight.Values];
            }
            foreach (var source in revoke) RequestCancellation(source);
        }
    }

    /// <summary>Most recent requests first, including outstanding approvals and reads.</summary>
    public ImmutableArray<WorksSourceRecord> GetHistory()
    {
        lock (_gate) return [.. _records];
    }

    public bool Cancel(Guid requestId)
    {
        CancellationTokenSource? source;
        lock (_gate) _inFlight.TryGetValue(requestId, out source);
        return source is not null && RequestCancellation(source);
    }

    private static bool RequestCancellation(CancellationTokenSource source)
    {
        try { source.Cancel(); return true; }
        catch (ObjectDisposedException) { return false; }
        catch (AggregateException) { return source.IsCancellationRequested; }
    }

    internal static Task<T> ReadAsync<T>(DocumentSession session, DocumentSnapshot snapshot, Guid objectId,
        WorksSourceKind kind, SourceTarget target, Func<CancellationToken, Task<T>> read, CancellationToken token,
        bool explicitBinding = true, Func<WorksSourceRequest, CancellationToken, ValueTask<bool>>? confirm = null) =>
        For(session).ReadCoreAsync(session, snapshot, objectId, kind, target, read, token, explicitBinding, confirm);

    private async Task<T> ReadCoreAsync<T>(DocumentSession session, DocumentSnapshot snapshot, Guid objectId,
        WorksSourceKind kind, SourceTarget target, Func<CancellationToken, Task<T>> read, CancellationToken token,
        bool explicitBinding, Func<WorksSourceRequest, CancellationToken, ValueTask<bool>>? confirm)
    {
        token.ThrowIfCancellationRequested();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = operation.Token;
        var record = new WorksSourceRecord(Guid.NewGuid(), snapshot.Document.Id, snapshot.Revision, objectId,
            kind, target.Scope, target.Origin, explicitBinding, WorksSourceStatus.AwaitingApproval, DateTimeOffset.UtcNow);
        Func<WorksSourceRequest, CancellationToken, ValueTask<bool>>? policy;
        long generation;
        lock (_gate)
        {
            if (_inFlight.Count >= 8)
                throw WorksSdk.Error("SOURCE_BUSY", "source", "已有多项来源读取正在进行。", "完成或取消其他读取后重试。", retryable: true);
            if (_records.Count >= HistoryLimit)
                _records.RemoveAt(_records.FindLastIndex(static row => row.FinishedAt is not null));
            _inFlight.Add(record.RequestId, operation);
            _records.Insert(0, record);
            policy = _authorize;
            generation = _generation;
        }

        var status = WorksSourceStatus.Failed;
        try
        {
            Changed?.Invoke();
            CheckCurrent();
            var request = new WorksSourceRequest(record, target.Location);
            if (session.IsReadOnly || (!explicitBinding && policy is null && confirm is null)) Deny();
            if (policy is not null)
            {
                bool approved;
                try { approved = await policy(request, ct).AsTask().WaitAsync(ct).ConfigureAwait(confirm is not null); }
                catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
                {
                    throw WorksSdk.Error("SOURCE_POLICY_FAILED", "source", "无法确认此来源的读取权限。", "请检查宿主的来源策略后重试。");
                }
                CheckCurrent();
                if (!approved) Deny();
            }
            if (confirm is not null)
            {
                bool approved = await confirm(request, ct).AsTask().WaitAsync(ct);
                CheckCurrent();
                if (!approved) Deny();
            }
            record = record with { ApprovedAt = DateTimeOffset.UtcNow };
            Publish(WorksSourceStatus.Reading, finished: false);
            CheckCurrent();
            var value = await read(ct).ConfigureAwait(false);
            CheckCurrent();
            status = WorksSourceStatus.Completed;
            return value;
        }
        catch (OperationCanceledException)
        {
            status = WorksSourceStatus.Canceled;
            throw;
        }
        finally { Publish(status, finished: true); }

        void CheckCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (generation != Interlocked.Read(ref _generation)) throw new OperationCanceledException(ct);
            var current = session.Snapshot;
            if (current.Document.Id == record.DocumentId && current.Revision == record.Revision) return;
            status = WorksSourceStatus.Superseded;
            throw WorksSdk.Error("SOURCE_REVISION_CHANGED", "source", "文档已更新，本次读取结果已失效。", "请在当前修订重新确认来源。");
        }

        void Deny()
        {
            status = WorksSourceStatus.Denied;
            throw WorksSdk.Error("SOURCE_ACCESS_DENIED", "source", "未授权读取此来源。", "核对来源和当前会话的读取权限。");
        }

        void Publish(WorksSourceStatus next, bool finished)
        {
            lock (_gate)
            {
                int index = _records.FindIndex(item => item.RequestId == record.RequestId);
                _records[index] = record with { Status = next, FinishedAt = finished ? DateTimeOffset.UtcNow : null };
                if (finished) _inFlight.Remove(record.RequestId);
            }
            Changed?.Invoke();
        }
    }
}

internal readonly record struct SourceTarget(WorksSourceScope Scope, string? Origin, string? Location)
{
    internal static SourceTarget Database => new(WorksSourceScope.Database, null, null);

    internal static SourceTarget FromFile(string path, bool folder = false)
    {
        var share = path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);
        return new(share ? WorksSourceScope.NetworkShare : folder ? WorksSourceScope.Folder : WorksSourceScope.File, null, path);
    }

    internal static SourceTarget FromLocation(string? target)
    {
        if (target is not null && Uri.TryCreate(target, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme is "https" or "http")
            {
                var origin = new UriBuilder(uri.Scheme, uri.IdnHost, uri.IsDefaultPort ? -1 : uri.Port).Uri
                    .GetLeftPart(UriPartial.Authority);
                return new(WorksSourceScope.Web, origin, origin + uri.AbsolutePath);
            }
            if (uri.IsFile)
                return uri.IsUnc || uri.Host.Length > 0 ? new(WorksSourceScope.NetworkShare, null, uri.LocalPath)
                    : FromFile(uri.LocalPath);
        }
        return new(WorksSourceScope.Resolver, null, null);
    }
}
