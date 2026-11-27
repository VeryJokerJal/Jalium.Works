using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.Json;

namespace Jalium.Works.Sdk;

public sealed partial class WorksDocumentClient
{
    /// <summary>Writes a portable ZIP for up to eight documents owned by the authenticated caller.</summary>
    public Task ExportPortabilityAsync(RemotePortabilityRequest request, Stream output, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite)
            throw new ArgumentException("输出流需要可写。", nameof(output));
        if (request.DocumentIds.IsDefaultOrEmpty || request.DocumentIds.Length > RemotePortabilityRequest.MaximumDocuments ||
            request.DocumentIds.Any(id => id == Guid.Empty) || request.DocumentIds.Distinct().Count() != request.DocumentIds.Length)
            throw new ArgumentException("请提供 1 到 8 个不同的文档标识。", nameof(request));
        var message = new HttpRequestMessage(HttpMethod.Post, Root + "/portability")
        {
            Content = JsonContent.Create(request, PortabilityProtocolJson.Default.RemotePortabilityRequest)
        };
        return _transport.DownloadAsync(message, output, token);
    }

    /// <summary>Reads the manifest of a completed portability export without closing the supplied ZIP stream.</summary>
    public static async Task<RemotePortabilityManifest> ReadPortabilityManifestAsync(Stream archive, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(archive);
        if (!archive.CanRead || !archive.CanSeek)
            throw new ArgumentException("归档流需要可读取和定位。", nameof(archive));
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        var indexes = zip.Entries.Where(entry => entry.FullName == "manifest.json").Take(2).ToArray();
        if (indexes.Length != 1 || indexes[0].Length is <= 0 or > 1024 * 1024)
            throw new InvalidDataException("缺少有效的可携带归档清单。");
        await using var content = indexes[0].Open();
        try
        {
            var manifest = await JsonSerializer.DeserializeAsync(content, PortabilityProtocolJson.Default.RemotePortabilityManifest, token)
                .ConfigureAwait(false);
            if (manifest is null || manifest.Version != 1 || manifest.Documents.IsDefaultOrEmpty ||
                manifest.Documents.Length > RemotePortabilityRequest.MaximumDocuments)
                throw new InvalidDataException("不支持此可携带归档清单。");
            return manifest;
        }
        catch (JsonException error) { throw new InvalidDataException("可携带归档清单无效。", error); }
    }
}
