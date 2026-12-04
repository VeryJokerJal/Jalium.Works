using System.Buffers;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public sealed partial class WorksDocumentClient
{
    private const string Uploads = Root + "/uploads";
    private const int MaximumUploadChunk = 4 * 1024 * 1024;

    public Task<RemoteDocumentUpload> BeginUploadAsync(RemoteBeginDocumentUpload request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Source);
        RequireUploadId(request.Key);
        return Post(Uploads, request, WorksProtocolJson.Default.RemoteBeginDocumentUpload,
            WorksProtocolJson.Default.RemoteDocumentUpload, cancellationToken);
    }

    /// <summary>Writes a range at the last acknowledged offset. An identical range may be retried.</summary>
    public Task<RemoteDocumentUpload> UploadChunkAsync(Guid uploadId, long offset, ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default)
    {
        RequireUploadId(uploadId);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (bytes.Length is < 1 or > MaximumUploadChunk)
            throw new ArgumentException("上传分块不能超过 4 MiB，也不能为空。", nameof(bytes));
        var request = new HttpRequestMessage(HttpMethod.Put, FormattableString.Invariant($"{UploadPath(uploadId)}/chunks/{offset}"))
        {
            Content = new ReadOnlyMemoryContent(bytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("X-Works-Chunk-Sha256", Convert.ToHexString(SHA256.HashData(bytes.Span)));
        return _transport.ReadAsync(request, WorksProtocolJson.Default.RemoteDocumentUpload, cancellationToken);
    }

    public Task<RemoteDocument> CompleteUploadAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        RequireUploadId(uploadId);
        return _transport.ReadAsync(new HttpRequestMessage(HttpMethod.Post, UploadPath(uploadId) + "/complete"),
            WorksProtocolJson.Default.RemoteDocument, cancellationToken);
    }

    /// <summary>Publishes the staged editing snapshot or retrieves its original revision receipt.</summary>
    public Task<RemoteRevisionUploadReceipt> CompleteRevisionUploadAsync(Guid uploadId, RemoteBeginDocumentUpload request,
        CancellationToken cancellationToken = default)
    {
        RequireUploadId(uploadId);
        RequireRevisionUpload(request);
        return Post(UploadPath(uploadId) + "/complete-revision", request, WorksProtocolJson.Default.RemoteBeginDocumentUpload,
            WorksProtocolJson.Default.RemoteRevisionUploadReceipt, cancellationToken);
    }

    public Task CancelUploadAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        RequireUploadId(uploadId);
        return _transport.DeleteAsync(UploadPath(uploadId), cancellationToken);
    }

    /// <summary>Discards a pending upload by its original key, even when the first response was lost.</summary>
    public Task CancelUploadAsync(RemoteCancelDocumentUpload request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireUploadId(request.Key);
        return _transport.DeleteAsync(new HttpRequestMessage(HttpMethod.Post, Uploads + "/cancel")
        {
            Content = JsonContent.Create(request, WorksProtocolJson.Default.RemoteCancelDocumentUpload)
        }, cancellationToken);
    }

    /// <summary>Captures the file identity for a pending upload without transmitting any data.</summary>
    public static async Task<RemoteDocumentUploadSource> InspectUploadFileAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var input = OpenUploadFile(path);
        return await InspectAsync(input, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Uploads a local file or resumes a previous attempt using the same key.</summary>
    public Task<WorksFileUploadResult> UploadFileAsync(string path, Guid idempotencyKey,
        IProgress<WorksUploadProgress>? progress = null, CancellationToken cancellationToken = default) =>
        UploadFileCoreAsync(path, idempotencyKey, expected: null, progress, cancellationToken);

    /// <summary>Resumes a saved upload plan after verifying that the local file has remained the same.</summary>
    public Task<WorksFileUploadResult> UploadFileAsync(string path, RemoteBeginDocumentUpload request,
        IProgress<WorksUploadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Source);
        if (request.RevisionTarget is not null)
            throw new ArgumentException("离线修订请使用 UploadRevisionFileAsync。", nameof(request));
        return UploadFileCoreAsync(path, request.Key, request, progress, cancellationToken);
    }

    /// <summary>Resumes a JWORK snapshot upload against a saved, authenticated document baseline.</summary>
    public async Task<WorksRevisionUploadResult> UploadRevisionFileAsync(string path, RemoteBeginDocumentUpload request,
        IProgress<WorksUploadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        RequireRevisionUpload(request);
        var (state, reused) = await SendUploadAsync(path, request.Key, request, progress, cancellationToken).ConfigureAwait(false);
        var receipt = state.PublishedRevision ?? await CompleteRevisionUploadAsync(state.Id, request, cancellationToken).ConfigureAwait(false);
        if (!ReceiptMatches(receipt, state.Id, request)) throw BadReceipt();
        return new(receipt, reused);
    }

    private async Task<WorksFileUploadResult> UploadFileCoreAsync(string path, Guid key, RemoteBeginDocumentUpload? expected,
        IProgress<WorksUploadProgress>? progress, CancellationToken token)
    {
        var (state, reused) = await SendUploadAsync(path, key, expected, progress, token).ConfigureAwait(false);
        var result = state.Document ?? await CompleteUploadAsync(state.Id, token).ConfigureAwait(false);
        if (result.Id != state.Id) throw BadReceipt();
        return new(result, reused);
    }

    private async Task<(RemoteDocumentUpload State, long Reused)> SendUploadAsync(string path, Guid key, RemoteBeginDocumentUpload? expected,
        IProgress<WorksUploadProgress>? progress, CancellationToken token)
    {
        RequireUploadId(key);
        FileStream? input = null;
        try
        {
            if (expected is null)
            {
                input = OpenUploadFile(path);
                expected = new(key, await InspectAsync(input, token).ConfigureAwait(false));
            }

            var state = await BeginUploadAsync(expected, token).ConfigureAwait(false);
            ValidateReceipt(state, expected, minimumOffset: 0);
            progress?.Report(new(state.ConfirmedBytes, state.TotalBytes));
            long reused = state.ConfirmedBytes;
            if (state.ConfirmedBytes < state.TotalBytes)
            {
                if (input is null)
                {
                    input = OpenUploadFile(path);
                    if (await InspectAsync(input, token).ConfigureAwait(false) != expected.Source)
                        throw WorksSdk.Error("UPLOAD_SOURCE_CHANGED", "document-upload", "原文件的内容或属性已改变。", "使用原始文件继续，或放弃这项上传后重新选择。");
                }
                state = await SendMissingUploadBytesAsync(input, state, expected, progress, token).ConfigureAwait(false);
            }
            return (state, reused);
        }
        finally
        {
            if (input is not null) await input.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<RemoteDocumentUpload> SendMissingUploadBytesAsync(FileStream input, RemoteDocumentUpload state,
        RemoteBeginDocumentUpload request, IProgress<WorksUploadProgress>? progress, CancellationToken token)
    {
        Guid id = state.Id;
        int blockSize = state.ChunkBytes;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(blockSize);
        try
        {
            while (state.ConfirmedBytes < state.TotalBytes)
            {
                long offset = state.ConfirmedBytes;
                input.Position = offset;
                int count = (int)Math.Min(blockSize, state.TotalBytes - offset);
                await input.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                state = await UploadChunkAsync(id, offset, buffer.AsMemory(0, count), token).ConfigureAwait(false);
                ValidateReceipt(state, request, offset + count);
                if (state.Id != id) throw BadReceipt();
                progress?.Report(new(state.ConfirmedBytes, state.TotalBytes));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }

        return state;
    }

    private static FileStream OpenUploadFile(string path) =>
        new(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read, 65_536, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<RemoteDocumentUploadSource> InspectAsync(FileStream input, CancellationToken token)
    {
        long length = input.Length;
        if (length is < 1 or > DocumentStore.MaximumFileBytes)
            throw WorksSdk.Error("UPLOAD_SOURCE_SIZE", "document-upload", "原文件为空或超过 96 MB。", "选择大小合适的办公文件。");
        var info = new FileInfo(input.Name);
        var attributes = new RemoteSourceFileProperties(info.LastWriteTimeUtc, info.IsReadOnly);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
        info.Refresh();
        if (info.Length != length || info.LastWriteTimeUtc != attributes.LastModifiedAt.UtcDateTime || info.IsReadOnly != attributes.IsReadOnly)
            throw WorksSdk.Error("UPLOAD_SOURCE_CHANGED", "document-upload", "读取原文件时检测到变化。", "等待文件保存完成后重试。");
        return new(info.Name.Trim(), length, hash, attributes);
    }

    private static void ValidateReceipt(RemoteDocumentUpload state, RemoteBeginDocumentUpload request, long minimumOffset)
    {
        long total = request.Source.Bytes;
        if (state.Id == Guid.Empty || state.TotalBytes != total || state.ConfirmedBytes < minimumOffset ||
            state.ConfirmedBytes > total || state.ChunkBytes is < 1 or > MaximumUploadChunk ||
            !SameRevisionTarget(state.RevisionTarget, request.RevisionTarget) ||
            state.Document is { } document && (document.Id != state.Id || state.ConfirmedBytes != total || request.RevisionTarget is not null) ||
            state.PublishedRevision is { } receipt && (state.ConfirmedBytes != total || !ReceiptMatches(receipt, state.Id, request)))
            throw BadReceipt();
    }

    private static bool SameRevisionTarget(RemoteRevisionUploadTarget? actual, RemoteRevisionUploadTarget? planned) => actual == planned ||
        actual is not null && planned is not null && actual.DocumentId == planned.DocumentId && actual.BaseRevision == planned.BaseRevision &&
        string.Equals(actual.BaseSha256, planned.BaseSha256, StringComparison.OrdinalIgnoreCase);

    private static bool ReceiptMatches(RemoteRevisionUploadReceipt receipt, Guid uploadId, RemoteBeginDocumentUpload request)
    {
        if (request.RevisionTarget is not { } target || receipt.Version is not { } version || version.Bytes != request.Source.Bytes ||
            !string.Equals(version.Sha256, request.Source.Sha256, StringComparison.OrdinalIgnoreCase))
            return false;
        return receipt.IsConflictCopy ? receipt.DocumentId == uploadId && version.Revision == 0 &&
            version.ConflictOf == target.DocumentId && version.ConflictBaseRevision == target.BaseRevision :
            receipt.DocumentId == target.DocumentId && version.Revision == target.BaseRevision + 1;
    }

    private static void RequireRevisionUpload(RemoteBeginDocumentUpload request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Source);
        if (request.RevisionTarget is not { DocumentId: var document, BaseRevision: >= 0 } || document == Guid.Empty)
            throw new ArgumentException("请选择离线修订的目标文档和基线。", nameof(request));
    }

    private static void RequireUploadId(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("上传标识不能为空。", nameof(id));
    }

    private static WorksSdkException BadReceipt() =>
        WorksSdk.Error("UPLOAD_INVALID_RECEIPT", "document-upload", "服务返回了无效的上传回执。", "核对服务版本后重试。");

    private static string UploadPath(Guid id) => $"{Uploads}/{id:D}";
}
