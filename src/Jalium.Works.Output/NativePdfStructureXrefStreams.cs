using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private const int MaximumDecodedStructureBytes = 32 * 1024 * 1024;
    private static readonly string[] XrefStreamFields = ["Type", "Index", "W", "Length", "Filter", "DecodeParms"];
    private readonly Dictionary<int, int> _objectStreamCollectionOffsets = [];
    private bool HasObjectStreamCollections => _objectStreamCollectionOffsets.Count != 0;
    private int _decodedStructureBytes;

    private IndexRevision ReadCrossReferenceSection(ref NativePdfStructureCursor cursor, int offset, int? physicalLimit = null,
        bool supplemental = false, bool requireRoot = true)
    {
        if (_input.Span[offset] is < (byte)'0' or > (byte)'9') throw Invalid();
        int number = cursor.ReadUnsigned(), generation = cursor.ReadUnsigned();
        cursor.ExpectKeyword("obj"u8);
        var fields = cursor.ReadDictionary();
        if (fields.ContainsKey("XRefStm") || RejectUnopenedEncryption(fields) ||
            ReadName(Required(fields, "Type")) != "XRef")
            throw Invalid();
        int size = ReadInteger(Required(fields, "Size"));
        if (size <= 1 || size > _maximumClassicObjects || number <= 0 || number >= size || generation >= 65_535) throw Invalid();

        var widths = CursorFor(Required(fields, "W"));
        widths.OpenArray();
        int typeBytes = widths.ReadUnsigned(), addressBytes = widths.ReadUnsigned(), detailBytes = widths.ReadUnsigned();
        if (!widths.TryCloseArray() || !widths.AtEnd || typeBytes > 8 || addressBytes is < 1 or > 8 || detailBytes > 8)
            throw Invalid();
        int recordLength = typeBytes + addressBytes + detailBytes;
        var sections = ReadStreamSections(fields, size);
        int rowCount = sections.Sum(section => section.Count);
        cursor.ExpectKeyword("stream"u8);
        var payload = cursor.ReadStreamRange(ReadInteger(Required(fields, "Length")));
        cursor.ExpectKeyword("endobj"u8);
        using var decoded = ReadStructuralStream(fields, payload, recordLength, rowCount);
        var rows = decoded.GetBuffer().AsSpan(0, (int)decoded.Length);

        var entries = new Dictionary<int, XrefEntry>(rowCount);
        ulong lastAddress = (ulong)(physicalLimit is { } end ? end - 1 : offset);
        int position = 0;
        foreach (var (first, count) in sections)
        {
            for (int objectNumber = first; objectNumber < first + count; objectNumber++)
            {
                _budget.Read();
                var row = rows.Slice(position, recordLength);
                position += recordLength;
                ulong kind = typeBytes == 0 ? 1 : ReadBigEndian(row[..typeBytes]);
                ulong address = ReadBigEndian(row.Slice(typeBytes, addressBytes));
                ulong detail = ReadBigEndian(row[(typeBytes + addressBytes)..]);
                var entry = kind switch
                {
                    // Common stream writers omit the generation when a free slot is not reusable.
                    0 when address < (ulong)size && detail <= 65_535 => new XrefEntry(objectNumber,
                        objectNumber == 0 && detailBytes == 0 ? 65_535 : (int)detail, 0, false) { GenerationOmitted = detailBytes == 0 },
                    1 when objectNumber > 0 && detail < 65_535 && address >= (ulong)FirstBodyByte && address <= lastAddress =>
                        new XrefEntry(objectNumber, (int)detail, (int)address, true),
                    2 when objectNumber > 0 && address > 0 && address < (ulong)size && detail < MaximumObjects =>
                        new XrefEntry(objectNumber, 0, 0, true) { StreamNumber = (int)address, StreamIndex = (int)detail },
                    _ => throw Invalid()
                };
                entries.Add(objectNumber, entry);
            }
        }

        var stream = new XrefEntry(number, generation, offset, true);
        if (entries.TryGetValue(number, out var self) ? !SamePhysical(self, stream) : !supplemental) throw Invalid();
        // The remaining entries have the same role as a classic trailer.
        foreach (string name in XrefStreamFields) fields.Remove(name);
        return new(offset, size, ReadOptionalRoot(fields, requireRoot), entries, fields, HasTable: false) { IndexStream = stream };
    }

    private List<(int First, int Count)> ReadStreamSections(Dictionary<string, NativePdfValueRange> fields, int size)
    {
        if (!fields.TryGetValue("Index", out var index)) return [(0, size)];
        var cursor = CursorFor(index);
        cursor.OpenArray();
        var sections = new List<(int First, int Count)>();
        int last = 0;
        while (!cursor.TryCloseArray())
        {
            int first = cursor.ReadUnsigned(), count = cursor.ReadUnsigned();
            if (first < last || first >= size || count < 1 || count > size - first) throw Invalid();
            sections.Add((first, count));
            last = first + count;
        }
        return sections.Count > 0 && cursor.AtEnd ? sections : throw Invalid();
    }

    private List<XrefEntry> MaterializeCompressedObjects(int revisionStart, Dictionary<int, XrefEntry> revisionRows)
    {
        if (_objectStreamCollectionOffsets.Count != 0)
            foreach (int number in revisionRows.Keys)
                if (_objectStreamCollectionOffsets.TryGetValue(number, out int expectedOffset) &&
                    GetObjectStreamEntry(number).Offset != expectedOffset) throw Invalid();

        // A revision that changes no compressed objects or their containing streams can reuse
        // the already checked object envelopes. Appending a metadata save is a common case.
        if (_compressedStreamChildren.Count == 0 ||
            !revisionRows.Values.Any(entry => entry.StreamNumber != 0 || _compressedStreamChildren.ContainsKey(entry.Number)))
            return [];
        var compressed = new List<CompressedObject>();
        var objectStreams = new Dictionary<int, NativePdfValueRange?>();
        long size = _input.Length;
        foreach (var group in _entries.Values.Where(entry => entry.StreamNumber != 0).GroupBy(entry => entry.StreamNumber))
        {
            _token.ThrowIfCancellationRequested();
            var entry = GetObjectStreamEntry(group.Key);
            int pending = 0;
            foreach (var child in group)
            {
                if (child.StreamOffset == entry.Offset) continue;
                // A changed object stream must supply fresh entries for the objects it replaces.
                if (entry.Offset < revisionStart || !revisionRows.ContainsKey(child.Number)) throw Invalid();
                pending++;
            }
            if (pending == 0) continue;
            objectStreams.Add(entry.Number, ReadObjectStream(entry, compressed, pending, ref size));
            _structuralStreams.Add(entry.Number);
        }
        ValidateObjectStreamCollections(objectStreams);
        if (compressed.Count == 0) return [];

        // Keep the original offsets valid for all already parsed references and inline stream payloads.
        if (_expandedObjects is null || _expandedObjects.Length < size)
        {
            int capacity = (int)Math.Min(MaximumBytes, Math.Max(size, _input.Length + _input.Length / 2L));
            var buffer = GC.AllocateUninitializedArray<byte>(capacity);
            _input.Span.CopyTo(buffer);
            _expandedObjects = buffer;
        }
        var expanded = _expandedObjects;
        int position = _input.Length;
        var updated = new List<XrefEntry>(compressed.Count);
        foreach (var item in compressed)
        {
            _token.ThrowIfCancellationRequested();
            int start = position;
            item.Header.CopyTo(expanded.AsSpan(position));
            position += item.Header.Length;
            item.Body.Span.CopyTo(expanded.AsSpan(position));
            position += item.Body.Length;
            "\nendobj\n"u8.CopyTo(expanded.AsSpan(position));
            position += "\nendobj\n"u8.Length;
            var materialized = item.Entry with { Offset = start, End = position };
            _entries[materialized.Number] = materialized;
            updated.Add(materialized);
        }
        _input = expanded.AsMemory(0, position);
        return updated;
    }

    private XrefEntry GetObjectStreamEntry(int number) =>
        _entries.TryGetValue(number, out var entry) && entry.InUse && entry.Generation == 0 && entry.StreamNumber == 0 &&
        entry.End > entry.Offset ? entry : throw Invalid();

    private void ValidateObjectStreamCollections(Dictionary<int, NativePdfValueRange?> streams)
    {
        // Extends groups streams; compressed xref rows still address only their own stream.
        int[] roots = streams.Where(stream => stream.Value is not null).Select(stream => stream.Key).ToArray();
        if (roots.Length == 0) return;
        var validated = _objectStreamCollectionOffsets.Keys.ToHashSet();
        foreach (int root in roots)
        {
            int number = root;
            var path = new HashSet<int>();
            while (!validated.Contains(number))
            {
                _token.ThrowIfCancellationRequested();
                _budget.Read();
                if (!path.Add(number)) throw Invalid();
                var entry = GetObjectStreamEntry(number);
                if (!streams.TryGetValue(number, out var extends))
                {
                    // A linked stream can retain bodies that are no longer indexed. Inspect its
                    // bounded payload for signatures even when there are no bodies to materialize.
                    long unusedSize = 0;
                    extends = ReadObjectStream(entry, result: null, _compressedStreamChildren.GetValueOrDefault(number), ref unusedSize);
                    streams.Add(number, extends);
                    _structuralStreams.Add(number);
                }
                _objectStreamCollectionOffsets.Add(number, entry.Offset);
                if (extends is null) break;
                var target = ReadReference(extends.Value);
                if (target.Generation != 0) throw Invalid();
                number = target.Object;
            }
            validated.UnionWith(path);
        }
    }

    private NativePdfValueRange? ReadObjectStream(XrefEntry entry, List<CompressedObject>? result, int indexedCount, ref long size)
    {
        var container = OpenEntry(entry);
        var fields = container.ReadDictionary(onString: ProtectedStringValidator(entry));
        if (ReadName(Required(fields, "Type")) != "ObjStm") throw Invalid();
        int count = ReadInteger(Required(fields, "N")), first = ReadInteger(Required(fields, "First"));
        if (count < indexedCount || count > MaximumObjects || first < 1) throw Invalid();
        container.ExpectKeyword("stream"u8);
        var payload = container.ReadStreamRange(ReadStreamLength(Required(fields, "Length")));
        container.ExpectKeyword("endobj"u8);
        if (!container.AtEnd) throw Invalid();
        using var decoded = ReadProtectedObjectStream(fields, payload, entry);
        int length = (int)decoded.Length;
        if (first >= length) throw Invalid();
        byte[] data = decoded.GetBuffer();
        var header = new NativePdfStructureCursor(data.AsSpan(0, length), 0, first, _budget);
        var entries = new (int Number, int Start)[count];
        var distinct = new HashSet<int>();
        int lastOffset = -1, consumed = 0;
        for (int index = 0; index < count; index++)
        {
            int number = header.ReadUnsigned(), offset = header.ReadUnsigned();
            if (offset <= lastOffset || offset >= length - first || index == 0 && offset != 0 ||
                number <= 0 || number >= _maximumClassicObjects || !distinct.Add(number))
                throw Invalid();
            entries[index] = (number, first + offset);
            lastOffset = offset;
        }
        if (!header.AtEnd) throw Invalid();

        for (int index = 0; index < count; index++)
        {
            _token.ThrowIfCancellationRequested();
            var (number, start) = entries[index];
            int end = index + 1 == count ? length : entries[index + 1].Start;
            var body = new NativePdfStructureCursor(data.AsSpan(0, length), start, end, _budget);
            if (body.AtReference) throw Invalid();
            if (body.AtDictionary)
                ObserveSignature(body.ReadDictionary(), data.AsSpan(0, length));
            else body.SkipValue();
            if (!body.AtEnd) throw Invalid();
            if (!_entries.TryGetValue(number, out var child) || child.StreamNumber != entry.Number) continue;
            if (child.StreamIndex != index) throw Invalid();
            consumed++;
            if (result is null) continue;
            byte[] envelope = Encoding.ASCII.GetBytes(FormattableString.Invariant($"{child.Number} 0 obj\n"));
            size += envelope.Length + end - start + "\nendobj\n"u8.Length;
            if (size > MaximumBytes) throw Invalid();
            result.Add(new(child with { StreamOffset = entry.Offset }, envelope, data.AsMemory(start, end - start)));
        }
        if (consumed != indexedCount) throw Invalid();
        if (!fields.TryGetValue("Extends", out var link)) return null;
        var extends = CursorFor(link);
        return extends.TryKeyword("null"u8) && extends.AtEnd ? null : link;
    }

    private readonly record struct CompressedObject(XrefEntry Entry, byte[] Header, ReadOnlyMemory<byte> Body);

    private MemoryStream ReadProtectedObjectStream(Dictionary<string, NativePdfValueRange> fields,
        NativePdfValueRange payload, XrefEntry entry)
    {
        if (_protectedSecurity is not { } security) return ReadStructuralStream(fields, payload);
        if (payload.End - payload.Start > MaximumDecodedStructureBytes) throw Invalid();
        byte[] plaintext = security.DecryptPayload(_input.Span[payload.Start..payload.End], entry.Number, entry.Generation);
        try
        {
            var decoded = ReadStructuralStream(fields, payload, decrypted: plaintext);
            (_protectedObjectStreams ??= []).Add(decoded.GetBuffer());
            return decoded;
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private NativePdfStructureCursor CursorFor(NativePdfValueRange value) => Cursor(value.Start, value.End);

    private static ulong ReadBigEndian(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        foreach (byte component in bytes) value = (value << 8) | component;
        return value;
    }

    private MemoryStream ReadStructuralStream(Dictionary<string, NativePdfValueRange> fields, NativePdfValueRange payload,
        int xrefRowLength = 0, int xrefRowCount = 0, int maximumDecodedBytes = MaximumDecodedStructureBytes,
        ReadOnlyMemory<byte>? decrypted = null)
    {
        if (fields.ContainsKey("F") || fields.ContainsKey("FFilter") || fields.ContainsKey("FDecodeParms")) throw Invalid();
        var encoded = decrypted ?? _input[payload.Start..payload.End];
        bool isFlate = fields.TryGetValue("Filter", out var filter);
        bool filterArray = false;
        if (isFlate)
        {
            var cursor = CursorFor(filter);
            filterArray = cursor.Next == '[';
            if (filterArray) cursor.OpenArray();
            if (cursor.ReadName() != "FlateDecode" || filterArray && !cursor.TryCloseArray() || !cursor.AtEnd)
                throw Invalid();
        }
        int predictor = ReadStructuralPredictor(fields, isFlate, filterArray, xrefRowLength);
        int rowBytes = xrefRowLength + (predictor > 1 ? 1 : 0);
        int expected = rowBytes * xrefRowCount;
        int limit = maximumDecodedBytes - _decodedStructureBytes;
        if (expected > limit || encoded.Length == 0) throw Invalid();
        if (expected != 0) limit = expected;

        var decoded = new MemoryStream();
        try
        {
            if (isFlate)
                InflateStructure(encoded, decoded, limit);
            else
            {
                if (encoded.Length > limit) throw Invalid();
                decoded.Write(encoded.Span);
            }
            if (expected != 0 && decoded.Length != expected) throw Invalid();
            _decodedStructureBytes += (int)decoded.Length;
            if (predictor > 1) ApplyPngXrefPredictor(decoded, xrefRowLength, xrefRowCount);
            return decoded;
        }
        catch
        {
            if (decrypted is not null) CryptographicOperations.ZeroMemory(decoded.GetBuffer());
            decoded.Dispose();
            throw;
        }
    }

    private int ReadStructuralPredictor(Dictionary<string, NativePdfValueRange> fields, bool isFlate, bool filterArray, int xrefRowLength)
    {
        if (!fields.TryGetValue("DecodeParms", out var parameters)) return 1;
        if (!isFlate) throw Invalid();
        var cursor = CursorFor(parameters);
        if (cursor.TryKeyword("null"u8)) return cursor.AtEnd ? 1 : throw Invalid();
        if (filterArray) cursor.OpenArray();
        Dictionary<string, NativePdfValueRange>? values = cursor.TryKeyword("null"u8) ? null : cursor.ReadDictionary();
        if (filterArray && !cursor.TryCloseArray() || !cursor.AtEnd) throw Invalid();
        if (values is null) return 1;
        foreach (string name in values.Keys)
            if (name is not ("Predictor" or "Colors" or "BitsPerComponent" or "Columns"))
                throw Invalid();
        int predictor = Parameter("Predictor", 1);
        if (predictor == 1) return predictor;
        if (predictor is < 10 or > 15 || xrefRowLength <= 0 || Parameter("Columns", 1) != xrefRowLength ||
            Parameter("Colors", 1) != 1 || Parameter("BitsPerComponent", 8) != 8)
            throw Invalid();
        return predictor;

        int Parameter(string name, int defaultValue) => values.TryGetValue(name, out var value) ? ReadInteger(value) : defaultValue;
    }

    private void InflateStructure(ReadOnlyMemory<byte> encoded, MemoryStream output, int limit)
    {
        var header = encoded.Span;
        if (header.Length < 6 || (header[0] & 15) != 8 || header[0] >> 4 > 7 || (header[1] & 32) != 0 ||
            BinaryPrimitives.ReadUInt16BigEndian(header) % 31 != 0)
            throw Invalid();
        uint expectedChecksum = BinaryPrimitives.ReadUInt32BigEndian(header[^4..]);
        using var zipped = MemoryMarshal.TryGetArray(encoded, out var stored)
            ? new MemoryStream(stored.Array!, stored.Offset, stored.Count, writable: false)
            : new MemoryStream(encoded.ToArray(), writable: false);
        using var inflater = new ZLibStream(zipped, CompressionMode.Decompress);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16_384);
        try
        {
            int count;
            uint a = 1, b = 0;
            while ((count = inflater.Read(buffer, 0, 16_384)) != 0)
            {
                _token.ThrowIfCancellationRequested();
                if (count > limit - output.Length) throw Invalid();
                WriteProtectedScratch(output, buffer.AsSpan(0, count));
                foreach (byte component in buffer.AsSpan(0, count))
                {
                    a = (a + component) % 65_521;
                    b = (b + a) % 65_521;
                }
            }
            if ((b << 16 | a) != expectedChecksum) throw Invalid();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private void ApplyPngXrefPredictor(MemoryStream decoded, int columns, int count)
    {
        var buffer = decoded.GetBuffer();
        int source = 0, target = 0;
        for (int row = 0; row < count; row++)
        {
            _budget.Read();
            byte filter = buffer[source++];
            if (filter > 4) throw Invalid();
            for (int column = 0; column < columns; column++)
            {
                int left = column > 0 ? buffer[target - 1] : 0;
                int above = row > 0 ? buffer[target - columns] : 0;
                int upperLeft = row > 0 && column > 0 ? buffer[target - columns - 1] : 0;
                int prediction = filter switch
                {
                    1 => left,
                    2 => above,
                    3 => (left + above) / 2,
                    4 => Paeth(left, above, upperLeft),
                    _ => 0
                };
                buffer[target++] = unchecked((byte)(buffer[source++] + prediction));
            }
        }
        decoded.SetLength(target);
    }

    private static int Paeth(int left, int above, int upperLeft)
    {
        int estimate = left + above - upperLeft;
        int distanceLeft = Math.Abs(estimate - left), distanceAbove = Math.Abs(estimate - above);
        int distanceUpperLeft = Math.Abs(estimate - upperLeft);
        return distanceLeft <= distanceAbove && distanceLeft <= distanceUpperLeft ? left :
            distanceAbove <= distanceUpperLeft ? above : upperLeft;
    }
}
