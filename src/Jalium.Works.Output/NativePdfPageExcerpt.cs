namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private static readonly HashSet<string> ExcerptCatalogKeys = new(StringComparer.Ordinal)
        { "Type", "Pages", "Outlines", "Dests", "Names", "OpenAction", "PageLabels", "PageMode", "PageLayout", "Version", "AcroForm", "Metadata",
            "StructTreeRoot", "MarkInfo", "Lang", "ViewerPreferences", "OCProperties", "OutputIntents", "Extensions",
            "Threads", "AF", "PieceInfo", "AA", "URI", "Collection", "Legal", "SpiderInfo", "NeedsRendering", "DPartRoot", "DSS" };
    private static readonly HashSet<string> CatalogKeysWithExternalSemantics = new(StringComparer.Ordinal)
        { "Requirements", "Perms" };
    private const int MaximumExcerptFields = 4_096;

    private Dictionary<string, NativePdfValueRange>? ReadExcerptCatalog(out HashSet<NativePdfReference>? dynamicXfaStreams)
    {
        dynamicXfaStreams = null;
        var catalog = ReadCompositionCatalog(allowHistory: true, allowPdf20: true, allowHybridAttachments: true,
            omitPrivateTrailerValues: true);
        if (catalog is null) return null;
        if (catalog.ContainsKey("Perms")) throw PdfPageComposer.SignedComposition();
        bool needsDynamicRendering = false;
        if (catalog.TryGetValue("NeedsRendering", out var needsRendering))
        {
            var cursor = OpenPageValue(needsRendering, out bool indirect);
            needsDynamicRendering = cursor.TryKeyword("true"u8);
            if (!needsDynamicRendering) cursor.ExpectKeyword("false"u8);
            FinishPageValue(ref cursor, indirect);
        }
        if (needsDynamicRendering) dynamicXfaStreams = [];
        if (catalog.TryGetValue("AcroForm", out var form)) VerifyExcerptForm(form, dynamicXfaStreams);
        else if (needsDynamicRendering) return null;
        foreach (var (key, value) in catalog)
            if (!ExcerptCatalogKeys.Contains(key) &&
                (CatalogKeysWithExternalSemantics.Contains(key) || !MayOmitPrivateCatalogValue(value))) return null;
        if (catalog.TryGetValue("StructTreeRoot", out var structure))
        {
            var tree = ReadDictionary(structure);
            if (ReadName(Required(tree, "Type")) != "StructTreeRoot") return null;
        }
        else if (catalog.TryGetValue("MarkInfo", out var markInfo))
        {
            // MarkInfo can explicitly record default flags without a logical structure tree.
            foreach (var (key, value) in ReadDictionary(markInfo))
            {
                if (key is not ("Marked" or "UserProperties")) return null;
                var flag = OpenPageValue(value, out bool indirect);
                if (!flag.TryKeyword("false"u8)) return null;
                FinishPageValue(ref flag, indirect);
            }
        }
        if (catalog.TryGetValue("ViewerPreferences", out var preferences)) _ = ReadDictionary(preferences);
        if (catalog.TryGetValue("Lang", out var language)) VerifyExcerptString(language);
        if (catalog.TryGetValue("Names", out var names)) VerifyExcerptNames(names);
        if (catalog.TryGetValue("PageMode", out var mode) && ReadName(mode) is not
            ("UseNone" or "UseOutlines" or "UseThumbs" or "FullScreen" or "UseOC" or "UseAttachments")) return null;
        if (catalog.TryGetValue("PageLayout", out var layout) && ReadName(layout) is not
            ("SinglePage" or "OneColumn" or "TwoColumnLeft" or "TwoColumnRight" or "TwoPageLeft" or "TwoPageRight")) return null;
        if (catalog.TryGetValue("OpenAction", out var action)) VerifyExcerptOpenAction(action);
        if (catalog.TryGetValue("PageLabels", out var labels)) _ = ReadDictionary(labels);
        if (catalog.TryGetValue("OCProperties", out var optionalContent)) VerifyOptionalContent(optionalContent);
        if (catalog.TryGetValue("OutputIntents", out var intents)) VerifyOutputIntents(intents);
        if (catalog.TryGetValue("PieceInfo", out var pieceInfo)) VerifyExcerptPieceInfo(pieceInfo);
        if (catalog.TryGetValue("Metadata", out var metadata)) VerifyExcerptMetadata(metadata);
        if (catalog.TryGetValue("URI", out var uri) && ReadDictionary(uri).TryGetValue("Base", out var baseUri))
            VerifyExcerptString(baseUri);
        if (catalog.TryGetValue("Collection", out var collection)) VerifyExcerptCollection(collection);
        if (catalog.TryGetValue("Legal", out var legal)) _ = ReadDictionary(legal);
        if (catalog.TryGetValue("SpiderInfo", out var capture)) _ = ReadDictionary(capture);
        return catalog;
    }

    private void VerifyExcerptString(NativePdfValueRange value, bool allowIndirect = true)
    {
        var text = OpenPageValue(value, out bool indirect);
        if (indirect && !allowIndirect || text.AtDictionary || text.Next is not ((byte)'(' or (byte)'<')) throw Invalid();
        text.SkipValue();
        FinishPageValue(ref text, indirect);
    }

    private void VerifyOptionalContent(NativePdfValueRange value)
    {
        var properties = ReadDictionary(value);
        _ = ReadDictionary(Required(properties, "D"));
        foreach (var reference in ReadExcerptReferenceArray(Required(properties, "OCGs")))
        {
            var group = ReadNonstreamObject(reference);
            if (ReadName(Required(group, "Type")) != "OCG" || !group.ContainsKey("Name")) throw Invalid();
        }
    }

    private void VerifyOutputIntents(NativePdfValueRange value)
    {
        var cursor = OpenPageValue(value, out bool indirect);
        cursor.OpenArray();
        bool found = false;
        while (!cursor.TryCloseArray())
        {
            found = true;
            cursor.SkipTrivia();
            int start = cursor.Position;
            cursor.SkipValue();
            var fields = ReadDictionary(new NativePdfValueRange(start, cursor.Position));
            if (fields.TryGetValue("Type", out var type) && ReadName(type) != "OutputIntent") throw Invalid();
            _ = ReadName(Required(fields, "S"));
            _ = Required(fields, "OutputConditionIdentifier");
            if (fields.TryGetValue("DestOutputProfile", out var profile) && ReadObject(ReadReference(profile)).Stream is null)
                throw Invalid();
        }
        FinishPageValue(ref cursor, indirect);
        if (!found) throw Invalid();
    }

    private bool MayOmitExcerptPageValue(string key, NativePdfValueRange value)
    {
        switch (key)
        {
            case "PieceInfo":
                VerifyExcerptPieceInfo(value);
                return true;
            case "Dur":
            case "PZ":
                var duration = OpenPageValue(value, out bool indirect);
                if (duration.ReadReal() < 0) throw Invalid();
                FinishPageValue(ref duration, indirect);
                return true;
            case "Trans":
            case "BoxColorInfo":
                _ = ReadDictionary(value);
                return true;
            case "Thumb":
                if (ReadObject(ReadReference(value)).Stream is null) throw Invalid();
                return true;
            case "TemplateInstantiated":
                _ = ReadName(value);
                return true;
            default:
                return key != "B" && IsSelfContainedExcerptValue(value);
        }
    }

    private void VerifyExcerptPieceInfo(NativePdfValueRange value)
    {
        foreach (var piece in ReadDictionary(value).Values)
            VerifyExcerptString(Required(ReadDictionary(piece), "LastModified"));
    }

    private bool ContainsExcerptAssociatedFiles(Dictionary<string, NativePdfValueRange> fields)
    {
        if (!fields.TryGetValue("AF", out var value)) return false;
        var files = ReadExcerptReferenceArray(value);
        foreach (var reference in files)
        {
            var file = ReadNonstreamObject(reference);
            if (file.TryGetValue("Type", out var type) && ReadName(type) != "Filespec") throw Invalid();
            if (file.TryGetValue("F", out var name)) VerifyExcerptString(name);
            else VerifyExcerptString(Required(file, "UF"));
            if (file.TryGetValue("AFRelationship", out var relationship)) _ = ReadName(relationship);
            if (file.TryGetValue("EF", out var embedded))
                foreach (var stream in ReadDictionary(embedded).Values)
                    if (ReadObject(ReadReference(stream)).Stream is null) throw Invalid();
        }
        return files.Count != 0;
    }

    private bool MayOmitPrivateCatalogValue(NativePdfValueRange value)
    {
        var cursor = CursorFor(value);
        if (!cursor.AtReference) return IsSelfContainedExcerptValue(value);

        // An excerpt can discard one indirect scalar or a second reference to its document info.
        // Other containers can carry page, resource, or action state.
        var reference = ReadReference(value);
        if (_pageObjects.ContainsKey(reference.Object)) return false;
        if (_trailer!.TryGetValue("Info", out var info) && CursorFor(info).AtReference && ReadReference(info) == reference)
            return ReadCompositionInfo() is { } documentInfo && IsSelfContainedExcerptValue(documentInfo.Body);
        cursor = OpenEntry(GetEntry(reference));
        if (cursor.AtDictionary || cursor.Next == '[' || cursor.AtReference) return false;
        int start = cursor.Position;
        cursor.SkipValue();
        if (cursor.Position - start > 65_536) return false;
        FinishPageValue(ref cursor, indirect: true);
        return true;
    }

    private bool IsSelfContainedExcerptValue(NativePdfValueRange value)
    {
        if (value.End - value.Start > 65_536) return false;
        var cursor = CursorFor(value);
        var references = new List<NativePdfReferenceOccurrence>();
        cursor.SkipValue(references: references);
        return cursor.AtEnd && references.Count == 0;
    }

    private void VerifyExcerptForm(NativePdfValueRange value, HashSet<NativePdfReference>? dynamicXfaStreams)
    {
        var form = ReadDictionary(value);
        if (form.TryGetValue("SigFlags", out var flags) && ReadInteger(flags) > 0) throw PdfPageComposer.SignedComposition();
        bool hasXfa = form.TryGetValue("XFA", out var xfa) && VerifyExcerptXfa(xfa, dynamicXfaStreams);
        if (dynamicXfaStreams is not null && !hasXfa) throw Invalid();
        var visited = new HashSet<NativePdfReference>();
        foreach (var reference in ReadExcerptReferenceArray(Required(form, "Fields")))
            VerifyField(reference, inheritedType: null, depth: 0);

        void VerifyField(NativePdfReference reference, string? inheritedType, int depth)
        {
            if (depth >= MaximumPageDepth || visited.Count >= MaximumExcerptFields || !visited.Add(reference)) throw Invalid();
            var field = ReadNonstreamObject(reference);
            string? type = FieldType(field, inheritedType);
            if (inheritedType == "Sig" && type != "Sig") throw Invalid();
            if (field.TryGetValue("Kids", out var children))
            {
                foreach (var child in ReadExcerptReferenceArray(children))
                    VerifyField(child, type, depth + 1);
            }
            else if (type is null) throw Invalid();
        }
    }

    private void VerifyOmittedAnnotations(NativePdfValueRange annotations)
    {
        foreach (var reference in ReadExcerptReferenceArray(annotations))
        {
            var field = ReadNonstreamObject(reference);
            if (field.TryGetValue("Type", out var type) && ReadName(type) != "Annot") throw Invalid();
            if (ReadName(Required(field, "Subtype")) != "Widget") continue;
            // Widget properties can be inherited from fields outside the page dictionary.
            string? effectiveType = null;
            bool hasValue = false;
            for (int depth = 0; ; depth++)
            {
                if (depth >= MaximumPageDepth) throw Invalid();
                string? fieldType = FieldType(field, inheritedType: null);
                effectiveType ??= fieldType;
                if (effectiveType is not (null or "Sig")) break;
                if (field.TryGetValue("V", out var candidate))
                {
                    var value = CursorFor(candidate);
                    hasValue |= !value.TryKeyword("null"u8) || !value.AtEnd;
                }
                if (effectiveType == "Sig" && hasValue) throw PdfPageComposer.SignedComposition();
                if (!field.TryGetValue("Parent", out var parent))
                {
                    if (effectiveType is null) throw Invalid();
                    break;
                }
                field = ReadNonstreamObject(ReadReference(parent));
            }
        }
    }

    private string? FieldType(Dictionary<string, NativePdfValueRange> field, string? inheritedType)
    {
        string? type = field.TryGetValue("FT", out var declaration) ? ReadName(declaration) : inheritedType;
        if (field.TryGetValue("V", out var value))
        {
            var cursor = CursorFor(value);
            if (type == "Sig" && (!cursor.TryKeyword("null"u8) || !cursor.AtEnd))
                throw PdfPageComposer.SignedComposition();
            if (cursor.AtReference) cursor = OpenEntry(GetEntry(ReadReference(value)));
            if (cursor.AtDictionary)
            {
                var values = cursor.ReadDictionary();
                if (values.ContainsKey("ByteRange") || values.TryGetValue("Type", out var declared) &&
                    ReadName(declared) is "Sig" or "DocTimeStamp") throw PdfPageComposer.SignedComposition();
            }
        }
        if (type is not (null or "Tx" or "Btn" or "Ch" or "Sig")) throw Invalid();
        return type;
    }

    private Dictionary<string, NativePdfValueRange> ReadNonstreamObject(NativePdfReference reference)
    {
        var value = ReadObject(reference);
        return value.Stream is null ? value.Fields : throw Invalid();
    }

    private List<NativePdfReference> ReadExcerptReferenceArray(NativePdfValueRange array)
    {
        var cursor = CursorFor(array);
        bool indirect = cursor.AtReference;
        if (indirect) cursor = OpenEntry(GetEntry(ReadReference(array)));
        cursor.OpenArray();
        var values = new List<NativePdfReference>();
        while (!cursor.TryCloseArray())
        {
            if (values.Count == MaximumObjects) throw Invalid();
            values.Add(cursor.ReadReference());
        }
        if (indirect) cursor.ExpectKeyword("endobj"u8);
        if (!cursor.AtEnd) throw Invalid();
        return values;
    }
}
