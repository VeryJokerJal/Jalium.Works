using System.Net.Http;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal sealed class SharedDocumentStorage(HttpClient connection, WorksSharedDocumentSession session,
    Func<CancellationToken, Task<WorksSharedDocumentSession>> renew) : IDisposable
{
    private WorksSharedDocumentSession _session = session;
    private PendingSnapshot? _pending;
    internal long Revision { get; private set; } = session.Document.Version.Revision;
    internal RemoteSharedDocument Document => _session.Document;

    internal Task DownloadAsync(Stream output, CancellationToken token) => _session.DownloadEditingSnapshotAsync(Revision, output, token);

    internal async Task SaveAsync(DocumentSession document, CancellationToken token)
    {
        if (_pending is null)
        {
            if (!document.IsDirty) return;
            var snapshot = document.Snapshot;
            using var output = new MemoryStream();
            var receipt = await DocumentStore.WriteCopyAsync(document, output, DocumentFormat.Works, allowLoss: false, token);
            if (receipt.Revision != snapshot.Revision)
                throw new InvalidOperationException("文档在创建共享副本时已变化，请重新保存。");
            _pending = new(snapshot, output.ToArray(), Guid.NewGuid());
        }
        var submission = _pending;
        using var input = new MemoryStream(submission.Bytes, writable: false);
        if (_session.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(30)) _session = await renew(token);
        RemoteDocumentVersion accepted;
        try { accepted = await _session.SubmitEditingSnapshotAsync(input, Revision, submission.Key, token); }
        catch (WorksSdkException error) when (error.Diagnostic.Code is "SHARE_SESSION_REQUIRED" or "SHARE_SESSION_EXPIRED")
        {
            _session = await renew(token);
            input.Position = 0;
            accepted = await _session.SubmitEditingSnapshotAsync(input, Revision, submission.Key, token);
        }
        Revision = accepted.Revision;
        _pending = null;
        document.AcknowledgeStoredSnapshot(submission.Snapshot);
    }

    public void Dispose()
    {
        _pending = null;
        connection.Dispose();
    }

    private sealed record PendingSnapshot(DocumentSnapshot Snapshot, byte[] Bytes, Guid Key);
}
