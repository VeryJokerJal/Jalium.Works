using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal sealed record PackageLocalRelationship(string Owner, string Id, string Type, string Target);

internal static partial class OpenXmlFormat
{
    private const string OfficeRelationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
    private const string StrictRelationship = "http://purl.oclc.org/ooxml/officeDocument/relationships/";
    private const string IdentityRelationship = "https://works.jalium.app/relationships/identity";
    private const string StrictWordNamespace = "http://purl.oclc.org/ooxml/wordprocessingml/main";
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace Relations = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace R = OfficeRelationship.TrimEnd('/');
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Id = "https://works.jalium.app/identity/1";

    internal static (OfficeDocument, DocumentFormat, ImmutableArray<CompatibilityNotice>, bool) Read(byte[] bytes, CancellationToken token,
        out WorkbookPackageLayout? workbookLayout, out WordPackageLayout? wordLayout,
        out PresentationPackageLayout? presentationLayout, out XlsbWorkbookSource? xlsbLayout)
    {
        using var package = new PackageReader(bytes, token);
        var root = package.Related("", "officeDocument")
            ?? throw new InvalidDataException("Office 包缺少主文档关系。");
        var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        if (package.HasPackageSignatures)
            notices.Add(Loss("OOXML-SIGNATURE", "数字签名", "编辑后的副本会失去源文件签名。"));
        xlsbLayout = null;
        if (string.Equals(package.ContentTypeOf(root), XlsbContentType, StringComparison.OrdinalIgnoreCase))
        {
            workbookLayout = null;
            wordLayout = null;
            presentationLayout = null;
            var binaryWorkbook = ReadXlsbWorkbook(package, root, notices, out xlsbLayout);
            return (binaryWorkbook, DocumentFormat.Xlsb, UniqueNotices(notices), true);
        }
        var main = package.Xml(root, mainDocument: true);
        var format = main.Name.LocalName switch
        {
            "document" when main.Name.Namespace == W || main.Name.NamespaceName == StrictWordNamespace => WordFormat(),
            "workbook" when main.Name.Namespace == S || main.Name.NamespaceName == "http://purl.oclc.org/ooxml/spreadsheetml/main" => WorkbookFormat(),
            "presentation" when main.Name.Namespace == P || main.Name.NamespaceName == "http://purl.oclc.org/ooxml/presentationml/main" => PresentationFormat(),
            _ => throw new NotSupportedException("主部件不属于受支持的 OOXML 文字、工作簿或演示格式。")
        };

        if (main.Name.NamespaceName.StartsWith("http://purl.oclc.org/ooxml/", StringComparison.Ordinal))
            notices.Add(Loss("OOXML-STRICT", root, "源文件使用 Strict OOXML，重建的文件会写为 Transitional。"));

        var inspector = format.IsWorkbookPackage() ? new WorkbookPackageInspector(package, root, main) : null;
        wordLayout = null;
        presentationLayout = null;
        OfficeDocument document = format switch
        {
            _ when format.IsWordPackage() => ReadText(package, root, main, notices, out wordLayout) with
            {
                VbaProject = ReadWordVba(package, root, format, notices)
            },
            _ when format.IsWorkbookPackage() => ReadWorkbook(package, root, main, notices, format, inspector),
            _ when format.IsPresentationPackage() => ReadPresentation(package, root, main, notices, out presentationLayout) with
            {
                VbaProject = ReadPresentationVba(package, root, format, notices),
                HasModificationPassword = HasPresentationVerifier(main),
                IsMarkedAsFinal = ReadPresentationFinalFlag(package, notices)
            },
            _ => throw new NotSupportedException()
        };
        if (package.Parts.Any(part => part.StartsWith("customXml/", StringComparison.OrdinalIgnoreCase) &&
            !package.IsModeledCustomXmlPart(part) ||
            part.Contains("/embeddings/", StringComparison.OrdinalIgnoreCase) && !package.WasRead(part) ||
            part.Contains("/customUI/", StringComparison.OrdinalIgnoreCase)))
            notices.Add(Loss("OOXML-EMBEDDED", "扩展部件", "部分自定义 XML 或嵌入内容仅随原文件保留。"));
        if (package.HasUnmodeledExternalRelationships)
            notices.Add(Loss("OOXML-EXTERNAL", "外部关系", "外部连接不会自动访问，重新生成的文件无法保留尚未支持的连接。"));
        var unmodeled = package.UnmodeledParts(format).Take(12).ToArray();
        foreach (var unknown in unmodeled)
            notices.Add(Loss("OOXML-PART", unknown, "此包部件仅随原文件保留。"));
        var distinct = UniqueNotices(notices);
        workbookLayout = inspector?.Layout();
        return (document, format, distinct, true);

        DocumentFormat WordFormat()
        {
            if (WordPackageFormat.Identify(package.ContentTypeOf(root)) is { } identified) return identified;
            notices.Add(Loss("DOC-PACKAGE-TYPE", root, "无法识别 Word 主部件类型。编辑副本会使用所选的标准 Word 格式。"));
            return DocumentFormat.Docx;
        }

        DocumentFormat WorkbookFormat()
        {
            string? type = package.ContentTypeOf(root);
            if (WorkbookPackageFormat.Identify(type) is { } identified) return identified;
            if (string.Equals(type, "application/vnd.ms-excel.addin.macroEnabled.main+xml", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Excel 加载项（XLAM）需要使用其专有加载流程。");
            notices.Add(Loss("XLS-PACKAGE-TYPE", root, "无法识别工作簿主部件的类型。编辑副本会使用所选的标准 Excel 格式。"));
            return DocumentFormat.Xlsx;
        }

        DocumentFormat PresentationFormat()
        {
            if (PresentationPackageFormat.Identify(package.ContentTypeOf(root)) is { } identified) return identified;
            notices.Add(Loss("PPT-PACKAGE-TYPE", root, "主部件类型无法识别，另存时将使用所选的标准 PowerPoint 格式。"));
            return DocumentFormat.Pptx;
        }
    }

    private static ImmutableArray<CompatibilityNotice> UniqueNotices(ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var parts = new HashSet<(string Code, string Location)>();
        var objects = new HashSet<CompatibilityNotice>();
        return [.. notices.Where(notice => notice.Targets.IsDefaultOrEmpty
            ? parts.Add((notice.Code, notice.Location)) : objects.Add(notice))];
    }

    internal static byte[] Write(OfficeDocument document, DocumentFormat format, CancellationToken token)
    {
        using var stream = new MemoryStream();
        using (var package = new PackageWriter(stream, document.Id, token))
        {
            switch (document)
            {
                case TextDocument text: WriteText(package, text, format); break;
                case WorkbookDocument workbook: WriteWorkbook(package, workbook, format); break;
                case PresentationDocument presentation: WritePresentation(package, presentation, format); break;
                default: throw new NotSupportedException();
            }
            package.Complete(document is PresentationDocument { IsMarkedAsFinal: true });
        }
        if (stream.Length > DocumentStore.MaximumFileBytes)
            throw new InvalidDataException("输出超过文档文件容量。");
        return stream.ToArray();
    }

    private static CompatibilityNotice Loss(string code, string location, string message)
        => new(code, location, CompatibilityImpact.PotentialLoss, message);

    private static bool IsOfficeRelationship(string type, string kind) =>
        type == kind || type == OfficeRelationship + kind || type == StrictRelationship + kind;

    private static XElement? Child(XElement? element, string name) => element?.Elements().FirstOrDefault(child => child.Name.LocalName == name);
    private static IEnumerable<XElement> Items(XElement? element, string name) => element?.Elements().Where(child => child.Name.LocalName == name) ?? [];
    private static IEnumerable<XElement> ChildrenDeep(XElement? element, string name) => element?.Descendants().Where(child => child.Name.LocalName == name) ?? [];
    private static string? Attr(XElement? element, string name) => element?.Attributes().FirstOrDefault(a => !a.IsNamespaceDeclaration && a.Name.LocalName == name)?.Value;
    private static string? RelationshipId(XElement? element) => element?.Attributes()
        .FirstOrDefault(a => a.Name.LocalName == "id" && (a.Name.Namespace == R || a.Name.NamespaceName == StrictRelationship.TrimEnd('/')))?.Value;
    private static string? EmbedId(XElement? element) => element?.Attributes()
        .FirstOrDefault(a => a.Name.LocalName == "embed" && (a.Name.Namespace == R || a.Name.NamespaceName == StrictRelationship.TrimEnd('/')))?.Value;

    private static double Number(string? input, double fallback = 0) => double.TryParse(input,
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) ? parsed : fallback;

    private static int Integer(string? text, int fallback = 0) => int.TryParse(text,
        System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static string? HexColor(string? value)
    {
        var text = value?.TrimStart('#');
        return text is { Length: 6 or 8 } && text.All(Uri.IsHexDigit) ? "#" + text[^6..].ToUpperInvariant() : null;
    }

    private static string ColorValue(string? color, string fallback = "172A24") => HexColor(color)?[1..] ?? fallback;
    private static XElement Literal(XName name, string text) => new(name, new XAttribute(XNamespace.Xml + "space", "preserve"), text);

    private sealed class PackageReader : IDisposable
    {
        private const long ExpandedBudget = 192L * 1024 * 1024;
        private const long PartBudget = 48L * 1024 * 1024;
        private readonly MemoryStream _stream;
        private readonly ZipArchive _zip;
        private readonly Dictionary<string, ZipArchiveEntry> _parts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, PackageRelationship[]> _relations = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Guid> _ids = new(StringComparer.Ordinal);
        private readonly HashSet<string> _readParts = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _modeledCustomXmlParts = new(StringComparer.OrdinalIgnoreCase);
        private readonly XElement _contentTypeTable;
        private readonly CancellationToken _token;
        private readonly string _scope;

        internal PackageReader(byte[] bytes, CancellationToken token)
        {
            _scope = DocumentStore.Digest(bytes);
            _token = token;
            _stream = new MemoryStream(bytes, writable: false);
            _zip = new ZipArchive(_stream, ZipArchiveMode.Read);
            try
            {
                if (_zip.Entries.Count > 8_192)
                    throw new InvalidDataException("Office 包超出部件数量预算。");
                long total = 0;
                foreach (var entry in _zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.FullName.EndsWith('/'))
                        continue;
                    if (entry.Length < 0 || entry.Length > PartBudget || (total += entry.Length) > ExpandedBudget
                        || entry.Length > 1024 * 1024 && entry.Length / Math.Max(1, entry.CompressedLength) > 1000)
                        throw new InvalidDataException("Office 包超出解压预算。");
                    if (entry.FullName.Length > 512 || Normalize("", entry.FullName) != entry.FullName || !_parts.TryAdd(entry.FullName, entry))
                        throw new InvalidDataException("Office 包包含无效或重复的部件路径。");
                }
                _contentTypeTable = Xml("[Content_Types].xml");
                if (_contentTypeTable.Name != Types + "Types")
                    throw new InvalidDataException("Office 包缺少有效的内容类型清单。");
                foreach (var relationPart in _parts.Keys.Where(name => name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)).ToArray())
                {
                    var content = Xml(relationPart);
                    if (content.Name != Relations + "Relationships")
                        throw new InvalidDataException("Office 包关系清单无效。");
                    var name = ParentPart(relationPart);
                    if (name is null)
                        continue;
                    var related = content.Elements(Relations + "Relationship").Select(item => new PackageRelationship(
                        (string?)item.Attribute("Id") ?? "", (string?)item.Attribute("Type") ?? "",
                        (string?)item.Attribute("Target") ?? "", string.Equals((string?)item.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase))).ToArray();
                    if (related.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != related.Length)
                        throw new InvalidDataException("Office 包关系标识重复。");
                    _relations[name] = related;
                }
                IdentityPart = Related("", IdentityRelationship);
                if (IdentityPart is { } identity && TryXml(identity) is { Name: var identityName } table && identityName == Id + "identities")
                {
                    IdentityIsReadable = true;
                    if (Attr(table, "sourceScope") is { Length: 64 } seed && seed.All(Uri.IsHexDigit))
                        _scope = seed.ToUpperInvariant();
                    foreach (var pair in table.Elements(Id + "object"))
                        if ((string?)pair.Attribute("key") is { Length: > 0 and < 512 } key && Guid.TryParse((string?)pair.Attribute("id"), out var id) && id != Guid.Empty)
                            _ids.TryAdd(key, id);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal IEnumerable<string> Parts => _parts.Keys;
        internal bool WasRead(string part) => _readParts.Contains(part);
        internal bool IsModeledCustomXmlPart(string part) => _modeledCustomXmlParts.Contains(part);

        internal void RetainCustomXmlItem(string itemPart, string propertiesPart)
        {
            _modeledCustomXmlParts.Add(itemPart);
            _modeledCustomXmlParts.Add(propertiesPart);
            if (_relations.TryGetValue(itemPart, out var relationships) && relationships.Length == 1)
            {
                int separator = itemPart.LastIndexOf('/');
                _modeledCustomXmlParts.Add(itemPart[..(separator + 1)] + "_rels/" + itemPart[(separator + 1)..] + ".rels");
            }
        }
        private readonly HashSet<(string Part, string Id)> _preservedExternal = [];
        internal bool HasUnmodeledExternalRelationships
            => _relations.Any(source => source.Value.Any(edge => edge.External && !_preservedExternal.Contains((source.Key, edge.Id))));
        internal bool HasPackageSignatures =>
            _parts.Keys.Any(part => part.StartsWith("_xmlsignatures/", StringComparison.OrdinalIgnoreCase)) ||
            _relations.Values.Any(edges => edges.Any(edge => edge.Type.StartsWith(
                "http://schemas.openxmlformats.org/package/2006/relationships/digital-signature/", StringComparison.OrdinalIgnoreCase))) ||
            _contentTypeTable.Elements().Any(part => Attr(part, "ContentType")?.StartsWith(
                "application/vnd.openxmlformats-package.digital-signature-", StringComparison.OrdinalIgnoreCase) == true);
        private Dictionary<string, Guid>? _trackedIdentities;
        private Func<string, bool>? _identityFilter;
        internal void TrackIdentities(Func<string, bool> filter)
        {
            _trackedIdentities = new(StringComparer.Ordinal);
            _identityFilter = filter;
        }

        internal ImmutableDictionary<string, Guid> TrackedIdentities =>
            _trackedIdentities?.ToImmutableDictionary(StringComparer.Ordinal) ?? ImmutableDictionary<string, Guid>.Empty;

        internal Guid Identity(string key)
        {
            var id = _ids.TryGetValue(key, out var explicitId) ? explicitId : StableIds.From(_scope, key);
            if (_trackedIdentities is not null && _identityFilter!(key)) _trackedIdentities.TryAdd(key, id);
            return id;
        }
        internal bool TryStoredIdentity(string key, out Guid id) => _ids.TryGetValue(key, out id);
        internal IEnumerable<KeyValuePair<string, Guid>> StoredIdentities(string prefix) =>
            _ids.Where(item => item.Key.StartsWith(prefix, StringComparison.Ordinal));
        internal bool UsesWorksIdentities => _ids.ContainsKey("document");
        internal string? IdentityPart { get; }
        internal bool IdentityIsReadable { get; }
        internal string IdentityScope => _scope;
        internal bool ContainsPart(string path) => _parts.ContainsKey(path);
        internal IEnumerable<string> PartNames => _parts.Keys;
        internal const long MaximumPatchedPartBytes = PartBudget;
        internal void CheckCancellation() => _token.ThrowIfCancellationRequested();
        internal CancellationToken Cancellation => _token;

        internal IEnumerable<string> UnmodeledParts(DocumentFormat format) => _parts.Keys.Where(part =>
            (!_readParts.Contains(part) || format.IsWordPackage() && part.StartsWith("customXml/", StringComparison.OrdinalIgnoreCase) &&
                !IsModeledCustomXmlPart(part)) &&
            !(UsesWorksIdentities && (format.IsWordPackage() && part == "word/styles.xml"
                || format.IsPresentationPackage() && part == "ppt/notesMasters/notesMaster1.xml")));

        internal string? Related(string from, string type, string? relationshipId = null)
        {
            if (!_relations.TryGetValue(from, out var items))
                return null;
            var relation = items.FirstOrDefault(item => !item.External && (relationshipId is null || item.Id == relationshipId)
                && (item.Type == type || item.Type == OfficeRelationship + type || item.Type == StrictRelationship + type));
            return relation is null ? null : Normalize(from, relation.Target);
        }

        internal IEnumerable<PackageLocalRelationship> LocalRelationships()
        {
            foreach (var (owner, edges) in _relations)
                foreach (var edge in edges)
                {
                    if (edge.External) continue;
                    string target;
                    try { target = Normalize(owner, edge.Target); }
                    catch (InvalidDataException) { continue; }
                    if (_parts.ContainsKey(target)) yield return new(owner, edge.Id, edge.Type, target);
                }
        }

        internal IEnumerable<string> UnresolvedRelationshipOwners(ILookup<string, PackageLocalRelationship> resolved)
        {
            foreach (var (owner, edges) in _relations)
                if (edges.Count(edge => !edge.External) != resolved[owner].Count()) yield return owner;
        }

        internal ImmutableHashSet<string> PartsWithoutContentType()
        {
            var overrides = _contentTypeTable.Elements(Types + "Override")
                .Where(item => !string.IsNullOrWhiteSpace(Attr(item, "ContentType"))).Select(item => Attr(item, "PartName"))
                .OfType<string>().Select(Uri.UnescapeDataString)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var defaults = _contentTypeTable.Elements(Types + "Default")
                .Where(item => !string.IsNullOrWhiteSpace(Attr(item, "ContentType"))).Select(item => Attr(item, "Extension"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return _parts.Keys.Where(part => !overrides.Contains("/" + part) && !defaults.Contains(Path.GetExtension(part).TrimStart('.')))
                .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        }

        internal IReadOnlyList<string> RelationshipTypes(string from)
            => _relations.TryGetValue(from, out var values) ? values.Select(value => value.Type.Split('/')[^1]).ToArray() : [];

        internal int RelationshipCount(string from, string type) =>
            _relations.TryGetValue(from, out var values) ? values.Count(value => IsOfficeRelationship(value.Type, type)) : 0;

        internal bool CanDetachPart(string owner, string part, string type)
        {
            if (!_parts.ContainsKey(part) || _relations.ContainsKey(part)) return false;
            try
            {
                return !_relations.Any(source => source.Value.Any(edge => !edge.External &&
                    !(string.Equals(source.Key, owner, StringComparison.OrdinalIgnoreCase) && IsOfficeRelationship(edge.Type, type)) &&
                    string.Equals(Normalize(source.Key, edge.Target), part, StringComparison.OrdinalIgnoreCase)));
            }
            catch (InvalidDataException) { return false; }
        }

        internal ImmutableArray<WorksheetDrawingRelationship> DrawingRelationships(string from, ISet<string>? retainedIds = null) =>
            _relations.TryGetValue(from, out var values) ? values.Where(edge => retainedIds is null || retainedIds.Contains(edge.Id))
                .Select(edge => new WorksheetDrawingRelationship(edge.Id, edge.Type,
                    edge.External ? edge.Target : Normalize(from, edge.Target), edge.External)).ToImmutableArray() : [];

        internal string? ContentTypeOf(string part)
        {
            var declared = _contentTypeTable.Elements(Types + "Override").FirstOrDefault(item =>
                Attr(item, "PartName") is { } name && string.Equals(Uri.UnescapeDataString(name), "/" + part, StringComparison.OrdinalIgnoreCase));
            return Attr(declared, "ContentType") ?? Attr(_contentTypeTable.Elements(Types + "Default").FirstOrDefault(item =>
                string.Equals(Attr(item, "Extension"), Path.GetExtension(part).TrimStart('.'), StringComparison.OrdinalIgnoreCase)), "ContentType");
        }

        internal IEnumerable<string> RelatedParts(string from, string type) =>
            _relations.TryGetValue(from, out var values)
                ? values.Where(item => !item.External && (item.Type == type || item.Type == OfficeRelationship + type ||
                    item.Type == StrictRelationship + type)).Select(item => Normalize(from, item.Target))
                : [];

        internal HashSet<string> UniqueRelatedParts(string type) => Parts.SelectMany(source => RelatedParts(source, type))
            .GroupBy(target => target, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        private HashSet<string>? _exclusivelyRelated;
        internal bool IsExclusivelyRelated(string part) =>
            (_exclusivelyRelated ??= LocalRelationships().GroupBy(edge => edge.Target, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)).Contains(part);

        internal string? ExternalHyperlink(string from, string relationshipId)
            => ExternalRelationship(from, relationshipId, "hyperlink");

        internal string? ExternalRelationship(string from, string relationshipId, string type)
            => _relations.TryGetValue(from, out var edges)
                ? edges.FirstOrDefault(edge => edge.Id == relationshipId && edge.External &&
                    (edge.Type == type || edge.Type == OfficeRelationship + type || edge.Type == StrictRelationship + type))?.Target : null;

        internal void PreserveExternal(string from, string id) => _preservedExternal.Add((from, id));

        internal XElement Xml(string name, bool mainDocument = false) => TryXml(name, mainDocument) ??
            throw new InvalidDataException($"Office 包缺少部件 {name}。");

        internal XElement? TryXml(string name, bool mainDocument = false)
        {
            _token.ThrowIfCancellationRequested();
            if (!_parts.TryGetValue(name, out var entry))
                return null;
            _readParts.Add(name);
            using var payload = new MemoryStream((int)entry.Length);
            using (var input = entry.Open())
            {
                byte[] buffer = new byte[64 * 1024];
                for (int read; (read = input.Read(buffer)) != 0;)
                {
                    _token.ThrowIfCancellationRequested();
                    if (payload.Length + read > entry.Length)
                        throw new InvalidDataException("Office 部件展开长度与声明不一致。");
                    payload.Write(buffer, 0, read);
                }
            }
            if (payload.Length != entry.Length)
                throw new InvalidDataException("Office 部件已截断。");
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = PartBudget };
            payload.Position = 0;
            using (var check = XmlReader.Create(payload, settings))
            {
                int nodes = 0, maximumDepth = 96;
                while (check.Read())
                {
                    if (mainDocument && check.Depth == 0 && check.NodeType == XmlNodeType.Element && check.LocalName == "document" &&
                        (check.NamespaceURI == W.NamespaceName || check.NamespaceURI == StrictWordNamespace))
                        maximumDepth += 3 * (TextTableHierarchy.MaximumDepth - 1); // Each nested table adds w:tbl, w:tr and w:tc.
                    if (check.Depth > maximumDepth || ++nodes > 6_000_000)
                        throw new InvalidDataException("Office XML 超出结构预算。");
                    if ((nodes & 2047) == 0)
                        _token.ThrowIfCancellationRequested();
                }
            }
            payload.Position = 0;
            using var reader = XmlReader.Create(payload, settings);
            return XElement.Load(reader, LoadOptions.PreserveWhitespace);
        }

        internal RasterAsset ReadRaster(string path)
        {
            _token.ThrowIfCancellationRequested();
            if (!_parts.TryGetValue(path, out var entry))
                throw new InvalidDataException("图片部件不存在。");
            if (entry.Length is <= 0 or > RasterAsset.MaximumImageBytes)
                throw new InvalidDataException("图片部件超出文件预算。");
            using var input = entry.Open();
            var bytes = GC.AllocateUninitializedArray<byte>((int)entry.Length);
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1)
                throw new InvalidDataException("图片部件长度与声明不一致。");
            var image = RasterAsset.Read(bytes);
            _readParts.Add(path);
            return image;
        }

        internal byte[] ReadEmbeddedPart(string path, int limit, bool allowEmpty = false)
        {
            CheckCancellation();
            if (!_parts.TryGetValue(path, out var entry) || entry.Length == 0 && !allowEmpty || entry.Length > limit)
                throw new InvalidDataException("嵌入的 Office 部件缺失或超出预算。");
            using var input = entry.Open();
            var bytes = GC.AllocateUninitializedArray<byte>((int)entry.Length);
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1)
                throw new InvalidDataException("嵌入的 Office 部件长度与声明不一致。");
            _readParts.Add(path);
            return bytes;
        }

        public void Dispose()
        {
            _zip.Dispose();
            _stream.Dispose();
        }

        private static string? ParentPart(string name)
        {
            if (string.Equals(name, "_rels/.rels", StringComparison.OrdinalIgnoreCase))
                return "";
            int index = name.LastIndexOf("/_rels/", StringComparison.OrdinalIgnoreCase);
            return index >= 0 ? name[..(index + 1)] + name[(index + 7)..^5] : null;
        }

        private static string Normalize(string from, string target)
        {
            if (target.Length == 0 || target.Contains('\\') || target.Contains('?') || target.Contains('#') || target.Contains(':'))
                throw new InvalidDataException("Office 包包含无效的内部关系目标。");
            int separator = from.LastIndexOf('/');
            var resolved = new List<string>();
            string relative = target.StartsWith('/') || separator < 0 ? target.TrimStart('/') : from[..(separator + 1)] + target;
            foreach (var encoded in relative.Split('/'))
            {
                var part = Uri.UnescapeDataString(encoded);
                if (part == "..")
                {
                    if (resolved.Count == 0)
                        throw new InvalidDataException("Office 内部关系越过包根目录。");
                    resolved.RemoveAt(resolved.Count - 1);
                }
                else if (part != ".")
                {
                    if (part.Length == 0 || part.IndexOfAny(['/', '\\', ':', '?', '#', '\0']) >= 0)
                        throw new InvalidDataException("Office 包包含无效部件路径。");
                    resolved.Add(part);
                }
            }
            return string.Join('/', resolved);
        }

        private sealed record PackageRelationship(string Id, string Type, string Target, bool External);
    }

    private sealed class PackageWriter(Stream target, Guid documentId, CancellationToken token) : IDisposable
    {
        private readonly ZipArchive _zip = new(target, ZipArchiveMode.Create, leaveOpen: true);
        private readonly XElement _types = new(Types + "Types",
            new XElement(Types + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(Types + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")));
        private readonly XElement _identities = new(Id + "identities", IdentityItem("document", documentId));
        private readonly HashSet<RasterFormat> _declared = [];
        private readonly HashSet<string> _writtenAssets = new(StringComparer.Ordinal);
        private string? _main;

        internal void CheckCancellation() => token.ThrowIfCancellationRequested();
        internal CancellationToken Cancellation => token;
        internal void Identity(string key, Guid id) => _identities.Add(IdentityItem(key, id));
        private static XElement IdentityItem(string key, Guid id) => new(Id + "object", new XAttribute("key", key), new XAttribute("id", id));

        internal void Main(string part, string contentType, XElement content)
        {
            _main = part;
            Add(part, content, contentType);
        }

        internal void Add(string name, XElement content, string? contentType = null)
        {
            token.ThrowIfCancellationRequested();
            if (contentType is not null)
                _types.Add(new XElement(Types + "Override", new XAttribute("PartName", "/" + name), new XAttribute("ContentType", contentType)));
            using var stream = _zip.CreateEntry(name, CompressionLevel.Fastest).Open();
            using var xml = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false) });
            content.Save(xml);
        }

        internal void AddEmbeddedPart(string name, ReadOnlySpan<byte> content, string contentType)
        {
            CheckCancellation();
            _types.Add(new XElement(Types + "Override", new XAttribute("PartName", "/" + name), new XAttribute("ContentType", contentType)));
            using var stream = _zip.CreateEntry(name, CompressionLevel.Fastest).Open();
            stream.Write(content);
        }

        internal void Relationships(string part, params (string Id, string Type, string Target)[] edges)
            => Relationships(part, edges, []);

        internal void Relationships(string part, IReadOnlyList<(string Id, string Type, string Target)> local,
            IReadOnlyList<(string Id, string Type, string Target)> external)
        {
            int slash = part.LastIndexOf('/');
            var file = part[..(slash + 1)] + "_rels/" + part[(slash + 1)..] + ".rels";
            Add(file, new XElement(Relations + "Relationships",
                local.Select(edge => WriteRelationship(edge, false)), external.Select(edge => WriteRelationship(edge, true))));

            static XElement WriteRelationship((string Id, string Type, string Target) edge, bool external)
                => new(Relations + "Relationship", new XAttribute("Id", edge.Id),
                    new XAttribute("Type", edge.Type.Contains("://", StringComparison.Ordinal) ? edge.Type : OfficeRelationship + edge.Type),
                    new XAttribute("Target", edge.Target), external ? new XAttribute("TargetMode", "External") : null);
        }

        internal string Raster(string assetFolder, RasterAsset asset)
        {
            token.ThrowIfCancellationRequested();
            string extension = asset.Format == RasterFormat.Png ? "png" : "jpg";
            string filename = $"{asset.Id:N}.{extension}";
            string target = assetFolder + "/" + filename;
            if (_declared.Add(asset.Format))
                _types.Add(new XElement(Types + "Default", new XAttribute("Extension", extension),
                    new XAttribute("ContentType", asset.Format == RasterFormat.Png ? "image/png" : "image/jpeg")));
            if (_writtenAssets.Add(target))
            {
                using var stream = _zip.CreateEntry(target, CompressionLevel.Fastest).Open();
                stream.Write(asset.Bytes.AsSpan());
            }
            return filename;
        }

        internal void CompleteChartTemplate()
        {
            Relationships("", ("rId1", "officeDocument", _main ?? throw new InvalidOperationException()));
            Add("[Content_Types].xml", _types);
        }

        internal void Complete(bool markAsFinal)
        {
            Add("jalium/identities.xml", _identities);
            var parts = new List<(string Id, string Type, string Target)>
            {
                ("rId1", "officeDocument", _main ?? throw new InvalidOperationException()),
                ("rId2", IdentityRelationship, "jalium/identities.xml")
            };
            if (markAsFinal)
            {
                const string custom = "docProps/custom.xml";
                Add(custom, PresentationFinalProperties(), "application/vnd.openxmlformats-officedocument.custom-properties+xml");
                parts.Add(("rId3", "custom-properties", custom));
            }
            Relationships("", parts, []);
            Add("[Content_Types].xml", _types);
        }

        public void Dispose() => _zip.Dispose();
    }
}
