using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private bool TryRewriteComplete(ImmutableArray<PdfPagePlacement> pages, bool allowLoss,
        [NotNullWhen(true)] out byte[]? output, [NotNullWhen(true)] out SavePreview? preview)
    {
        output = null;
        preview = null;
        try
        {
            var trailerText = new ArrayBufferWriter<byte>();
            var catalog = ReadCompositionCatalog(allowHistory: true, allowPdf20: true, allowHybridAttachments: true,
                preservedTrailerText: trailerText);
            if (catalog is null) return false;
            VerifyCompletePermissions(catalog);
            var hybridAttachments = ReadHybridAttachments();
            string? staleHybridChecksum = null;
            if (hybridAttachments.Count != 0)
            {
                if (!TryReadOfficeHybridChecksum(out var producerChecksum, out bool matches)) return false;
                if (!matches) staleHybridChecksum = producerChecksum;
            }
            var writer = new PreservingCompositionWriter(this, hybridAttachments);
            var edits = PlanPageReorder(pages);
            var notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
            bool reordered = pages.Where((page, index) => page.PageNumber != index + 1).Any();
            PdfPageComposer.AddCompositionNotices(notices, pages[0].SourceIndex, catalog.ContainsKey, pageAnnotations: false,
                complete: true, reordered, discardedObjectStreamCollections: HasObjectStreamCollections);
            var notice = new SavePreview(DocumentFormat.Pdf, notices.ToImmutable());
            if (notice.RequiresConfirmation && !allowLoss) throw new CompatibilityException(notice);
            output = writer.Write(edits, preservedTrailerText: trailerText.WrittenSpan, staleHybridChecksum: staleHybridChecksum);
            preview = notice;
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    private void VerifyCompletePermissions(Dictionary<string, NativePdfValueRange> catalog)
    {
        if (HasCompleteSignatureRestrictions(catalog)) throw PdfPageComposer.SignedComposition();
    }

    private bool HasCompleteSignatureRestrictions(Dictionary<string, NativePdfValueRange> catalog, bool requireExistingSignature = false)
    {
        if (_signatureSensitive || catalog.ContainsKey("Perms")) return true;
        if (!catalog.TryGetValue("AcroForm", out var reference) || !ReadDictionary(reference).TryGetValue("SigFlags", out var flags))
            return false;
        var cursor = CursorFor(flags);
        bool indirect = cursor.AtReference;
        if (indirect) cursor = OpenEntry(GetEntry(ReadReference(flags)));
        int value = cursor.ReadInteger();
        if (indirect) cursor.ExpectKeyword("endobj"u8);
        if (!cursor.AtEnd) throw Invalid();
        return requireExistingSignature ? (value & 2) != 0 : value > 0;
    }

    private Dictionary<int, Dictionary<string, PageValue>> PlanPageReorder(ImmutableArray<PdfPagePlacement> placements)
    {
        var substitutions = new Dictionary<NativePdfReference, NativePdfReference>();
        var parents = new HashSet<NativePdfReference>();
        var edits = new Dictionary<int, Dictionary<string, PageValue>>();
        for (int slot = 0; slot < placements.Length; slot++)
        {
            _token.ThrowIfCancellationRequested();
            var choice = placements[slot];
            var leaf = _pageReferences[choice.PageNumber - 1];
            var originalSlot = _pageReferences[slot];
            var fields = GetPageObject(leaf);
            var oldParent = ReadReference(Required(fields, "Parent"));
            var newParent = ReadReference(Required(GetPageObject(originalSlot), "Parent"));
            if (leaf != originalSlot)
            {
                substitutions.Add(originalSlot, leaf);
                parents.Add(newParent);
            }
            if (oldParent != newParent || choice.Crop is not null || choice.ClockwiseTurns != 0)
                edits.Add(leaf.Object, PlanLeafEdit(choice, fields, oldParent != newParent, newParent));
        }
        foreach (var parent in parents)
        {
            var value = Required(GetPageObject(parent), "Kids");
            var cursor = OpenPageValue(value, out bool indirect);
            cursor.OpenArray();
            var kids = new StringBuilder("[");
            while (!cursor.TryCloseArray())
            {
                var original = cursor.ReadReference();
                AppendReference(kids, substitutions.GetValueOrDefault(original, original));
                kids.Append(' ');
            }
            FinishPageValue(ref cursor, indirect);
            edits.Add(parent.Object, new(StringComparer.Ordinal) { ["Kids"] = PageValue.New(kids.Append(']').ToString()) });
        }
        return edits;
    }

    private Dictionary<string, PageValue> PlanLeafEdit(PdfPagePlacement choice, Dictionary<string, NativePdfValueRange> fields,
        bool changedParent, NativePdfReference newParent)
    {
        var changes = new Dictionary<string, PageValue>(StringComparer.Ordinal);
        var geometry = _pages[choice.PageNumber - 1];
        if (changedParent)
        {
            changes.Add("Parent", PageValue.New(AppendReference(new StringBuilder(), newParent).ToString()));
            var media = InheritedPageValue(fields, "MediaBox") ?? throw Invalid();
            changes.Add("MediaBox", PageValue.Copy(media));
            changes.Add("CropBox", PageValue.Copy(InheritedPageValue(fields, "CropBox") ?? media));
            changes.Add("Resources", InheritedPageValue(fields, "Resources") is { } resources
                ? PageValue.Copy(resources) : PageValue.New("<< >>"));
        }
        if (choice.Crop is { } insets)
        {
            // Crop insets address the raw box coordinates, including when UserUnit is present.
            var crop = InheritedPageValue(fields, "CropBox") is { } oldCrop ? ReadBox(oldCrop) : geometry.MediaBox;
            var selected = PdfPageComposer.ApplyCrop(crop, insets);
            changes["CropBox"] = PageValue.New($"[{Print(selected.Left)} {Print(selected.Bottom)} {Print(selected.Right)} {Print(selected.Top)}]");
        }
        if (changedParent || choice.ClockwiseTurns != 0)
        {
            int rotation = ((geometry.Rotation + 90 * choice.ClockwiseTurns) % 360 + 360) % 360;
            changes.Add("Rotate", PageValue.New(rotation.ToString(CultureInfo.InvariantCulture)));
        }
        return changes;

        static string Print(double value) => value.ToString("0.################", CultureInfo.InvariantCulture);
    }

    private NativePdfValueRange? InheritedPageValue(Dictionary<string, NativePdfValueRange> fields, string name)
    {
        while (true)
        {
            if (fields.TryGetValue(name, out var value)) return value;
            if (!fields.TryGetValue("Parent", out var parent)) return null;
            fields = GetPageObject(ReadReference(parent));
        }
    }

    private static StringBuilder AppendReference(StringBuilder text, NativePdfReference reference) =>
        text.Append(reference.Object).Append(' ').Append(reference.Generation).Append(" R");

    private readonly record struct PageValue(NativePdfValueRange? Source, string? Text)
    {
        internal static PageValue Copy(NativePdfValueRange source) => new(source, null);
        internal static PageValue New(string text) => new(null, text);
    }

    private sealed class PreservingCompositionWriter(NativePdfStructure source, IReadOnlyList<NativePdfHybridAttachment> hybridAttachments)
    {
        private readonly ArrayBufferWriter<byte> _dictionary = new();

        internal byte[] Write(Dictionary<int, Dictionary<string, PageValue>> edits,
            Action<NativePdfObjects>? appendPageObjects = null, string? headerVersion = null, ReadOnlySpan<byte> preservedTrailerText = default,
            string? staleHybridChecksum = null)
        {
            using var output = new MemoryStream();
            using var producerChecksum = hybridAttachments.Count == 0 ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            var writer = new NativePdfObjects(output, source._token, PdfPageComposer.MaximumBytes, hash: producerChecksum);
            var trailer = source._trailer!;
            int size = source.ReadInteger(Required(trailer, "Size"));
            int root = source.ReadReference(Required(trailer, "Root")).Object;
            var originalInfo = source.ReadCompositionInfo();
            for (int number = 1; number < size; number++)
            {
                int generation = source._entries.TryGetValue(number, out var value) && value.InUse ? value.Generation : 0;
                writer.Reserve(generation);
            }
            writer.Begin(headerVersion ?? Encoding.ASCII.GetString(source.HeaderVersion));
            var references = source._structuralStreams.Count == 0 && appendPageObjects is null
                ? null : new List<NativePdfReferenceOccurrence>();
            int? sourceSize = appendPageObjects is null ? null : size;
            int info = 0;
            if (originalInfo is not null)
            {
                if (originalInfo.Reference is { } original) info = original.Object;
                else
                {
                    if (size >= MaximumObjects) throw Invalid();
                    var body = originalInfo.Body;
                    if (references is not null)
                    {
                        var cursor = source.CursorFor(body);
                        cursor.SkipValue(references: references);
                        CheckReferences(references, sourceSize);
                    }
                    info = writer.Reserve();
                    writer.RawObject(info, source._input.Span[body.Start..body.End]);
                }
            }
            appendPageObjects?.Invoke(writer);
            foreach (var entry in source._entries.Values)
            {
                if (!entry.InUse || source._structuralStreams.Contains(entry.Number)) continue;
                source._token.ThrowIfCancellationRequested();
                WriteObject(writer, entry, edits.GetValueOrDefault(entry.Number), references, sourceSize);
            }
            string? permanent = source.ReadPermanentFileId();
            string? current = null;
            if (permanent is not null)
            {
                Span<byte> hash = stackalloc byte[32];
                using var identity = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                identity.AppendData(output.GetBuffer().AsSpan(0, checked((int)output.Length)));
                identity.AppendData(preservedTrailerText);
                identity.GetHashAndReset(hash);
                current = Convert.ToHexString(hash[..16]);
            }
            writer.Finish(root, info, permanent, current, allowFreeEntries: true, hybridAttachments: hybridAttachments,
                preservedTrailerText: preservedTrailerText, staleHybridChecksum: staleHybridChecksum);
            return output.ToArray();
        }

        private void WriteObject(NativePdfObjects writer, XrefEntry entry, Dictionary<string, PageValue>? changes,
            List<NativePdfReferenceOccurrence>? references, int? sourceSize)
        {
            var cursor = source.OpenEntry(entry);
            cursor.SkipTrivia();
            int start = cursor.Position;
            references?.Clear();
            Dictionary<string, NativePdfValueRange>? fields = null;
            if (cursor.AtDictionary)
            {
                fields = cursor.ReadDictionary(references);
                if (cursor.TryKeyword("stream"u8))
                {
                    if (changes is not null || fields.ContainsKey("F") || fields.ContainsKey("FFilter") || fields.ContainsKey("FDecodeParms"))
                        throw Invalid();
                    cursor.SkipStream(source.ReadStreamLength(Required(fields, "Length")));
                }
            }
            else cursor.SkipValue(references: references);
            CheckReferences(references, sourceSize);
            if (changes is null)
            {
                writer.RawObject(entry.Number, source._input.Span[start..cursor.Position]);
                return;
            }
            if (fields is null) throw Invalid();

            _dictionary.Clear();
            _dictionary.Write("<<"u8);
            foreach (var (key, value) in fields)
                if (!changes.ContainsKey(key))
                    WriteField(key, PageValue.Copy(value));
            foreach (var (key, value) in changes) WriteField(key, value);
            _dictionary.Write(" >>"u8);
            writer.RawObject(entry.Number, _dictionary.WrittenSpan);
        }

        private void CheckReferences(List<NativePdfReferenceOccurrence>? references, int? sourceSize)
        {
            // Appended objects must not resolve a dangling reference in the original graph.
            if (references?.Any(item => sourceSize is { } size && item.Reference.Object >= size ||
                source._structuralStreams.Contains(item.Reference.Object)) == true)
                throw Invalid();
        }

        private void WriteField(string key, PageValue value)
        {
            _dictionary.Write(Encoding.ASCII.GetBytes(" /" + NativePdfSyntax.EncodeName(key) + " "));
            if (value.Source is { } range) _dictionary.Write(source._input.Span[range.Start..range.End]);
            else _dictionary.Write(Encoding.ASCII.GetBytes(value.Text!));
        }
    }
}
