using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal sealed class OpenDocumentPackage
{
    internal const string Version = "1.3";
    internal const string ManifestPath = "META-INF/manifest.xml";
    private static readonly XNamespace Manifest = "urn:oasis:names:tc:opendocument:xmlns:manifest:1.0";
    private readonly Dictionary<string, ZipArchiveEntry> _parts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _read = new(StringComparer.Ordinal) { "mimetype", ManifestPath };

    internal static (OfficeDocument, DocumentFormat, ImmutableArray<CompatibilityNotice>, bool)? TryRead(byte[] bytes, CancellationToken token)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var mime = archive.GetEntry("mimetype");
        var manifestEntry = archive.GetEntry(ManifestPath);
        if (mime is null && manifestEntry is null) return null;
        string? marker = mime is null ? null : Encoding.ASCII.GetString(ReadPart(mime, 256));
        if (marker is not null && !marker.StartsWith("application/vnd.oasis.opendocument.", StringComparison.Ordinal)) return null;
        var manifest = manifestEntry is null ? null : ReadXml(manifestEntry);
        if (manifest is null || manifest.Name != Manifest + "manifest")
            throw new InvalidDataException("OpenDocument 包缺少有效的清单。");
        var roots = manifest.Elements(Manifest + "file-entry").Where(part => (string?)part.Attribute(Manifest + "full-path") == "/").ToArray();
        string? declared = roots.Length == 1 ? (string?)roots[0].Attribute(Manifest + "media-type") : null;
        if (marker is null && declared is null) return null;
        if (declared is null || marker is not null && marker != declared)
            throw new InvalidDataException("OpenDocument 包的媒体类型与清单不一致。");
        if (manifest.Descendants(Manifest + "encryption-data").Any())
            throw new NotSupportedException("无法打开加密的 OpenDocument 文件。");
        var package = new OpenDocumentPackage(archive, token);
        string identity = DocumentStore.Digest(bytes);
        return declared switch
        {
            OpenDocumentPresentation.MediaType => OpenDocumentPresentation.Read(package, identity, token),
            OpenDocumentText.MediaType => OpenDocumentText.Read(package, identity, token),
            OpenDocumentSpreadsheet.MediaType => OpenDocumentSpreadsheet.Read(package, identity, token),
            _ => throw new NotSupportedException("当前 OpenDocument 媒体类型不受支持。")
        };
    }

    private OpenDocumentPackage(ZipArchive archive, CancellationToken token)
    {
        if (archive.Entries.Count > 8_192) throw new InvalidDataException("OpenDocument 包超出部件数量预算。");
        long total = 0;
        foreach (var part in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (part.FullName.EndsWith('/')) continue;
            if (!PartName(part.FullName) || !_parts.TryAdd(part.FullName, part))
                throw new InvalidDataException("OpenDocument 包包含无效或重复的部件路径。");
            if (part.Length < 0 || part.Length > 48L * 1024 * 1024 || (total += part.Length) > 192L * 1024 * 1024 ||
                part.Length > 1024 * 1024 && part.Length / Math.Max(part.CompressedLength, 1) > 1000)
                throw new InvalidDataException("OpenDocument 包超出解压预算。");
        }
    }

    internal static XElement? ReadMetadata(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        return archive.GetEntry("meta.xml") is { } entry ? ReadXml(entry) : null;
    }

    internal IEnumerable<string> Unread => _parts.Keys.Where(path => !_read.Contains(path));
    internal XElement? Xml(string path)
    {
        if (!_parts.TryGetValue(path, out var entry)) return null;
        _read.Add(path);
        return ReadXml(entry);
    }

    internal byte[]? Resource(string path, int maximum)
    {
        if (!_parts.TryGetValue(path, out var entry)) return null;
        _read.Add(path);
        return ReadPart(entry, maximum);
    }

    internal void MarkRead(string? path)
    {
        if (path is not null && _parts.ContainsKey(path)) _read.Add(path);
    }

    private static bool PartName(string name) => name.Length is > 0 and <= 512 &&
        !name.Any(character => char.IsControl(character) || character is '\\' or ':') &&
        name.Split('/').All(segment => segment is not ("" or "." or ".."));

    internal static string? ResourcePath(string? href)
    {
        if (href is not { Length: > 0 and <= 1536 } || href.Contains('#') || href.Contains('?') ||
            Uri.TryCreate(href, UriKind.Absolute, out _)) return null;
        string path = Uri.UnescapeDataString(href);
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        return PartName(path) ? path : null;
    }

    private static XElement ReadXml(ZipArchiveEntry entry)
    {
        var bytes = ReadPart(entry, 48 * 1024 * 1024);
        using var stream = new MemoryStream(bytes, writable: false);
        using var xml = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = bytes.Length + 1L
        });
        try { return XElement.Load(xml, LoadOptions.PreserveWhitespace); }
        catch (XmlException error) { throw new InvalidDataException($"无法读取 OpenDocument 部件 {entry.FullName}。", error); }
    }

    private static byte[] ReadPart(ZipArchiveEntry entry, int limit)
    {
        if (entry.Length < 0 || entry.Length > limit)
            throw new InvalidDataException("OpenDocument 部件超出读取预算。");
        using var input = entry.Open();
        var bytes = GC.AllocateUninitializedArray<byte>((int)entry.Length);
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("OpenDocument 部件的解压大小与清单不符。");
        return bytes;
    }

    internal sealed record EmbeddedDocument(string MediaType, XElement Content, XElement? Styles = null);

    internal static byte[] Write(string mediaType, XElement content, XElement styles, XElement? metadata,
        IReadOnlyDictionary<string, (string Media, ImmutableArray<byte> Bytes)> resources, CancellationToken token,
        IReadOnlyDictionary<string, EmbeddedDocument>? embedded = null, XElement? metadataGraph = null)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var mime = zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open())
                mime.Write(Encoding.ASCII.GetBytes(mediaType));
            XmlPart("content.xml", content);
            XmlPart("styles.xml", styles);
            if (metadata is not null) XmlPart("meta.xml", metadata);
            if (metadataGraph is not null) XmlPart("manifest.rdf", metadataGraph);
            XmlPart(ManifestPath, new XElement(Manifest + "manifest",
                new XAttribute(XNamespace.Xmlns + "manifest", Manifest.NamespaceName), new XAttribute(Manifest + "version", Version),
                new XElement(Manifest + "file-entry", new XAttribute(Manifest + "full-path", "/"),
                    new XAttribute(Manifest + "media-type", mediaType), new XAttribute(Manifest + "version", Version)),
                Entry("content.xml", "text/xml"), Entry("styles.xml", "text/xml"),
                metadata is null ? null : Entry("meta.xml", "text/xml"),
                metadataGraph is null ? null : Entry("manifest.rdf", "application/rdf+xml"),
                resources.Select(resource => Entry(resource.Key, resource.Value.Media)),
                embedded?.Select(document => new[]
                {
                    Entry(document.Key + "/", document.Value.MediaType), Entry(document.Key + "/content.xml", "text/xml"),
                    document.Value.Styles is null ? null : Entry(document.Key + "/styles.xml", "text/xml")
                })));
            if (embedded is not null)
                foreach (var (path, document) in embedded)
                {
                    XmlPart(path + "/content.xml", document.Content);
                    if (document.Styles is not null) XmlPart(path + "/styles.xml", document.Styles);
                }
            foreach (var (path, resource) in resources)
            {
                token.ThrowIfCancellationRequested();
                using var part = zip.CreateEntry(path, CompressionLevel.Optimal).Open();
                part.Write(resource.Bytes.AsSpan());
            }

            void XmlPart(string path, XElement root)
            {
                token.ThrowIfCancellationRequested();
                using var part = zip.CreateEntry(path, CompressionLevel.Optimal).Open();
                using var writer = XmlWriter.Create(part, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
                root.Save(writer);
            }
        }
        return stream.ToArray();

        static XElement Entry(string path, string media) => new(Manifest + "file-entry",
            new XAttribute(Manifest + "full-path", path), new XAttribute(Manifest + "media-type", media));
    }
}
