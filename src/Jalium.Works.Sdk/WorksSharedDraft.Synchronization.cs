using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public sealed record SharedSynchronizationResult(RemoteDocumentVersion Version, bool Submitted, bool UndoHistoryTrimmed = false);

// Null defers adoption while the host is editing. False means the document changed during preparation.
internal delegate Task<bool?> SharedSnapshotAdoption(Func<bool> apply, CancellationToken token);

public sealed partial class WorksSharedDraft
{
    /// <summary>Publishes a staged edit or advances a clean working session to the current authorized revision.</summary>
    public Task<SharedSynchronizationResult?> SynchronizeAsync(WorksSharedDocumentSession connection, DocumentSession working,
        CancellationToken token = default) => SynchronizeAsync(connection, working, adoption: null, token);

    internal async Task<SharedSynchronizationResult?> SynchronizeAsync(WorksSharedDocumentSession connection, DocumentSession working,
        SharedSnapshotAdoption? adoption, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            RequireConnection(connection, working);
            if (HasConflict) return null;
            if (working.IsDirty || _state.Pending is not null)
            {
                var submitted = await SubmitCoreAsync(connection, working, adoption, token).ConfigureAwait(false);
                return submitted is null ? null : new(submitted, Submitted: true);
            }

            var expected = working.Snapshot;
            var latest = await RequireCurrentEditGrantAsync(connection, token).ConfigureAwait(false);
            var version = latest.Version;
            if (version.Revision <= _state.BaseRevision) return null;
            using var content = new MemoryStream();
            try { await connection.DownloadEditingSnapshotAsync(version.Revision, content, token).ConfigureAwait(false); }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "REVISION_CONFLICT")
            {
                // A newer commit passed this read. The next sync observes its revision.
                return null;
            }

            var accepted = await ReadSnapshotAsync(content, token).ConfigureAwait(false);
            var update = await Task.Run(() => working.PrepareSharedHeadUpdate(expected, accepted, token), token).ConfigureAwait(false);
            if (update is null || await ApplySnapshotAsync(update.Apply, adoption, token).ConfigureAwait(false) != true)
                return null;
            _state = _state with { BaseRevision = version.Revision };
            RemoveCheckpoint();
            return new(version, Submitted: false, update.HistoryTrimmed);
        }
        finally { _gate.Release(); }
    }

    private void RequireConnection(WorksSharedDocumentSession connection, DocumentSession working)
    {
        CheckWorking(working);
        if (!MatchesDocument(connection) || !Matches(connection) && !(_legacyOnline && connection.DraftScope is null))
            throw new InvalidOperationException("请使用此草稿原来的共享链接和账户。");
    }

    private async Task<RemoteSharedDocument> RequireCurrentEditGrantAsync(WorksSharedDocumentSession connection, CancellationToken token)
    {
        var authorized = await connection.GetAsync(token).ConfigureAwait(false);
        if (authorized.DocumentId != DocumentId || authorized.Kind != _state.Kind || authorized.Access != RemoteLinkAccess.Edit ||
            authorized.Version.ModelId != _state.ModelId)
            throw new InvalidOperationException("当前共享会话无法提交此草稿。");
        return authorized;
    }

    private static Task<bool?> ApplySnapshotAsync(Func<bool> action, SharedSnapshotAdoption? adoption, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return adoption is null ? Task.FromResult<bool?>(action()) : adoption(action, token);
    }
}
