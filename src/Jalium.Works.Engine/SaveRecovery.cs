namespace Jalium.Works.Engine;

/// <summary>The retained working snapshot, or the saved destination if its bytes match the prepared save.</summary>
public sealed record SaveRecoveryResult(DocumentSession Session, bool DestinationCommitted);

internal sealed record PreparedSave(string Path, long ByteLength, string Sha256);

public sealed class SaveRecoveryException(string message, Exception innerException) : IOException(message, innerException);

public static partial class DocumentStore
{
    private static async Task PrepareRecoveryAsync(string journal, string target, long length, string sha256, DocumentSnapshot snapshot,
        string? source, WorkbookSaveView view, CancellationToken token)
    {
        var record = new RecoveryRecord(RecoverySchemaVersion, DateTimeOffset.UtcNow, source,
            Path.GetFileNameWithoutExtension(target), snapshot.Revision, WithSavedViews(snapshot.Document, view))
        {
            Prepared = new(target, length, sha256)
        };
        try { await WriteRecoveryAsync(journal, record, token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new SaveRecoveryException("保存前无法写入恢复副本。目标文件尚未替换。", error);
        }
    }

    /// <summary>Open the completed save when provable, or return an editable recovery copy.</summary>
    public static async Task<SaveRecoveryResult> RecoverSaveAsync(string recoveryPath, CancellationToken cancellationToken = default)
    {
        string path = Path.GetFullPath(recoveryPath);
        var record = ReadNativeRecovery(await ReadFileAsync(path, cancellationToken).ConfigureAwait(false));
        if (record.Prepared is { } prepared && CanReadPreparedDestination(prepared, path))
        {
            var saved = await FindCommittedSaveAsync(prepared, record.Revision, cancellationToken).ConfigureAwait(false);
            if (saved is not null) return new(saved, DestinationCommitted: true);
        }
        var recovered = new DocumentSession(record.Document, revision: record.Revision, recovered: true, displayName: record.Title);
        return new(recovered, DestinationCommitted: false);
    }

    private static bool CanReadPreparedDestination(PreparedSave prepared, string recoveryPath) =>
        prepared.Path is { Length: > 0 } path && !path.Contains('\0') && Path.IsPathFullyQualified(path) &&
        (!OperatingSystem.IsWindows() || !path.StartsWith(@"\\", StringComparison.Ordinal)) &&
        !PathsEqual(path, recoveryPath) && prepared.ByteLength is >= 0 and <= MaximumFileBytes &&
        prepared.Sha256 is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit);

    private static async Task<DocumentSession?> FindCommittedSaveAsync(PreparedSave prepared, long revision, CancellationToken token)
    {
        try
        {
            if (!File.Exists(prepared.Path) || new FileInfo(prepared.Path).Length != prepared.ByteLength) return null;
            // Verify before parsing. An unrelated file may now be at the saved path.
            var bytes = await ReadFileAsync(prepared.Path, token).ConfigureAwait(false);
            if (bytes.Length != prepared.ByteLength) return null;
            string digest = Digest(bytes);
            if (!digest.Equals(prepared.Sha256, StringComparison.OrdinalIgnoreCase)) return null;
            return await Task.Run(() => OpenLoadedFile(prepared.Path, bytes, null, token, digest, revision), token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
