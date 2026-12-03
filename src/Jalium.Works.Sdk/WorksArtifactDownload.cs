using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

internal static class WorksArtifactDownload
{
    internal const long MaximumBytes = 512L * 1024 * 1024;
    private const int BufferSize = 65_536;

    internal static async Task<long> SaveAsync(WorksServiceTransport transport, Func<HttpRequestMessage> request,
        Guid documentId, RemoteDocumentVersion version, string destination, bool overwrite,
        bool restoreReadOnly, IProgress<WorksDownloadProgress>? progress, CancellationToken token)
    {
        Validate(version);
        token.ThrowIfCancellationRequested();
        string target = Path.GetFullPath(destination);
        var stage = Stage(target);
        using var access = Lock(stage);
        CheckRegularFile(stage.Part);
        CheckRegularFile(stage.State);
        MakeWritable(stage.Part);
        if (File.Exists(target) && !overwrite)
        {
            await using var existing = ReadFile(target);
            if (!await MatchesAsync(existing, version, token).ConfigureAwait(false))
                throw new IOException("目标文件已经存在。");
            ClearStage(stage);
            progress?.Report(new(version.Bytes, version.Bytes));
            return version.Bytes;
        }

        long reused;
        await using (var file = new FileStream(stage.Part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, BufferSize, FileOptions.Asynchronous))
        {
            string identity = Identity(transport.ServiceAddress, documentId, version);
            if (file.Length > version.Bytes || !HasIdentity(stage.State, identity))
            {
                Reset(file);
                await AtomicFile.WriteAsync(stage.State, Encoding.ASCII.GetBytes(identity), overwrite: true, token).ConfigureAwait(false);
            }

            reused = await ReceiveAsync(file, transport, request, version, progress, token).ConfigureAwait(false);
            if (!await MatchesAsync(file, version, token).ConfigureAwait(false))
            {
                Reset(file);
                if (reused == 0)
                    throw BadContent("下载的文档摘要与版本记录不同。");
                reused = await ReceiveAsync(file, transport, request, version, progress, token).ConfigureAwait(false);
                if (!await MatchesAsync(file, version, token).ConfigureAwait(false))
                {
                    Reset(file);
                    throw BadContent("下载的文档摘要与版本记录不同。");
                }
            }
            file.Flush(flushToDisk: true);
        }

        token.ThrowIfCancellationRequested();
        File.SetLastWriteTimeUtc(stage.Part, (version.SourceFile?.LastModifiedAt ?? version.CreatedAt).UtcDateTime);
        bool isReadOnly = restoreReadOnly && version.SourceFile?.IsReadOnly == true;
        if (isReadOnly)
            File.SetAttributes(stage.Part, File.GetAttributes(stage.Part) | FileAttributes.ReadOnly);
        try { File.Move(stage.Part, target, overwrite); }
        catch
        {
            if (isReadOnly)
            {
                try { MakeWritable(stage.Part); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw;
        }
        TryDelete(stage.State);
        return reused;
    }

    private static Task<long> ReceiveAsync(FileStream file, WorksServiceTransport transport, Func<HttpRequestMessage> createRequest,
        RemoteDocumentVersion version, IProgress<WorksDownloadProgress>? progress, CancellationToken token)
    {
        long offset = file.Length;
        if (version.Bytes > 0 && offset == version.Bytes)
        {
            progress?.Report(new(offset, version.Bytes));
            return Task.FromResult(offset);
        }

        var request = createRequest();
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (offset > 0)
        {
            request.Headers.Range = new(offset, null);
            request.Headers.IfRange = new(new EntityTagHeaderValue($"\"{version.Sha256}\""));
        }
        return transport.ReceiveAsync(request, async response =>
        {
            long start = ValidateResponse(response, version, offset);
            if (start == 0 && offset != 0) Reset(file);
            file.Position = start;
            progress?.Report(new(start, version.Bytes));
            await CopyAsync(response.Content, file, start, version.Bytes, progress, token).ConfigureAwait(false);
            return start;
        }, token);
    }

    private static long ValidateResponse(HttpResponseMessage response, RemoteDocumentVersion version, long offset)
    {
        var content = response.Content.Headers;
        if (response.Headers.ETag is { } supplied &&
            (supplied.IsWeak || !string.Equals(supplied.Tag, $"\"{version.Sha256}\"", StringComparison.OrdinalIgnoreCase)) ||
            content.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw BadContent("下载响应与请求的文档版本不同。");

        long start;
        if (response.StatusCode == HttpStatusCode.OK && content.ContentRange is null)
        {
            start = 0;
        }
        else if (response.StatusCode == HttpStatusCode.PartialContent && offset > 0 &&
            response.Headers.ETag is not null && content.ContentRange is { Unit: "bytes" } range &&
            range.From == offset && range.To == version.Bytes - 1 && range.Length == version.Bytes)
        {
            start = offset;
        }
        else
        {
            throw BadContent("服务返回了无效的续传范围。");
        }

        if (content.ContentLength is { } length && length != version.Bytes - start)
            throw BadContent("下载的文档大小与版本记录不同。");
        return start;
    }

    private static async Task CopyAsync(HttpContent content, FileStream file, long written, long total,
        IProgress<WorksDownloadProgress>? progress, CancellationToken token)
    {
        await using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long reportInterval = Math.Max(BufferSize, total / 200);
            long reportAt = written + reportInterval;
            while (true)
            {
                int count = await input.ReadAsync(buffer.AsMemory(0, BufferSize), token).ConfigureAwait(false);
                if (count == 0) break;
                if (count > total - written)
                    throw BadContent("下载内容超过了文档版本的大小。");
                await file.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                written += count;
                if (written >= reportAt || written == total)
                {
                    progress?.Report(new(written, total));
                    reportAt = written + reportInterval;
                }
            }
            if (written != total)
                throw new EndOfStreamException("下载中断。可使用相同的保存位置继续下载。");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal static void Validate(RemoteDocumentVersion version)
    {
        if (version.Revision < 0 || version.Bytes is < 0 or > MaximumBytes ||
            version.Sha256 is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit))
            throw BadContent("服务文件的版本、大小或摘要无效。");
    }

    internal static FileStream ReadFile(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, BufferSize, FileOptions.Asynchronous);

    internal static async Task<bool> MatchesAsync(FileStream file, RemoteDocumentVersion version, CancellationToken token)
    {
        if (file.Length != version.Bytes) return false;
        file.Position = 0;
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        file.Position = 0;
        return string.Equals(hash, version.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    internal static void Discard(string destination)
    {
        var stage = Stage(destination);
        using var access = Lock(stage);
        ClearStage(stage);
    }

    internal static long StagedBytes(string destination, Uri service, Guid documentId, RemoteDocumentVersion version)
    {
        var stage = Stage(destination);
        var file = new FileInfo(stage.Part);
        return file.Exists && file.Length <= version.Bytes && HasIdentity(stage.State, Identity(service, documentId, version)) ? file.Length : 0;
    }

    private static string Identity(Uri service, Guid documentId, RemoteDocumentVersion version) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{service.AbsoluteUri}\n{documentId:D}\n{version.Sha256.ToUpperInvariant()}\n{version.Bytes}"))));

    internal static void CheckRegularFile(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException("下载文件路径包含链接。");
    }

    private static void ClearStage(DownloadStage stage)
    {
        CheckRegularFile(stage.Part);
        MakeWritable(stage.Part);
        File.Delete(stage.Part);
        TryDelete(stage.State);
    }

    private static void MakeWritable(string path)
    {
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
    }

    private static bool HasIdentity(string path, string expected) =>
        File.Exists(path) && new FileInfo(path).Length == expected.Length &&
        string.Equals(File.ReadAllText(path), expected, StringComparison.Ordinal);

    private static void Reset(FileStream file)
    {
        file.SetLength(0);
        file.Position = 0;
        file.Flush(flushToDisk: true);
    }

    private static FileStream Lock(DownloadStage stage)
    {
        CheckRegularFile(stage.Lock);
        return new(stage.Lock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private static DownloadStage Stage(string destination)
    {
        string fileName = Path.GetFileName(destination);
        if (OperatingSystem.IsWindows()) fileName = fileName.ToUpperInvariant();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fileName)));
        string prefix = Path.Combine(Path.GetDirectoryName(destination)!, ".jalium-download-" + key);
        return new(prefix + ".part", prefix + ".state", prefix + ".lock");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static WorksSdkException BadContent(string message) =>
        WorksSdk.Error("ARTIFACT_INTEGRITY", "document-download", message, "重试下载或检查服务中文档的版本。");

    private readonly record struct DownloadStage(string Part, string State, string Lock);
}
