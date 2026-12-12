using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public sealed partial class WorksSharedDocumentSession
{
    /// <summary>Downloads the authorized editing snapshot, preserving model and object IDs for a shared draft.</summary>
    public async Task<WorksSession> OpenEditingSessionAsync(CancellationToken cancellationToken = default)
    {
        if (Document.Access != RemoteLinkAccess.Edit || Document.Kind == DocumentKind.Pdf)
            throw WorksObjectSnapshot.Denied("此共享链接不允许打开可编辑对象。");
        using var input = new MemoryStream();
        await DownloadEditingSnapshotAsync(Document.Version.Revision, input, cancellationToken).ConfigureAwait(false);
        input.Position = 0;
        var session = await WorksSdk.OpenAsync(input, new WorksOpenOptions("shared.jwork"), cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (session.DocumentId != Document.Version.ModelId || session.Kind != Document.Kind || session.State != WorksSessionState.Ready)
                throw WorksSdk.Error("SHARED_SNAPSHOT_MISMATCH", "objects", "编辑快照与共享文档不一致。", "重新打开授权链接。");
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

public sealed partial class WorksSharedDraft
{
    /// <summary>Synchronizes SDK and editor changes by the same staged submission and merge path as desktop.</summary>
    public Task<SharedSynchronizationResult?> SynchronizeAsync(WorksSharedDocumentSession connection, WorksSession working,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(working);
        return working.RunEditorOperationAsync((engine, token) => SynchronizeAsync(connection, engine, token), cancellationToken);
    }
}
