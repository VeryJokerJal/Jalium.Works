using System.Security.Cryptography;

namespace Jalium.Works.Engine;

/// <summary>Publishes a complete file staged beside its destination in a single filesystem operation.</summary>
public static partial class AtomicFile
{
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int PublishRetries = 5;

    public static Task WriteAsync(string destination, ReadOnlyMemory<byte> content, bool overwrite, CancellationToken token = default) =>
        WriteVerifiedAsync(destination, content, overwrite, null, token);

    internal static Task WriteVerifiedAsync(string destination, ReadOnlyMemory<byte> content, bool overwrite,
        Func<CancellationToken, Task>? verifyDestination, CancellationToken token, string? sha256 = null)
    {
        token.ThrowIfCancellationRequested();
        WorkerArtifactOutputLimit.CheckLength(content.Length);
        string expected = sha256 ?? DocumentStore.Digest(content.Span);
        return WriteCoreAsync(destination, overwrite, async (stream, cancellation) =>
        {
            await stream.WriteAsync(content, cancellation).ConfigureAwait(false);
            return true;
        }, (staged, _, cancellation) => VerifyContentAsync(staged, content.Length, expected, cancellation), verifyDestination, token);
    }

    public static Task<T> WriteAsync<T>(string destination, bool overwrite, Func<Stream, CancellationToken, Task<T>> write,
        CancellationToken token = default) => WriteCoreAsync(destination, overwrite, write, null, null, token);

    internal static Task<T> WriteCheckedAsync<T>(string destination, bool overwrite, Func<Stream, CancellationToken, Task<T>> write,
        Func<Stream, T, CancellationToken, Task> verifyStaged, CancellationToken token) =>
        WriteCoreAsync(destination, overwrite, write, verifyStaged, null, token);

    internal static async Task VerifyContentAsync(Stream staged, long byteLength, string sha256, CancellationToken token)
    {
        if (staged.CanSeek && staged.Length != byteLength ||
            !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(staged, token).ConfigureAwait(false)), sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("暂存文件未通过完整性校验。目标文件保持原样。");
    }

    private static async Task<T> WriteCoreAsync<T>(string destination, bool overwrite, Func<Stream, CancellationToken, Task<T>> write,
        Func<Stream, T, CancellationToken, Task>? verifyStaged, Func<CancellationToken, Task>? verifyDestination, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(write);
        token.ThrowIfCancellationRequested();
        string path = Path.GetFullPath(destination);
        string directory = Path.GetDirectoryName(path) ?? throw new IOException("找不到目标目录。");
        string temporary = Path.Combine(directory, $".jalium-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            T result;
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, FileOptions.Asynchronous))
            {
                created = true;
                long maximum = WorkerArtifactOutputLimit.MaximumBytes;
                using var bounded = maximum > 0 ? new BoundedWorkerArtifactStream(stream, maximum) : null;
                result = await write((Stream?)bounded ?? stream, token).ConfigureAwait(false);
                bounded?.EnsureComplete();
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            created = await PublishAsync(temporary, path, overwrite, result, verifyStaged, verifyDestination, token).ConfigureAwait(false);
            return result;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task<bool> PublishAsync<T>(string temporary, string destination, bool overwrite, T result,
        Func<Stream, T, CancellationToken, Task>? verifyStaged, Func<CancellationToken, Task>? verifyDestination, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // Keep the verified bytes open through publication without sharing them with other writers.
                await using var staged = verifyStaged is null ? null :
                    new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65_536,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (staged is not null) await verifyStaged!(staged, result, token).ConfigureAwait(false);
                if (verifyDestination is not null) await verifyDestination(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!overwrite && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
                    return PublishNewUnixFile(temporary, destination);
                File.Move(temporary, destination, overwrite);
                return false;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < PublishRetries &&
                error is IOException or UnauthorizedAccessException &&
                error.HResult is AccessDenied or SharingViolation or LockViolation)
            {
                // A short sharing conflict can clear. Read the destination again before each actual replacement.
                await Task.Delay(TimeSpan.FromMilliseconds(24 << attempt), token).ConfigureAwait(false);
            }
        }
    }
}
