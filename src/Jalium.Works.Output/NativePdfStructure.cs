using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct NativePdfBox(double Left, double Bottom, double Right, double Top);
internal readonly record struct NativePdfPageMetadata(NativePdfBox MediaBox, NativePdfBox CropBox, int Rotation);
internal sealed record NativePdfMetadata(ImmutableArray<NativePdfPageMetadata> Pages);

/// <summary>Reads bounded, unencrypted PDF revisions with cross-reference tables or streams.</summary>
internal sealed partial class NativePdfStructure
{
    private const int MaximumBytes = 96 * 1024 * 1024;
    private const int MaximumObjects = 32_768;
    private const int MaximumPageDepth = 32;
    private const int MaximumPages = 4096;
    private ReadOnlyMemory<byte> _input;
    private int _headerOffset;
    private byte[]? _expandedObjects;
    private readonly CancellationToken _token;
    private readonly NativePdfReadBudget _budget;
    private readonly int _maximumClassicObjects, _maximumRevisions;
    private readonly bool _allowPageUnits;
    private readonly Dictionary<int, XrefEntry> _entries = [];
    private readonly Dictionary<int, int> _compressedStreamChildren = [];
    private readonly Dictionary<int, Dictionary<string, NativePdfValueRange>> _pageObjects = [];
    private readonly HashSet<int> _visited = [];
    private readonly ImmutableArray<NativePdfPageMetadata>.Builder _pages = ImmutableArray.CreateBuilder<NativePdfPageMetadata>();
    private readonly List<NativePdfReference> _pageReferences = [];
    private readonly HashSet<int> _structuralStreams = [];
    private bool _signatureSensitive, _hasProtectedTrailer;
    private Dictionary<string, NativePdfValueRange>? _trailer;
    private int FirstBodyByte => _headerOffset + 9;
    private ReadOnlySpan<byte> HeaderVersion => _input.Span.Slice(_headerOffset + 5, 3);
    private sealed record XrefEntry(int Number, int Generation, int Offset, bool InUse)
    {
        internal int End { get; set; }
        internal int StreamNumber { get; init; }
        internal int StreamIndex { get; init; }
        internal int StreamOffset { get; init; }
        internal bool GenerationOmitted { get; init; }
    }

    private NativePdfStructure(ReadOnlyMemory<byte> input, CancellationToken token,
        int maximumClassicObjects = MaximumObjects, int maximumSteps = 1_000_000, bool allowPageUnits = false,
        int maximumRevisions = MaximumRevisions, bool probeProtected = false)
    {
        _input = input;
        _token = token;
        _budget = new(token, maximumSteps);
        _maximumClassicObjects = maximumClassicObjects;
        _allowPageUnits = allowPageUnits;
        _maximumRevisions = maximumRevisions;
        _probeProtected = probeProtected;
    }

