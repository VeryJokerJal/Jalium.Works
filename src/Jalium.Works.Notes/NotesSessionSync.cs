using System.Collections.Immutable;

namespace Jalium.Works.Notes;

/// <summary>A review bound to one session, local edit and source file. Creating it never saves the notebook.</summary>
public sealed class NotesSyncPreview
{
    internal NotesSnapshot Basis { get; }
    internal NotesSnapshot Local { get; }
    internal NotesSnapshot Next { get; }
    internal string FileDigest { get; }
    internal bool WriteFile { get; }
    internal object SessionToken { get; }

    public long LocalRevision => Local.Revision;
    public long IncomingRevision { get; }
    public bool HasIncomingChanges => !ReferenceEquals(Next, Local);
    public ImmutableArray<NotesSyncPage> Pages { get; }
    public int ConflictCount => Pages.Count(p => p.Origin == NotesSyncOrigin.Conflict);

    internal NotesSyncPreview(object sessionToken, NotesSnapshot basis, NotesSnapshot local, long incomingRevision,
        NotesMergeResult result, string fileDigest, bool writeFile)
    {
        SessionToken = sessionToken;
        Basis = basis;
        Local = local;
        Next = result.Next;
        IncomingRevision = incomingRevision;
        Pages = result.Pages;
        FileDigest = fileDigest;
        WriteFile = writeFile;
    }
}

/// <summary>Identifies a verified backup of one specific revision. It does not retain the page contents or keys.</summary>
public sealed class NotesRecoveryCopy
{
    internal object SessionToken { get; }
    internal string Digest { get; }
    public string Path { get; }
    public long Revision { get; }

    internal NotesRecoveryCopy(object sessionToken, string path, string digest, long revision)
    {
        SessionToken = sessionToken;
        Path = path;
        Digest = digest;
        Revision = revision;
    }
}

public sealed partial class NotesSession
{
    private readonly object _syncToken = new();

    /// <summary>Compare the last saved state, this session and its current file. Approval is a separate operation.</summary>
    public Task<NotesSyncPreview> ReviewSyncAsync(CancellationToken token = default) => CompareAsync(null, token);

    /// <summary>Preview an incremental change set based on the last successfully saved state.</summary>
    public Task<NotesSyncPreview> ReviewChangesAsync(ReadOnlyMemory<byte> changes, CancellationToken token = default) =>
        CompareAsync(changes, token);

    private async Task<NotesSyncPreview> CompareAsync(ReadOnlyMemory<byte>? changes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string previousDigest;
        NotesSnapshot local, basis;
        string path = Path ?? throw new InvalidOperationException("请先打开本地笔记文件。");
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_exclusiveUpdate) throw new NotesConflictException("正在更新工作区，请稍后再试。");
            if (_saved is null || _fingerprint is null)
                throw new NotesConflictException("没有共同的起始版本。请将本机笔记保存为独立副本。");
            local = _snapshot;
            basis = _saved;
            previousDigest = _fingerprint;
        }

        string nextDigest;
        NotesSnapshot incoming;
        if (changes is { } bytes)
        {
            incoming = await Task.Run(() => NotesSdk.ApplyChanges(basis, bytes), token).ConfigureAwait(false);
            nextDigest = previousDigest;
        }
        else
        {
            using var other = await NotesStore.OpenAsync(path, false, token).ConfigureAwait(false);
            nextDigest = other._fingerprint!;
            if (nextDigest == previousDigest)
                return new(_syncToken, basis, local, basis.Revision, new(local, []), nextDigest, false);
            incoming = other.Snapshot;
        }
        var result = await Task.Run(() => NotesMerge.Compare(basis, local, incoming, token), token).ConfigureAwait(false);
        return new(_syncToken, basis, local, incoming.Revision, result, nextDigest,
            changes.HasValue || !ReferenceEquals(result.Next, incoming));
    }

    /// <summary>Revalidates the exact preview, then adopts the external file or atomically saves the merged notebook.</summary>
    public async Task<NotesSnapshot> AcceptSyncAsync(NotesSyncPreview preview, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!ReferenceEquals(preview.SessionToken, _syncToken)) throw new NotesConflictException("请在当前会话中重新检查更改。");
        await _saveGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                if (!ReferenceEquals(preview.Local, _snapshot) || !ReferenceEquals(preview.Basis, _saved))
                    throw new NotesConflictException("预览后本机笔记已改变。请重新检查更改。");
                _exclusiveUpdate = true;
            }
            string digest = preview.FileDigest;
            if (preview.WriteFile)
                digest = await NotesStore.WriteAsync(Path!, preview.Next, digest, token).ConfigureAwait(false);
            else
                await NotesStore.VerifyAsync(Path!, digest, token).ConfigureAwait(false);
            lock (_gate)
            {
                ThrowIfDisposed();
                if (!preview.HasIncomingChanges) return _snapshot;
                _fingerprint = digest;
                _saved = _snapshot = preview.Next;
            }
        }
        finally
        {
            lock (_gate) _exclusiveUpdate = false;
            _saveGate.Release();
        }
        Changed?.Invoke(this, preview.Next);
        return preview.Next;
    }

    /// <summary>Save to a new file with all protected sections sealed. The original file and pending edits stay untouched.</summary>
    public async Task<NotesRecoveryCopy> SaveRecoveryCopyAsync(string path, CancellationToken token = default)
    {
        await _saveGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var stored = await Task.Run(() =>
            {
                lock (_gate)
                {
                    ThrowIfDisposed();
                    return SealOpenSections(_snapshot, token);
                }
            }, token).ConfigureAwait(false);
            string fullPath = System.IO.Path.GetFullPath(path);
            string digest = await NotesStore.WriteAsync(fullPath, stored, null, token).ConfigureAwait(false);
            return new(_syncToken, fullPath, digest, stored.Revision);
        }
        finally { _saveGate.Release(); }
    }

    /// <summary>Open the current on-disk workspace after verifying that this revision is safe in a separate copy.
    /// The caller decides whether to switch to the returned session. The original session is not modified.</summary>
    public async Task<NotesSession> ReopenAfterRecoveryAsync(NotesRecoveryCopy copy, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        string path = Path ?? throw new InvalidOperationException("当前会话没有原文件。");
        if (!ReferenceEquals(copy.SessionToken, _syncToken) || copy.Revision != Snapshot.Revision)
            throw new NotesConflictException("本机版本与副本不同，请重新保存副本。");
        await NotesStore.VerifyAsync(copy.Path, copy.Digest, token).ConfigureAwait(false);
        var reopened = await NotesSdk.OpenAsync(path, token).ConfigureAwait(false);
        try
        {
            if (copy.Revision != Snapshot.Revision)
                throw new NotesConflictException("本机笔记已改变，请重新保存副本。");
            return reopened;
        }
        catch { reopened.Dispose(); throw; }
    }
}
