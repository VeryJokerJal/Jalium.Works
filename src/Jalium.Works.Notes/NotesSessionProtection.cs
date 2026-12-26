using System.Security.Cryptography;

namespace Jalium.Works.Notes;

public sealed partial class NotesSession
{
    private enum SectionAction { Protect, Unlock, Lock, RemovePassword }
    private readonly Dictionary<Guid, NotesSectionKey> _keys = [];
    private bool _changingProtection, _disposed;

    /// <summary>Protect and close a section. File-backed sessions replace the file before reporting success.</summary>
    public Task<NotesSnapshot> ProtectSectionAsync(Guid sectionId, long expectedRevision, string password,
        CancellationToken token = default) =>
        ChangeSectionAsync(sectionId, expectedRevision, SectionAction.Protect, password, token);

    /// <summary>Open the section for this session only. Saving still encrypts it.</summary>
    public Task<NotesSnapshot> UnlockSectionAsync(Guid sectionId, long expectedRevision, string password,
        CancellationToken token = default) =>
        ChangeSectionAsync(sectionId, expectedRevision, SectionAction.Unlock, password, token);

    public Task<NotesSnapshot> LockSectionAsync(Guid sectionId, long expectedRevision, CancellationToken token = default) =>
        ChangeSectionAsync(sectionId, expectedRevision, SectionAction.Lock, null, token);

    /// <summary>Checks the password again and stores this section in plaintext from this point on.</summary>
    public Task<NotesSnapshot> RemoveSectionPasswordAsync(Guid sectionId, long expectedRevision, string password,
        CancellationToken token = default) =>
        ChangeSectionAsync(sectionId, expectedRevision, SectionAction.RemovePassword, password, token);

    private async Task<NotesSnapshot> ChangeSectionAsync(Guid sectionId, long revision, SectionAction action,
        string? password, CancellationToken token)
    {
        await _saveGate.WaitAsync(token).ConfigureAwait(false);
        NotesSnapshot before, next;
        NotesSectionKey? newKey = null, currentKey = null;
        try
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                before = _snapshot;
                if (revision != before.Revision) throw new NotesConflictException("笔记已更改，请重新检查分区。");
                if (!before.Nodes.Any(n => n.Id == sectionId && n.Kind == NotesNodeKind.Section))
                    throw new ArgumentException("笔记分区不存在。", nameof(sectionId));
                currentKey = _keys.GetValueOrDefault(sectionId)?.Copy();
                _changingProtection = true;
            }
            next = await Task.Run(() =>
            {
                var envelope = before.LockedSections.FirstOrDefault(s => s.SectionId == sectionId);
                NotesSnapshot updated;
                switch (action)
                {
                    case SectionAction.Protect when envelope is null && currentKey is null:
                        var prepared = before with { UnlockedSections = before.UnlockedSections.Add(sectionId) };
                        NotesValidation.Validate(prepared);
                        newKey = NotesProtection.Derive(password, null);
                        updated = NotesProtection.Seal(prepared, sectionId, newKey, token);
                        break;
                    case SectionAction.Unlock when envelope is not null:
                        newKey = NotesProtection.Derive(password, envelope.Salt);
                        updated = NotesProtection.Open(before, envelope, newKey, token);
                        break;
                    case SectionAction.Lock when currentKey is not null:
                        updated = NotesProtection.Seal(before, sectionId, currentKey, token);
                        break;
                    case SectionAction.RemovePassword when envelope is not null || currentKey is not null:
                        newKey = NotesProtection.Derive(password, envelope?.Salt ?? currentKey!.Salt);
                        if (currentKey is not null && !CryptographicOperations.FixedTimeEquals(newKey.Bytes, currentKey.Bytes))
                            throw new UnauthorizedAccessException("密码不正确。");
                        var opened = envelope is null ? before : NotesProtection.Open(before, envelope, newKey, token);
                        updated = opened with { UnlockedSections = opened.UnlockedSections.Remove(sectionId) };
                        break;
                    default:
                        throw new InvalidOperationException("此分区的保护状态不允许当前操作。");
                }
                token.ThrowIfCancellationRequested();
                updated = updated with { Revision = checked(before.Revision + 1) };
                NotesValidation.Validate(updated);
                return updated;
            }, token).ConfigureAwait(false);

            string? saved = null;
            if (action != SectionAction.Unlock && Path is { } path)
            {
                NotesSnapshot stored;
                lock (_gate)
                {
                    ThrowIfDisposed();
                    stored = SealOpenSections(next, token);
                }
                saved = await NotesStore.WriteAsync(path, stored, _fingerprint, token).ConfigureAwait(false);
            }
            else token.ThrowIfCancellationRequested();

            lock (_gate)
            {
                ThrowIfDisposed();
                if (_keys.Remove(sectionId, out var old)) old.Dispose();
                if (action == SectionAction.Unlock)
                {
                    _keys.Add(sectionId, newKey!);
                    newKey = null;
                    if (ReferenceEquals(_saved, before)) _saved = next;
                }
                if (saved is not null)
                {
                    _fingerprint = saved;
                    _saved = next;
                }
                _snapshot = next;
            }
        }
        finally
        {
            currentKey?.Dispose();
            newKey?.Dispose();
            lock (_gate) _changingProtection = false;
            _saveGate.Release();
        }
        Changed?.Invoke(this, next);
        return next;
    }

    // Called with the session gate held. No plaintext snapshot can reach the store while a section is open.
    private NotesSnapshot SealOpenSections(NotesSnapshot snapshot, CancellationToken token)
    {
        if (snapshot.UnlockedSections.IsEmpty) return snapshot;
        var stored = snapshot;
        foreach (var section in snapshot.UnlockedSections)
        {
            if (!_keys.TryGetValue(section, out var key))
                throw new InvalidOperationException("无法取得当前会话的分区密钥。");
            stored = NotesProtection.Seal(stored, section, key, token);
        }
        NotesValidation.Validate(stored);
        return stored;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var secret in _keys.Values) secret.Dispose();
            _keys.Clear();
            _snapshot = NotesSdk.CreateSnapshot();
            _saved = null;
            Changed = null;
        }
    }
}