    internal static bool TryReadUnencrypted(ReadOnlyMemory<byte> bytes, [NotNullWhen(true)] out NativePdfMetadata? metadata,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        metadata = null;
        if (bytes.Length is < 20 or > MaximumBytes) return false;
        try
        {
            metadata = new NativePdfStructure(bytes, token).Read();
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    internal static bool TryReadPageCount(ReadOnlyMemory<byte> bytes, out int pageCount, CancellationToken token) =>
        TryReadPageCount(bytes, out pageCount, out _, out _, token);

    internal static bool TryReadPageCount(ReadOnlyMemory<byte> bytes, out int pageCount, out bool encrypted, out bool signed,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        pageCount = 0;
        encrypted = false;
        signed = false;
        if (bytes.Length is < 20 or > MaximumBytes) return false;
        var reader = OpenForPageManagement(bytes, token);
        try
        {
            pageCount = reader.ReadPageTree(requireUsableGeometry: false);
            signed = reader._signatureSensitive;
            return true;
        }
        catch (InvalidDataException)
        {
            encrypted = reader._hasProtectedTrailer;
            return false;
        }
    }

    private static NativePdfStructure OpenForPageManagement(ReadOnlyMemory<byte> bytes, CancellationToken token) =>
        new(bytes, token, allowPageUnits: true, maximumRevisions: MaximumPageTreeRevisions, maximumSteps: 4_000_000);

    private bool RejectUnopenedEncryption(Dictionary<string, NativePdfValueRange> trailer)
    {
        if (_probeProtected || !trailer.TryGetValue("Encrypt", out var encryption)) return false;
        var cursor = CursorFor(encryption);
        _hasProtectedTrailer |= cursor.AtReference || cursor.AtDictionary;
        return true;
    }

    private NativePdfMetadata Read()
    {
        _ = ReadPageTree(requireUsableGeometry: true);
        return new(_pages.ToImmutable());
    }

    private int ReadPageTree(bool requireUsableGeometry)
    {
        int header = PdfFileHeader.Find(_input.Span);
        if (header < 0) throw Invalid();
        // Some readers and producers use offsets relative to the PDF header when there is a wrapper.
        // Preserve that interpretation when its startxref target exists, otherwise use physical offsets.
        if (header > 0 && !PdfFileHeader.HasStartXrefTarget(_input.Span[header..]) &&
            PdfFileHeader.HasStartXrefTarget(_input.Span, header + 9))
            _headerOffset = header;
        else
            _input = _input[header..];
        var bytes = _input.Span;
        var (indexOffset, startMarker) = ReadTail(bytes);
        if (indexOffset < FirstBodyByte) throw Invalid();
        var linearized = ReadLinearizedLayout();
        if (_probeProtected && linearized is not null) throw Invalid();
        NativePdfReference root = ReadIndexHistory(indexOffset, startMarker, linearized);

        var catalog = GetPageObject(root);
        if (ReadName(Required(catalog, "Type")) != "Catalog") throw Invalid();
        var pages = ReadReference(Required(catalog, "Pages"));
        int count = ReadPageNode(pages, null, default, default, null, 0, requireUsableGeometry);
        if (linearized is { } layout && indexOffset == layout.FirstIndex &&
            (count != layout.PageCount || _pageReferences[layout.FirstPageIndex].Object != layout.FirstPageObject))
            throw Invalid();
        _token.ThrowIfCancellationRequested();
        return count;
    }

    private static (int Offset, int Marker) ReadTail(ReadOnlySpan<byte> bytes) =>
        PdfFileHeader.TryReadStartXref(bytes, out int offset, out int marker) ? (offset, marker) : throw Invalid();

    private void SetObjectBounds(XrefEntry[] ordered, int start, int end)
    {
        int first = ordered.Length == 0 ? end : ordered[0].Offset;
        if (first < start || end < first) throw Invalid();
        var before = Cursor(start, first);
        if (!before.AtEnd) throw Invalid();
        for (int i = 0; i < ordered.Length; i++)
        {
            var entry = ordered[i];
            entry.End = i + 1 < ordered.Length ? ordered[i + 1].Offset : end;
            if (entry.Offset >= entry.End) throw Invalid();
        }
    }

    private void ReadObjectEnvelopes()
    {
        foreach (var entry in _entries.Values.Where(entry => entry.InUse))
            ReadObjectEnvelope(entry, keepPageObject: true);
    }

    private void ReadObjectEnvelope(XrefEntry entry, bool keepPageObject)
    {
        _token.ThrowIfCancellationRequested();
        var cursor = OpenEntry(entry);
        var validateString = ProtectedStringValidator(entry);
        if (cursor.AtDictionary)
        {
            var fields = cursor.ReadDictionary(onString: validateString);
            string? objectType = null;
            NativePdfValueRange payload = default;
            bool stream = cursor.TryKeyword("stream"u8);
            if (stream)
            {
                if (fields.ContainsKey("F")) throw Invalid();
                payload = cursor.ReadStreamRange(ReadStreamLength(Required(fields, "Length")));
            }
            if (fields.TryGetValue("Type", out var type) && _input.Span[type.Start] == '/')
            {
                objectType = ReadName(type);
                if (objectType is "XRef" or "ObjStm" && (!stream || !_structuralStreams.Contains(entry.Number))) throw Invalid();
                if (keepPageObject && !stream && objectType is ("Catalog" or "Pages" or "Page")) _pageObjects.Add(entry.Number, fields);
            }
            if (stream) ValidateProtectedStream(entry, fields, payload, objectType);
            ObserveSignature(fields, _input.Span, objectType);
        }
        else cursor.SkipValue(onString: validateString);
        cursor.ExpectKeyword("endobj"u8);
        if (!cursor.AtEnd) throw Invalid();
    }

    private void ObserveSignature(Dictionary<string, NativePdfValueRange> fields, ReadOnlySpan<byte> source, string? objectType = null)
    {
        if (_signatureSensitive) return;
        string? type = objectType ?? Name("Type", source);
        if (type is "Sig" or "DocTimeStamp" || type == "Catalog" && fields.ContainsKey("Perms") ||
            fields.ContainsKey("ByteRange") && fields.ContainsKey("Contents"))
            _signatureSensitive = true;
        else if (Name("FT", source) == "Sig" && fields.TryGetValue("V", out var signature))
        {
            var value = new NativePdfStructureCursor(source, signature.Start, signature.End, _budget);
            _signatureSensitive = !value.TryKeyword("null"u8) || !value.AtEnd;
        }

        string? Name(string key, scoped ReadOnlySpan<byte> data)
        {
            if (!fields.TryGetValue(key, out var value) || data[value.Start] != '/') return null;
            var cursor = new NativePdfStructureCursor(data, value.Start, value.End, _budget);
            string name = cursor.ReadName();
            return cursor.AtEnd ? name : throw Invalid();
        }
    }

    private int ReadStreamLength(NativePdfValueRange value)
    {
        var cursor = Cursor(value.Start, value.End);
        int length = cursor.ReadUnsigned();
        if (cursor.AtEnd) return length;

        var entry = GetEntry(ReadReference(value));
        cursor = OpenEntry(entry);
        length = cursor.ReadUnsigned();
        cursor.ExpectKeyword("endobj"u8);
        if (!cursor.AtEnd) throw Invalid();
        return length;
    }

    private NativePdfStructureCursor OpenEntry(XrefEntry entry)
    {
        if (_input.Span[entry.Offset] is < (byte)'0' or > (byte)'9') throw Invalid();
        var cursor = Cursor(entry.Offset, entry.End);
        if (cursor.ReadUnsigned() != entry.Number || cursor.ReadUnsigned() != entry.Generation) throw Invalid();
        cursor.ExpectKeyword("obj"u8);
        return cursor;
    }

    private int ReadPageNode(NativePdfReference reference, NativePdfReference? parent,
        NativePdfBox? media, NativePdfBox? crop, int? rotation, int depth, bool requireUsableGeometry)
    {
        if (depth > MaximumPageDepth || !_visited.Add(reference.Object)) throw Invalid();
        var fields = GetPageObject(reference);
        if (parent is { } expected)
        {
            if (ReadReference(Required(fields, "Parent")) != expected) throw Invalid();
        }
        else if (fields.ContainsKey("Parent")) throw Invalid();
        if (fields.TryGetValue("MediaBox", out var mediaValue)) media = ReadBox(mediaValue, allowDegenerate: !requireUsableGeometry);
        if (fields.TryGetValue("CropBox", out var cropValue)) crop = ReadBox(cropValue, allowDegenerate: !requireUsableGeometry);
        if (fields.TryGetValue("Rotate", out var rotationValue))
        {
            int value = ReadPageInteger(rotationValue);
            if (requireUsableGeometry && value % 90 != 0) throw Invalid();
            rotation = (value % 360 + 360) % 360;
        }
        string type = ReadName(Required(fields, "Type"));
        if (fields.TryGetValue("UserUnit", out var units))
        {
            if (!_allowPageUnits || type != "Page") throw Invalid();
            var unit = OpenPageValue(units, out bool indirectUnit);
            double factor = unit.ReadReal();
            FinishPageValue(ref unit, indirectUnit);
            if (factor <= 0) throw Invalid();
        }
        if (type == "Page")
        {
            if (parent is null || fields.ContainsKey("Kids") || media is not { } frame || _pageReferences.Count >= MaximumPages)
                throw Invalid();
            if (requireUsableGeometry)
            {
                var visible = crop is { } area
                    ? new NativePdfBox(Math.Max(area.Left, frame.Left), Math.Max(area.Bottom, frame.Bottom),
                        Math.Min(area.Right, frame.Right), Math.Min(area.Top, frame.Top))
                    : frame;
                if (visible.Right <= visible.Left || visible.Top <= visible.Bottom) throw Invalid();
                _pages.Add(new(frame, visible, rotation ?? 0));
            }
            _pageReferences.Add(reference);
            return 1;
        }
        if (type != "Pages") throw Invalid();
        int declared = ReadPageInteger(Required(fields, "Count"));
        if (declared is < 1 or > MaximumPages) throw Invalid();
        var kids = Required(fields, "Kids");
        var cursor = OpenPageValue(kids, out bool indirect);
        cursor.OpenArray();
        int count = 0;
        while (!cursor.TryCloseArray())
        {
            var child = cursor.ReadReference();
            count += ReadPageNode(child, reference, media, crop, rotation, depth + 1, requireUsableGeometry);
            if (count > declared) throw Invalid();
        }
        FinishPageValue(ref cursor, indirect);
        if (count != declared) throw Invalid();
        return count;
    }

    private Dictionary<string, NativePdfValueRange> GetPageObject(NativePdfReference reference) =>
        _pageObjects.TryGetValue(GetEntry(reference).Number, out var fields) ? fields : throw Invalid();

    private XrefEntry GetEntry(NativePdfReference reference) =>
        _entries.TryGetValue(reference.Object, out var entry) && entry.InUse && entry.Generation == reference.Generation &&
        !_structuralStreams.Contains(reference.Object)
            ? entry : throw Invalid();

    private int ReadInteger(NativePdfValueRange value)
    {
        var cursor = Cursor(value.Start, value.End);
        int number = cursor.ReadInteger();
        return cursor.AtEnd ? number : throw Invalid();
    }

    private string ReadName(NativePdfValueRange value)
    {
        var cursor = Cursor(value.Start, value.End);
        string name = cursor.ReadName();
        return cursor.AtEnd ? name : throw Invalid();
    }

    private NativePdfReference ReadReference(NativePdfValueRange value)
    {
        var cursor = Cursor(value.Start, value.End);
        var reference = cursor.ReadReference();
        return cursor.AtEnd ? reference : throw Invalid();
    }

    private NativePdfBox ReadBox(NativePdfValueRange value, bool allowDegenerate = false)
    {
        var cursor = OpenPageValue(value, out bool indirect);
        cursor.OpenArray();
        double x1 = cursor.ReadReal(), y1 = cursor.ReadReal(), x2 = cursor.ReadReal(), y2 = cursor.ReadReal();
        if (!cursor.TryCloseArray() || !allowDegenerate && (x1 == x2 || y1 == y2)) throw Invalid();
        FinishPageValue(ref cursor, indirect);
        return new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
    }

    private int ReadPageInteger(NativePdfValueRange value)
    {
        var cursor = OpenPageValue(value, out bool indirect);
        int number = cursor.ReadInteger();
        FinishPageValue(ref cursor, indirect);
        return number;
    }

    private NativePdfStructureCursor OpenPageValue(NativePdfValueRange value, out bool indirect)
    {
        var cursor = Cursor(value.Start, value.End);
        indirect = cursor.AtReference;
        return indirect ? OpenEntry(GetEntry(ReadReference(value))) : cursor;
    }

    private static void FinishPageValue(ref NativePdfStructureCursor cursor, bool indirect)
    {
        if (indirect) cursor.ExpectKeyword("endobj"u8);
        if (!cursor.AtEnd) throw Invalid();
    }

    private NativePdfStructureCursor Cursor(int start, int end) => new(_input.Span, start, end, _budget);

    private static NativePdfValueRange Required(Dictionary<string, NativePdfValueRange> fields, string name) =>
        fields.TryGetValue(name, out var value) ? value : throw Invalid();

    internal static InvalidDataException Invalid() => new("The PDF is outside the native structure reader's supported profile.");
}
