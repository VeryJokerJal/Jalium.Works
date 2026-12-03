using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using PdfModel = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private static readonly HashSet<string> CompositionTrailerKeys = new(StringComparer.Ordinal) { "Size", "Root", "Info", "ID" };
    private static readonly HashSet<string> StructuralTrailerKeys = new(StringComparer.Ordinal)
        { "Encrypt", "Prev", "XRefStm", "DocChecksum", "AdditionalStreams", "Type", "Length", "Filter", "DecodeParms", "Index", "W" };
    private static readonly HashSet<string> CompositionCatalogKeys = new(StringComparer.Ordinal) { "Type", "Pages" };
    private static readonly string[] PreservedCatalogValues =
        ["Outlines", "Dests", "Names", "OpenAction", "PageMode", "PageLayout", "ViewerPreferences", "Lang", "Metadata", "Version"];
    private static readonly HashSet<string> CompositionPageTreeKeys = new(StringComparer.Ordinal)
        { "Type", "Parent", "Count", "Kids", "Resources", "MediaBox", "CropBox", "Rotate" };
    private static readonly HashSet<string> CompositionPageKeys = new(StringComparer.Ordinal)
        { "Type", "Parent", "Resources", "MediaBox", "CropBox", "Rotate", "Contents", "Group", "BleedBox", "TrimBox", "ArtBox",
            "Metadata", "VP", "OutputIntents" };
    private static readonly string[] PreservedPageValues =
        ["Contents", "Group", "BleedBox", "TrimBox", "ArtBox", "Lang", "Metadata", "VP", "OutputIntents"];
    private static readonly string[] ExcerptInfoValues = ["Author", "Subject", "Keywords"];

    internal static bool TryComposePages(ImmutableArray<PdfModel> sources, ImmutableArray<PdfPagePlacement> pages,
        string title, [NotNullWhen(true)] out PdfPageComposition? result, CancellationToken token, bool allowLoss = false,
        bool pagePreview = false)
    {
        token.ThrowIfCancellationRequested();
        result = null;
        try
        {
            var inputs = new NativePdfStructure[sources.Length];
            for (int index = 0; index < sources.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var bytes = ImmutableCollectionsMarshal.AsArray(sources[index].Bytes)!;
                if (bytes.Length < 20) return false;
                var reader = OpenForPageManagement(bytes, token);
                try { _ = reader.Read(); }
                catch (InvalidDataException)
                {
                    if (TryValidateProtectedInput(bytes, token)) throw PdfPageComposer.ProtectedComposition();
                    return false;
                }
                inputs[index] = reader;
            }

            foreach (var placement in pages)
                if (placement.PageNumber > inputs[placement.SourceIndex]._pages.Count)
                    throw new ArgumentOutOfRangeException(nameof(pages), $"第 {placement.SourceIndex + 1} 个文件中没有第 {placement.PageNumber} 页。");

            int origin = pages[0].SourceIndex;
            bool oneSource = pages.All(page => page.SourceIndex == origin);
            bool complete = !pagePreview && oneSource && pages.Length == inputs[origin]._pages.Count;
            var preview = new SavePreview(DocumentFormat.Pdf, []);
            if (complete && !pages.Where((page, index) => page.PageNumber != index + 1 || page.ClockwiseTurns != 0 ||
                    page.Crop is not null).Any())
            {
                result = new(new PdfModel(Guid.NewGuid(), sources[origin].Bytes), pages.Length, preview);
                return true;
            }

            if (!pagePreview)
                foreach (int index in pages.Select(page => page.SourceIndex).Distinct())
                    if (inputs[index]._signatureSensitive) throw PdfPageComposer.SignedComposition();

            if (complete)
            {
                var input = inputs[origin];
                if (input.TryRewriteComplete(pages, allowLoss, out var preserved, out var retainedPreview))
                {
                    result = new(new PdfModel(Guid.NewGuid(), ImmutableCollectionsMarshal.AsImmutableArray(preserved)), pages.Length, retainedPreview);
                    return true;
                }
                if (input.HasObjectStreamCollections) return false;
            }

            var retainedCatalog = complete && inputs.Length == 1 ? inputs[origin].ReadNavigationCatalogForComposition() : null;
            var omittedStructure = new bool[inputs.Length];
            var omittedArticles = new bool[inputs.Length];
            var extensions = new Dictionary<string, SortedDictionary<(int Version, int Level), ExcerptExtension>>(StringComparer.Ordinal);
            var excludedObjects = new HashSet<CompositionObject>();
            string version = "1.7";
            if (complete)
            {
                if (retainedCatalog is null && inputs.Any(input => !input.HasPlainCompositionCatalog())) return false;
            }
            else
            {
                var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
                foreach (var input in inputs)
                {
                    if (input.ReadCompositionCatalog(allowHistory: true, allowPdf20: true, allowHybridAttachments: true,
                            omitPrivateTrailerValues: true) is not { } catalog) return false;
                    if (input.ReadEffectiveCompositionVersion(catalog) == 20) version = "2.0";
                }
                var conflictingPdf17Prefixes = version == "1.7" ? new HashSet<string>(StringComparer.Ordinal) : null;
                foreach (var placements in pages.GroupBy(page => page.SourceIndex))
                {
                    var input = inputs[placements.Key];
                    if (input.ReadExcerptCatalog(out var dynamicXfaStreams) is not { } catalog ||
                        !input.TryCollectExcerptExtensions(placements.Key, catalog, extensions, conflictingPdf17Prefixes)) return false;
                    omittedStructure[placements.Key] = catalog.ContainsKey("StructTreeRoot");
                    bool discardedArticles = false;
                    if (catalog.TryGetValue("Threads", out var threads))
                    {
                        omittedArticles[placements.Key] = true;
                        discardedArticles = input.VerifyExcerptArticles(threads);
                    }
                    var selectedObjects = placements.Select(page => input.GetPageObject(input._pageReferences[page.PageNumber - 1])).ToArray();
                    if (dynamicXfaStreams is not null)
                    {
                        foreach (var page in selectedObjects) input.VerifyExcerptBasePageContent(page);
                        foreach (var reference in dynamicXfaStreams) excludedObjects.Add(new(placements.Key, reference));
                    }
                    bool discardedValidationData = catalog.TryGetValue("DSS", out var validationStore);
                    if (discardedValidationData)
                        foreach (var reference in input.ReadExcerptValidationStore(validationStore))
                            excludedObjects.Add(new(placements.Key, reference));
                    var hybridAttachments = input.ReadHybridAttachments();
                    foreach (var attachment in hybridAttachments)
                        excludedObjects.Add(new(placements.Key, attachment.Reference));
                    bool discardedFiles = input.ContainsExcerptAssociatedFiles(catalog);
                    bool discardedActions = catalog.TryGetValue("AA", out var documentActions) &&
                        input.VerifyExcerptAdditionalActions(documentActions, document: true);
                    NativePdfReference? partRoot = catalog.TryGetValue("DPartRoot", out var partValue)
                        ? input.ReadExcerptPartRoot(partValue) : null;
                    foreach (var selectedObject in selectedObjects)
                    {
                        discardedFiles |= input.ContainsExcerptAssociatedFiles(selectedObject);
                        if (selectedObject.TryGetValue("AA", out var pageActions))
                            discardedActions |= input.VerifyExcerptAdditionalActions(pageActions, document: false);
                        if (selectedObject.TryGetValue("PresSteps", out var presentation))
                        {
                            input.VerifyExcerptPresentation(presentation);
                            discardedActions = true;
                        }
                        if (selectedObject.TryGetValue("DPart", out var node)) input.VerifyExcerptPagePart(node, partRoot);
                    }
                    PdfPageComposer.AddCompositionNotices(notices, placements.Key, catalog.ContainsKey,
                        selectedObjects.Any(page => page.ContainsKey("Annots")),
                        complete: false, reordered: false, discardedArticles, discardedFiles, discardedActions,
                        discardedDocumentStructure: partRoot is not null || catalog.ContainsKey("Legal") || catalog.ContainsKey("SpiderInfo"),
                        discardedValidationData: discardedValidationData,
                        discardedSeparations: input.VerifyExcerptSeparations(placements.Select(page => input._pageReferences[page.PageNumber - 1])),
                        discardedObjectStreamCollections: input.HasObjectStreamCollections,
                        discardedHybridAttachments: hybridAttachments.Count != 0);
                }
                if (conflictingPdf17Prefixes is not null)
                {
                    conflictingPdf17Prefixes.UnionWith(extensions.Where(entry => entry.Value.Count > 1).Select(entry => entry.Key));
                    foreach (string prefix in conflictingPdf17Prefixes.Order(StringComparer.Ordinal))
                    {
                        extensions.Remove(prefix);
                        notices.Add(new("PDF-EXTENSIONS", "合并输出", CompatibilityImpact.PotentialLoss,
                            $"PDF 1.7 合并会移除冲突的扩展声明 /{NativePdfSyntax.EncodeName(prefix)}。依赖该扩展的内容可能无法正确显示。"));
                    }
                }
                preview = new SavePreview(DocumentFormat.Pdf, notices.ToImmutable());
            }
            var selected = pages.Select(page => inputs[page.SourceIndex].ReadCompositionPage(page,
                retainedCatalog is not null, omitAnnotations: !complete, omittedStructure[page.SourceIndex],
                omittedArticles[page.SourceIndex])).ToArray();
            if (preview.RequiresConfirmation && !allowLoss) throw new CompatibilityException(preview);
            byte[] bytesOut = new PageCompositionWriter(inputs, token, retainedCatalog, extensions, excludedObjects)
                .Write(selected, title, version, complete, oneSource && !pagePreview ? origin : null);
            result = new(new PdfModel(Guid.NewGuid(), ImmutableCollectionsMarshal.AsImmutableArray(bytesOut)), pages.Length, preview);
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    private Dictionary<string, NativePdfValueRange>? ReadCompositionCatalog(bool allowHistory = false, bool allowPdf20 = false,
        bool allowHybridAttachments = false, ArrayBufferWriter<byte>? preservedTrailerText = null, bool omitPrivateTrailerValues = false)
    {
        const int maximumPrivateTrailerBytes = 65_536;
        var trailer = _trailer!;
        if (!allowPdf20 && HeaderVersion[0] != '1') return null;
        int privateTrailerBytes = 0;
        List<NativePdfReferenceOccurrence>? references = null;
        foreach (var (key, value) in trailer)
        {
            if (CompositionTrailerKeys.Contains(key) || allowHistory && key == "Prev") continue;
            if (key == "DocChecksum" && IsOfficeTrailerChecksum(value)) continue;
            if (allowHybridAttachments && key == "AdditionalStreams" && CursorFor(value).Next == '[') continue;
            // A direct null is equivalent to an absent dictionary entry (ISO 32000, 7.3.9).
            var cursor = CursorFor(value);
            if (cursor.TryKeyword("null"u8) && cursor.AtEnd) continue;
            if (preservedTrailerText is null && !omitPrivateTrailerValues || StructuralTrailerKeys.Contains(key)) return null;
            var name = Encoding.ASCII.GetBytes(" /" + NativePdfSyntax.EncodeName(key) + " ");
            int length = value.End - value.Start;
            if (length + name.Length > maximumPrivateTrailerBytes - privateTrailerBytes) return null;
            references ??= [];
            references.Clear();
            cursor.SkipValue(references: references);
            if (!cursor.AtEnd) return null;
            // Full rewrites preserve object IDs. Excerpts omit private trailer entries, and
            // their references still have to resolve to current objects in the source.
            foreach (var reference in references) _ = GetEntry(reference.Reference);
            privateTrailerBytes += name.Length + length;
            if (preservedTrailerText is not null)
            {
                preservedTrailerText.Write(name);
                preservedTrailerText.Write(_input.Span[value.Start..value.End]);
            }
        }
        _ = ReadPermanentFileId();
        return GetPageObject(ReadReference(Required(trailer, "Root")));
    }

    private int ReadEffectiveCompositionVersion(Dictionary<string, NativePdfValueRange> catalog)
    {
        var header = HeaderVersion;
        int version = header[0] == '2' ? 20 : 10 + header[2] - '0';
        return catalog.TryGetValue("Version", out var declaration)
            ? Math.Max(version, ReadCompositionVersionName(declaration))
            : version;
    }

    private int ReadCompositionVersionName(NativePdfValueRange value)
    {
        string name = ReadName(value);
        if (name == "2.0") return 20;
        if (name.Length == 3 && name[0] == '1' && name[1] == '.' && name[2] is >= '0' and <= '7')
            return 10 + name[2] - '0';
        throw Invalid();
    }

    private bool HasPlainCompositionCatalog() => ReadCompositionCatalog() is { } catalog &&
        catalog.Keys.All(CompositionCatalogKeys.Contains);

    private Dictionary<string, NativePdfValueRange>? ReadNavigationCatalogForComposition()
    {
        var catalog = ReadCompositionCatalog();
        if (catalog is null || catalog.Keys.Any(key => !CompositionCatalogKeys.Contains(key) &&
                !PreservedCatalogValues.Contains(key))) return null;
        if (catalog.TryGetValue("Names", out var names) && ReadDictionary(names).Keys.Any(key => key != "Dests")) return null;
        return catalog;
    }

    private CompositionPage ReadCompositionPage(PdfPagePlacement placement, bool keepNavigation, bool omitAnnotations,
        bool omitStructure, bool omitArticleBeads)
    {
        int index = placement.PageNumber - 1;
        var reference = _pageReferences[index];
        var fields = GetPageObject(reference);
        foreach (var (key, value) in fields)
        {
            if (CompositionPageKeys.Contains(key) || (keepNavigation || omitAnnotations) && key == "Annots" ||
                omitArticleBeads && key == "B" || omitAnnotations && key is ("AF" or "AA" or "DPart" or "PresSteps" or "SeparationInfo") ||
                omitAnnotations && key is ("Tabs" or "UserUnit") || omitStructure && key is ("StructParents" or "StructParent" or "Lang"))
                continue;
            if (!omitAnnotations || !MayOmitExcerptPageValue(key, value)) throw Invalid();
        }
        if (fields.TryGetValue("Annots", out var annotations))
        {
            if (keepNavigation) VerifyLinkAnnotations(annotations);
            else VerifyOmittedAnnotations(annotations);
        }
        if (fields.TryGetValue("Tabs", out var tabs) && ReadName(tabs) is not ("S" or "R" or "C" or "A" or "W"))
            throw Invalid();
        if (fields.TryGetValue("Metadata", out var metadataValue)) VerifyExcerptMetadata(metadataValue);
        if (fields.TryGetValue("VP", out var viewports)) VerifyExcerptViewports(viewports);
        if (fields.TryGetValue("OutputIntents", out var intents)) VerifyOutputIntents(intents);
        var inherited = fields;
        NativePdfValueRange? media = null, crop = null, resources = null;
        while (true)
        {
            if (media is null && inherited.TryGetValue("MediaBox", out var frame)) media = frame;
            if (crop is null && inherited.TryGetValue("CropBox", out var area)) crop = area;
            if (resources is null && inherited.TryGetValue("Resources", out var assets)) resources = assets;
            if (!inherited.TryGetValue("Parent", out var parent)) break;
            inherited = GetPageObject(ReadReference(parent));
            if (!inherited.Keys.All(CompositionPageTreeKeys.Contains)) throw Invalid();
        }

        var metadata = _pages[index];
        if (media is null) throw Invalid();
        if (resources is { } resourceValue) _ = ReadDictionary(resourceValue);
        int rotation = ((metadata.Rotation + 90 * placement.ClockwiseTurns) % 360 + 360) % 360;
        // Imported pages use the declared CropBox coordinates and the default user unit.
        NativePdfBox? transformed = placement.Crop is { } insets
            ? PdfPageComposer.ApplyCrop(crop is { } originalCrop ? ReadBox(originalCrop) : metadata.MediaBox, insets) : null;
        return new(placement.SourceIndex, reference, fields, media.Value, crop, resources, transformed, rotation);
    }

    private void VerifyLinkAnnotations(NativePdfValueRange annotations)
    {
        var cursor = Cursor(annotations.Start, annotations.End);
        cursor.OpenArray();
        while (!cursor.TryCloseArray())
        {
            var annotation = ReadObject(cursor.ReadReference());
            if (annotation.Stream is not null || !IsNavigationLink(annotation.Fields)) throw Invalid();
        }
        if (!cursor.AtEnd) throw Invalid();
    }

    private bool IsNavigationLink(Dictionary<string, NativePdfValueRange> fields)
    {
        if (fields.TryGetValue("Type", out var type) && ReadName(type) != "Annot" ||
            ReadName(Required(fields, "Subtype")) != "Link" || fields.ContainsKey("AA")) return false;
        bool hasDestination = fields.ContainsKey("Dest");
        if (!fields.TryGetValue("A", out var action)) return hasDestination;
        var entries = ReadDictionary(action);
        return !hasDestination && ReadName(Required(entries, "S")) is "GoTo" or "URI";
    }

    private readonly record struct CompositionPage(int Source, NativePdfReference Reference,
        Dictionary<string, NativePdfValueRange> Fields, NativePdfValueRange Media, NativePdfValueRange? Crop,
        NativePdfValueRange? Resources, NativePdfBox? TransformedCrop, int Rotation);

    private readonly record struct CompositionObject(int Source, NativePdfReference Reference);

    private sealed class PageCompositionWriter(NativePdfStructure[] sources, CancellationToken token,
        Dictionary<string, NativePdfValueRange>? retainedCatalog,
        Dictionary<string, SortedDictionary<(int Version, int Level), ExcerptExtension>> extensions,
        HashSet<CompositionObject> excludedObjects)
    {
        private readonly MemoryStream _output = new CompositionBuffer();
        private readonly ArrayBufferWriter<byte> _body = new();
        private readonly Dictionary<CompositionObject, int> _ids = [];
        private readonly List<CompositionObject> _pending = [];
        private readonly List<NativePdfReferenceOccurrence> _references = [];
        private NativePdfObjects _pdf = null!;
        private int _pageTree;
        private int _objectCount;

        internal byte[] Write(CompositionPage[] pages, string title, string version, bool complete, int? origin)
        {
            using var output = _output;
            _pdf = new(output, token);
            int root = Reserve();
            _pageTree = Reserve();
            var pageIds = pages.Select(_ => Reserve()).ToArray();
            if (retainedCatalog is not null)
                for (int i = 0; i < pages.Length; i++)
                    _ids.Add(new(pages[i].Source, pages[i].Reference), pageIds[i]);
            _pdf.Begin(version);
            WriteCatalog(root);
            _pdf.Object(_pageTree, $"<< /Type /Pages /Count {pages.Length} /Kids [{string.Join(" ", pageIds.Select(id => $"{id} 0 R"))}] >>");
            for (int index = 0; index < pages.Length; index++) WritePage(pageIds[index], pages[index]);
            int info = WriteInfo(title, complete, origin);
            for (int index = 0; index < _pending.Count; index++) WriteCopiedObject(_pending[index]);
            string? permanent = complete && origin is { } source ? sources[source].ReadPermanentFileId() : null;
            string? current = null;
            if (permanent is not null)
            {
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(output.GetBuffer().AsSpan(0, checked((int)output.Length)), hash);
                current = Convert.ToHexString(hash[..16]);
            }
            _pdf.Finish(root, info, permanent, current);
            token.ThrowIfCancellationRequested();
            return output.ToArray();
        }

        private void WriteCatalog(int id)
        {
            _body.Clear();
            Ascii($"<< /Type /Catalog /Pages {_pageTree} 0 R");
            if (retainedCatalog is not null)
                foreach (string key in PreservedCatalogValues)
                    if (retainedCatalog.TryGetValue(key, out var value)) WriteEntry(0, key, value);
            if (extensions.Count != 0)
            {
                Ascii(" /Extensions << /Type /Extensions");
                foreach (var (name, declarations) in extensions.OrderBy(item => item.Key, StringComparer.Ordinal))
                {
                    Ascii(" /" + NativePdfSyntax.EncodeName(name) + " ");
                    bool multiple = declarations.Count > 1;
                    if (multiple) Ascii("[ ");
                    foreach (var declaration in declarations.Values)
                    {
                        WriteValue(declaration.Source, declaration.Value);
                        if (multiple) Ascii(" ");
                    }
                    if (multiple) Ascii("]");
                }
                Ascii(" >>");
            }
            Ascii(" >>");
            _pdf.RawObject(id, _body.WrittenSpan);
        }

        private void WritePage(int id, CompositionPage page)
        {
            token.ThrowIfCancellationRequested();
            _body.Clear();
            Ascii($"<< /Type /Page /Parent {_pageTree} 0 R");
            WriteEntry(page.Source, "MediaBox", page.Media);
            if (page.TransformedCrop is { } transformed)
                Ascii($" /CropBox [{Coordinate(transformed.Left)} {Coordinate(transformed.Bottom)} {Coordinate(transformed.Right)} {Coordinate(transformed.Top)}]");
            else if (page.Crop is { } crop)
                WriteEntry(page.Source, "CropBox", crop);
            if (page.Rotation != 0) Ascii($" /Rotate {page.Rotation}");
            if (page.Resources is { } resources)
                WriteEntry(page.Source, "Resources", resources);
            else
                Ascii(" /Resources << >>");
            foreach (string key in PreservedPageValues)
                if (page.Fields.TryGetValue(key, out var value))
                    WriteEntry(page.Source, key, value);
            if (retainedCatalog is not null && page.Fields.TryGetValue("Annots", out var annotations))
                WriteEntry(page.Source, "Annots", annotations);
            Ascii(" >>");
            _pdf.RawObject(id, _body.WrittenSpan);
        }

        private int WriteInfo(string title, bool complete, int? origin)
        {
            int sourceIndex = origin.GetValueOrDefault();
            var source = origin.HasValue ? sources[sourceIndex] : null;
            var original = source?.ReadCompositionInfo();
            if (complete)
            {
                if (original is null) return 0;
                if (original.Reference is { } reference) return MapObject(new(sourceIndex, reference));
                _body.Clear();
                WriteValue(sourceIndex, original.Body);
                int existingId = Reserve();
                _pdf.RawObject(existingId, _body.WrittenSpan);
                return existingId;
            }

            if (title?.Length > 65_536) throw Invalid();
            _body.Clear();
            Ascii("<< /Creator (Jalium Works) /Title " + NativePdfSyntax.UnicodeString(string.IsNullOrWhiteSpace(title) ? "Jalium Works" : title.Trim()));
            if (source is not null && original is not null)
                foreach (string key in ExcerptInfoValues)
                    if (original.Fields.TryGetValue(key, out var value) && source.ReadCompositionText(value) is { } text)
                        WriteEntry(sourceIndex, key, text);
            Ascii(" >>");
            int id = Reserve();
            _pdf.RawObject(id, _body.WrittenSpan);
            return id;
        }

        private void WriteEntry(int sourceIndex, string key, NativePdfValueRange value)
        {
            Ascii(" /" + key + " ");
            WriteValue(sourceIndex, value);
        }

        private void WriteValue(int sourceIndex, NativePdfValueRange value)
        {
            var source = sources[sourceIndex];
            var cursor = source.Cursor(value.Start, value.End);
            _references.Clear();
            cursor.SkipValue(references: _references);
            if (!cursor.AtEnd) throw Invalid();
            Rewrite(sourceIndex, value);
        }

        private void WriteCopiedObject(CompositionObject item)
        {
            token.ThrowIfCancellationRequested();
            var source = sources[item.Source];
            var cursor = source.OpenEntry(source.GetEntry(item.Reference));
            cursor.SkipTrivia();
            int start = cursor.Position;
            _references.Clear();
            NativePdfValueRange? stream = null;
            int end;
            if (cursor.AtDictionary)
            {
                var fields = cursor.ReadDictionary(_references);
                end = cursor.Position;
                if (fields.ContainsKey("ByteRange")) throw Invalid();
                if (fields.TryGetValue("Type", out var type) && source._input.Span[type.Start] == '/')
                {
                    string name = source.ReadName(type);
                    if (name is "Sig" or "Catalog" or "Page" or "Pages" ||
                        name == "Annot" && (retainedCatalog is null || !source.IsNavigationLink(fields))) throw Invalid();
                }
                if (cursor.TryKeyword("stream"u8))
                {
                    if (fields.ContainsKey("F") || fields.ContainsKey("FFilter") || fields.ContainsKey("FDecodeParms"))
                        throw Invalid();
                    stream = cursor.ReadStreamRange(source.ReadStreamLength(Required(fields, "Length")));
                }
            }
            else
            {
                cursor.SkipValue(references: _references);
                end = cursor.Position;
            }
            cursor.ExpectKeyword("endobj"u8);
            _body.Clear();
            Rewrite(item.Source, new(start, end));
            int id = _ids[item];
            if (stream is { } payload)
                _pdf.RawObject(id, _body.WrittenSpan, source._input.Span[payload.Start..payload.End], stream: true);
            else
                _pdf.RawObject(id, _body.WrittenSpan);
        }

        private void Rewrite(int sourceIndex, NativePdfValueRange value)
        {
            const int maximumValueBytes = 8 * 1024 * 1024;
            if (value.End - value.Start > maximumValueBytes - _body.WrittenCount) throw Invalid();
            var source = sources[sourceIndex]._input.Span;
            int start = value.Start;
            foreach (var reference in _references)
            {
                if (reference.Value.Start < start || reference.Value.End > value.End) throw Invalid();
                _body.Write(source[start..reference.Value.Start]);
                int id = MapObject(new(sourceIndex, reference.Reference));
                Ascii($"{id} 0 R");
                start = reference.Value.End;
            }
            _body.Write(source[start..value.End]);
        }

        private int MapObject(CompositionObject item)
        {
            if (_ids.TryGetValue(item, out int assigned)) return assigned;
            if (excludedObjects.Contains(item)) throw Invalid();
            var source = sources[item.Source];
            var entry = source.GetEntry(item.Reference);
            if (source._pageObjects.ContainsKey(entry.Number)) throw Invalid();
            int id = Reserve();
            _ids.Add(item, id);
            _pending.Add(item);
            return id;
        }

        private int Reserve()
        {
            if (++_objectCount >= MaximumObjects) throw Invalid();
            return _pdf.Reserve();
        }

        private void Ascii(string text) => _body.Write(Encoding.ASCII.GetBytes(text));

        private static string Coordinate(double value) => value.ToString("0.################", CultureInfo.InvariantCulture);
    }

    private sealed class CompositionBuffer : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > PdfPageComposer.MaximumBytes - Length) throw Invalid();
            base.Write(buffer);
        }
    }
}
