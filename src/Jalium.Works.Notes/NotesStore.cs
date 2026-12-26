using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Notes;

internal static class NotesStore
{
    private const int Version = 2;

    internal static async Task<NotesSession> OpenAsync(string path, bool create, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path) && create) return new NotesSession(NotesSdk.CreateSnapshot(), path);
        var bytes = await ReadAsync(path, token).ConfigureAwait(false);
        var record = JsonSerializer.Deserialize(bytes, NotesJson.Default.NotesStoreRecord);
        if (record is not { Version: 1 or Version, Snapshot: not null })
            throw new InvalidDataException("笔记工作区格式不受支持。");
        return new NotesSession(record.Snapshot, path, Digest(bytes));
    }

    internal static async Task<string> WriteAsync(string path, NotesSnapshot snapshot, string? expected, CancellationToken token)
    {
        NotesProtection.RequireClosed(snapshot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Cooperating processes serialize verification and replacement using an adjacent exclusive handle.
        using var gate = await AcquireAsync(path + ".lock", token).ConfigureAwait(false);
        bool exists = File.Exists(path);
        string? actual = exists ? Digest(await ReadAsync(path, token).ConfigureAwait(false)) : null;
        if (actual != expected) throw new NotesConflictException("工作区文件已被另一个会话更改，请重新打开。");
        int version = snapshot.History.IsEmpty && snapshot.LockedSections.IsEmpty && !snapshot.Nodes.Any(n => n.DeletedUtc.HasValue)
            ? 1 : Version;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new NotesStoreRecord(version, snapshot), NotesJson.Default.NotesStoreRecord);
        if (payload.Length > NotesValidation.MaximumStoreBytes) throw new InvalidDataException("笔记工作区超出保存容量。");
        string partial = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await file.WriteAsync(payload, token).ConfigureAwait(false);
                await file.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, path, overwrite: exists);
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
        return Digest(payload);
    }

    private static async Task<FileStream> AcquireAsync(string path, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // Older versions leave an adjacent lock file behind. Never remove a pre-existing file.
                return File.Exists(path)
                    ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
                    : new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException) when (attempt < 39) { await Task.Delay(50, token).ConfigureAwait(false); }
        }
    }

    private static async Task<byte[]> ReadAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is < 1 or > NotesValidation.MaximumStoreBytes) throw new InvalidDataException("笔记工作区超出读取容量或为空。");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    private static string Digest(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data));
}

internal sealed record NotesStoreRecord(int Version, NotesSnapshot Snapshot);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NotesStoreRecord))]
[JsonSerializable(typeof(NotesSectionContent))]
[JsonSerializable(typeof(NotesPackageRecord))]
internal sealed partial class NotesJson : JsonSerializerContext;

public sealed class NotesAssetBytesConverter : JsonConverter<ImmutableArray<byte>>
{
    public override ImmutableArray<byte> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || reader.ValueSpan.Length > NotesValidation.MaximumAssetBytes * 4 / 3 + 4)
            throw new JsonException("笔记附件字节无效。");
        if (!reader.TryGetBytesFromBase64(out var bytes)) throw new JsonException("笔记附件不是有效的 Base64。");
        return ImmutableCollectionsMarshal.AsImmutableArray(bytes);
    }

    public override void Write(Utf8JsonWriter writer, ImmutableArray<byte> value, JsonSerializerOptions options)
        => writer.WriteBase64StringValue(value.AsSpan());
}
