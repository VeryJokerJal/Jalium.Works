using System.Net.Http;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class SharedDocumentConnection(HttpClient client, WorksSharedDocumentSession session,
    Func<CancellationToken, Task<WorksSharedDocumentSession>> renew) : IDisposable
{
    private readonly SemaphoreSlim _renewing = new(1);
    private WorksSharedDocumentSession _session = session;

    internal WorksSharedDocumentSession Session => Volatile.Read(ref _session);

    internal Task<WorksSharedDocumentSession> AuthorizeAsync(CancellationToken token)
    {
        var current = Session;
        return current.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(30)
            ? RefreshAsync(current, token) : Task.FromResult(current);
    }

    internal Task RenewAsync(CancellationToken token) => RefreshAsync(Session, token);

    internal async Task<T> UseAsync<T>(Func<WorksSharedDocumentSession, CancellationToken, Task<T>> action, CancellationToken token)
    {
        var current = await AuthorizeAsync(token).ConfigureAwait(false);
        try { return await action(current, token).ConfigureAwait(false); }
        catch (WorksSdkException error) when (error.Diagnostic.Code is "SHARE_SESSION_EXPIRED" or "SHARE_SESSION_REQUIRED")
        {
            return await action(await RefreshAsync(current, token).ConfigureAwait(false), token).ConfigureAwait(false);
        }
    }

    private async Task<WorksSharedDocumentSession> RefreshAsync(WorksSharedDocumentSession previous, CancellationToken token)
    {
        await _renewing.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(previous, Session))
                Volatile.Write(ref _session, await renew(token).ConfigureAwait(false));
            return Session;
        }
        finally { _renewing.Release(); }
    }

    public void Dispose() => client.Dispose();
}

internal sealed class SharedDocumentStorage(WorksSharedDraft draft, SharedDocumentConnection? connection = null) : IDisposable
{
    private SharedDocumentConnection? _connection = connection;
    private Failure _failure;
    private int _transfers;
    internal bool AutomaticSynchronization { get; set; }
    internal bool IsTransferring => _transfers != 0;

    internal WorksSharedDraft Draft { get; } = draft;
    internal bool IsConnected => _connection is not null;
    internal SharedDocumentConnection? Connection => _connection;
    internal bool HasChanges(DocumentSession working) => working.IsDirty || Draft.HasPendingSubmission;
    internal bool DiscardOnClose { get; set; }
    internal long? CloseRevision { get; set; }
    internal bool NeedsAttention => !IsConnected || Draft.HasConflict || _failure != Failure.None;
    internal bool CanAct(DocumentSession working) => HasChanges(working) && !Draft.HasConflict &&
        (IsConnected || Draft.CanReconnect);

    internal string Status(DocumentSession working)
    {
        bool stored = Draft.StoredWorkingRevision == working.Snapshot.Revision && File.Exists(Draft.Path);
        if (IsTransferring) return "正在同步到文件空间…";
        if (_failure == Failure.LocalWrite) return "本地保存失败";
        if (Draft.HasConflict || _failure == Failure.Conflict)
            return stored ? "修订冲突 · 已保存本地草稿" : "修订冲突 · 新修改尚未保存";
        if (_failure == Failure.PresentationLocked)
            return stored ? "协作者正在提交结构修改 · 已保存本地草稿" : "协作者正在提交结构修改 · 有未保存的修改";
        if (_failure == Failure.Access)
            return stored ? "共享链接不可用 · 已保存本地草稿" : "共享链接不可用 · 有未保存的修改";
        if (!IsConnected && !Draft.CanReconnect)
            return stored ? "本地草稿已保存 · 可另存为" : "本地草稿有未保存的修改";
        if (!IsConnected || _failure == Failure.Connection)
            return stored ? "离线待同步 · 已保存本地草稿" : "离线待同步 · 有未保存的修改";
        if (_failure == Failure.Submission) return stored ? "同步失败 · 已保存本地草稿" : "同步失败 · 有未保存的修改";
        return HasChanges(working)
            ? stored ? "待提交到文件空间 · 已保存本地草稿" : "待提交到文件空间"
            : $"文件空间已保存 · 修订 {Draft.BaseRevision}";
    }

    internal void Connect(SharedDocumentConnection connection)
    {
        if (!Draft.Matches(connection.Session))
            throw new InvalidOperationException("请用原共享链接和原账户重新连接。");
        _connection?.Dispose();
        _connection = connection;
        if (_failure != Failure.LocalWrite) _failure = Failure.None;
    }

    internal async Task CheckpointAsync(DocumentSession working, CancellationToken token)
    {
        try
        {
            await Draft.CheckpointAsync(working, token);
            if (_failure == Failure.LocalWrite) _failure = Failure.None;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _failure = Failure.LocalWrite;
            throw;
        }
    }

    internal Task<RemoteDocumentVersion?> SaveAsync(DocumentSession working, Action refreshStatus, CancellationToken token) =>
        TransferAsync(working, (session, cancellation) => Draft.SubmitAsync(session, working, cancellation), refreshStatus, token);

    internal Task<SharedSynchronizationResult?> SynchronizeAsync(DocumentSession working, SharedSnapshotAdoption adoption,
        Action refreshStatus, CancellationToken token) =>
        TransferAsync(working, (session, cancellation) => Draft.SynchronizeAsync(session, working, adoption, cancellation), refreshStatus, token);

    private async Task<T> TransferAsync<T>(DocumentSession working, Func<WorksSharedDocumentSession, CancellationToken, Task<T>> transfer,
        Action refreshStatus, CancellationToken token)
    {
        if (_connection is not { } connection) throw new InvalidOperationException("请先重新连接此共享文档。");
        _transfers++;
        _failure = Failure.None;
        refreshStatus();
        try
        {
            if (HasChanges(working) && (Draft.StoredWorkingRevision != working.Snapshot.Revision || !File.Exists(Draft.Path)))
                await CheckpointAsync(working, token);
            return await connection.UseAsync(transfer, token);
        }
        catch (WorksSdkException error)
        {
            _failure = error.Diagnostic.Code switch
            {
                "REVISION_CONFLICT" => Failure.Conflict,
                "PRESENTATION_LOCKED" or "PRESENTATION_LOCK_LIMIT" => Failure.PresentationLocked,
                "SHARE_UNAVAILABLE" or "SHARE_PERMISSION_DENIED" or "SHARE_AUTH_REQUIRED" => Failure.Access,
                _ when error.Diagnostic.Retryable => Failure.Connection,
                _ => Failure.Submission
            };
            if (_failure == Failure.Access && ReferenceEquals(_connection, connection))
            {
                _connection?.Dispose();
                _connection = null;
            }
            throw;
        }
        catch (Exception error) when (error is (HttpRequestException or OperationCanceledException) && !token.IsCancellationRequested)
        {
            _failure = Failure.Connection;
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _failure = Failure.LocalWrite;
            throw;
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
        {
            if (_failure != Failure.LocalWrite) _failure = Failure.Submission;
            throw;
        }
        finally
        {
            _transfers--;
            refreshStatus();
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        Draft.Dispose();
    }

    private enum Failure { None, LocalWrite, Connection, Conflict, Access, Submission, PresentationLocked }
}
