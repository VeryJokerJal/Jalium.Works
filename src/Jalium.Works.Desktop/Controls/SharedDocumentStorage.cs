using System.Net.Http;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class SharedDocumentConnection(HttpClient client, WorksSharedDocumentSession session,
    Func<CancellationToken, Task<WorksSharedDocumentSession>> renew) : IDisposable
{
    internal WorksSharedDocumentSession Session { get; private set; } = session;

    internal async Task<WorksSharedDocumentSession> AuthorizeAsync(CancellationToken token)
    {
        if (Session.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(30)) await RenewAsync(token);
        return Session;
    }

    internal async Task RenewAsync(CancellationToken token) => Session = await renew(token);

    public void Dispose() => client.Dispose();
}

internal sealed class SharedDocumentStorage(WorksSharedDraft draft, SharedDocumentConnection? connection = null) : IDisposable
{
    private SharedDocumentConnection? _connection = connection;
    private Failure _failure;
    private bool _syncing;

    internal WorksSharedDraft Draft { get; } = draft;
    internal bool IsConnected => _connection is not null;
    internal bool HasChanges(DocumentSession working) => working.IsDirty || Draft.HasPendingSubmission;
    internal bool DiscardOnClose { get; set; }
    internal long? CloseRevision { get; set; }
    internal bool NeedsAttention => !IsConnected || Draft.HasConflict || _failure != Failure.None;
    internal bool CanAct(DocumentSession working) => HasChanges(working) && !Draft.HasConflict &&
        (IsConnected || Draft.CanReconnect);

    internal string Status(DocumentSession working)
    {
        bool stored = Draft.StoredWorkingRevision == working.Snapshot.Revision && File.Exists(Draft.Path);
        if (_syncing) return "正在同步到文件空间…";
        if (_failure == Failure.LocalWrite) return "本地保存失败";
        if (Draft.HasConflict || _failure == Failure.Conflict)
            return stored ? "修订冲突 · 已保存本地草稿" : "修订冲突 · 新修改尚未保存";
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

    internal async Task<RemoteDocumentVersion?> SaveAsync(DocumentSession working, Action refreshStatus, CancellationToken token)
    {
        if (_connection is not { } connection) throw new InvalidOperationException("请先重新连接此共享文档。");
        _syncing = true;
        _failure = Failure.None;
        refreshStatus();
        try
        {
            if (Draft.StoredWorkingRevision != working.Snapshot.Revision || !File.Exists(Draft.Path))
                await CheckpointAsync(working, token);
            var authorized = await connection.AuthorizeAsync(token);
            try { return await Draft.SubmitAsync(authorized, working, token); }
            catch (WorksSdkException error) when (error.Diagnostic.Code is "SHARE_SESSION_REQUIRED" or "SHARE_SESSION_EXPIRED")
            {
                await connection.RenewAsync(token);
                return await Draft.SubmitAsync(connection.Session, working, token);
            }
        }
        catch (WorksSdkException error)
        {
            _failure = error.Diagnostic.Code switch
            {
                "REVISION_CONFLICT" => Failure.Conflict,
                "SHARE_UNAVAILABLE" or "SHARE_PERMISSION_DENIED" or "SHARE_AUTH_REQUIRED" => Failure.Access,
                _ when error.Diagnostic.Retryable => Failure.Connection,
                _ => Failure.Submission
            };
            if (_failure == Failure.Access)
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
            _syncing = false;
            refreshStatus();
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        Draft.Dispose();
    }

    private enum Failure { None, LocalWrite, Connection, Conflict, Access, Submission }
}
