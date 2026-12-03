namespace Jalium.Works.Sdk;

public readonly record struct WorksDownloadProgress(long CompletedBytes, long TotalBytes);

public sealed record WorksFileDownloadResult(RemoteDocumentVersion Version, long ReusedBytes);

public sealed partial class WorksDocumentClient
{
    /// <summary>Downloads one immutable revision to a local file with checksum verification and resumable staging.</summary>
    /// <remarks>Retry the same destination to reuse an interrupted transfer. The destination becomes visible only after verification.</remarks>
    public async Task<WorksFileDownloadResult> DownloadFileAsync(Guid id, string destination, long? revision = null,
        bool overwrite = false, IProgress<WorksDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty) throw new ArgumentException("请选择要下载的文档。", nameof(id));
        if (revision < 0) throw new ArgumentOutOfRangeException(nameof(revision));
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);

        var document = await GetAsync(id, cancellationToken).ConfigureAwait(false);
        var version = document.CurrentVersion;
        if (revision is { } requested && requested != version.Revision)
        {
            if (requested > version.Revision)
                throw MissingRevision();
            var history = await ListVersionsAsync(id, after: requested - 1, limit: 1, token: cancellationToken).ConfigureAwait(false);
            if (history.Versions.IsDefaultOrEmpty || history.Versions[0].Revision != requested)
                throw MissingRevision();
            version = history.Versions[0];
        }

        long reused = await DownloadVersionToFileAsync(id, version, destination, overwrite, restoreReadOnly: true, progress, cancellationToken).ConfigureAwait(false);
        return new(version, reused);
    }

    internal WorksDocumentClient(WorksServiceTransport transport) => _transport = transport;

    private static WorksSdkException MissingRevision() =>
        WorksSdk.Error("ARTIFACT_REVISION_MISSING", "document-download", "找不到指定的文档版本。", "刷新文档版本列表后重试。");

    internal Task<long> DownloadVersionToFileAsync(Guid id, RemoteDocumentVersion version, string destination, bool overwrite,
        bool restoreReadOnly, IProgress<WorksDownloadProgress>? progress, CancellationToken token) =>
        WorksArtifactDownload.SaveAsync(_transport, () => new(HttpMethod.Get,
                FormattableString.Invariant($"{DocumentPath(id)}/versions/{version.Revision}/artifact")),
            id, version, destination, overwrite, restoreReadOnly, progress, token);
}
