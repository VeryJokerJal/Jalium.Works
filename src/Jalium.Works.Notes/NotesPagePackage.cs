using System.Collections.Immutable;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Jalium.Works.Notes;

internal sealed record NotesFileRecord(Guid Id, string FileName, string MediaType, string Sha256, int Length);
internal sealed record NotesPackageRecord(int Version, Guid PageId, string Title, ImmutableArray<NotesObject> Objects,
    ImmutableArray<NotesFileRecord> Files);

public static partial class NotesSdk
{
    private const string PackageIndex = "works-notes.json";

    private static byte[] WritePagePackage(NotesSnapshot page, Guid id, CancellationToken token)
    {
        var manifest = new NotesPackageRecord(1, id, RequirePage(page, id).Title, page.Objects,
            [.. page.Assets.Select(a => new NotesFileRecord(a.Id, a.FileName, a.MediaType, a.Sha256, a.Bytes.Length))]);
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(manifest, NotesJson.Default.NotesPackageRecord);
            if (json.Length + page.Assets.Sum(s => (long)s.Bytes.Length) > NotesValidation.MaximumStoreBytes)
                throw new InvalidDataException("此页面和附件的总大小超过 64 MiB。");
            Write(PackageIndex, json);
            foreach (var asset in page.Assets) Write(AssetEntry(asset.Id), asset.Bytes.AsSpan());

            void Write(string name, ReadOnlySpan<byte> bytes)
            {
                token.ThrowIfCancellationRequested();
                using var entry = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                entry.Write(bytes);
            }
        }
        if (output.Length > NotesValidation.MaximumStoreBytes) throw new InvalidDataException("页面包超过 64 MiB。");
        return output.ToArray();
    }

    // The manifest's display names never participate in an archive path or a file-system operation.
    private static string AssetEntry(Guid id) => $"attachments/{id:N}.bin";

    private static NotesImportPreview ReadPagePackage(byte[] bytes, CancellationToken token)
    {
        using var input = new MemoryStream(bytes, writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        if (archive.Entries.Count is < 1 or > 1025) throw InvalidPackage();
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Length <= 0 || entry.Length > NotesValidation.MaximumStoreBytes ||
                (total += entry.Length) > NotesValidation.MaximumStoreBytes || !entries.TryAdd(entry.FullName, entry))
                throw InvalidPackage();
        }
        var manifest = JsonSerializer.Deserialize(Read(PackageIndex), NotesJson.Default.NotesPackageRecord);
        if (manifest is not { Version: 1 } || manifest.PageId == Guid.Empty || manifest.Objects.IsDefault ||
            manifest.Files.IsDefault || manifest.Files.Length != entries.Count) throw InvalidPackage();
        var assets = ImmutableArray.CreateBuilder<NotesAsset>();
        foreach (var file in manifest.Files)
        {
            token.ThrowIfCancellationRequested();
            if (file is null || file.Length is < 1 or > NotesValidation.MaximumAssetBytes) throw InvalidPackage();
            var content = Read(AssetEntry(file.Id), file.Length);
            assets.Add(new(file.Id, file.FileName, file.MediaType, ImmutableCollectionsMarshal.AsImmutableArray(content), file.Sha256));
        }
        var page = new NotesImportPreview(NotesFormat.PagePackage, manifest.Title, manifest.PageId, manifest.Objects,
            assets.ToImmutable(), ["将创建一个独立页面并重新分配对象标识。页面内的链接、标签、墨迹和原附件会一起恢复。"]);
        return page;

        byte[] Read(string name, int? length = null)
        {
            if (!entries.Remove(name, out var entry) || length.HasValue && length != entry.Length) throw InvalidPackage();
            using var stream = entry.Open();
            var contents = new byte[(int)entry.Length];
            stream.ReadExactly(contents);
            if (stream.ReadByte() >= 0) throw InvalidPackage();
            return contents;
        }
        static InvalidDataException InvalidPackage() => new("页面包缺少必需的数据，含有未声明的文件，或超出容量。");
    }
}
