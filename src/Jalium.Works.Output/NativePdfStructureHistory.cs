namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private const int MaximumRevisions = 256;
    private const int MaximumPageTreeRevisions = 512;
    private const int MaximumRevisionRows = MaximumObjects * 4;

    private NativePdfReference ReadIndexHistory(int offset, int startMarker, LinearizedLayout? linearized)
    {
        var cursor = Cursor(offset, startMarker);
        IndexRevision latest;
        if (linearized is { } layout && offset == layout.FirstIndex)
        {
            if (layout.MainMarker != startMarker) throw Invalid();
            latest = ReadLinearizedRevision(layout);
        }
        else
        {
            latest = ReadRevision(ref cursor, offset);
            if (!cursor.AtEnd) throw Invalid();
            latest = latest with { PhysicalEnd = latest.HasTable ? offset : startMarker };
        }
        if (_probeProtected && (!latest.Trailer.ContainsKey("Encrypt") || latest.Trailer.ContainsKey("Prev"))) throw Invalid();
        var revisions = new List<IndexRevision> { latest };
        var current = latest;
        int rowCount = current.Rows.Count;
        while (current.Trailer.TryGetValue("Prev", out var value))
        {
            _token.ThrowIfCancellationRequested();
            int previousOffset = ReadInteger(value);
            if (revisions.Count == _maximumRevisions || previousOffset < FirstBodyByte || previousOffset >= current.Offset) throw Invalid();
            IndexRevision previous;
            if (linearized is { } preceding && previousOffset == preceding.FirstIndex)
            {
                if (preceding.Length > current.Offset) throw Invalid();
                previous = ReadLinearizedRevision(preceding);
            }
            else
            {
                cursor = Cursor(previousOffset, current.Offset);
                previous = ReadRevision(ref cursor, previousOffset);
                cursor.SkipTrivia();
                int boundary = previous.HasTable ? previousOffset : cursor.Position;
                previous = previous with
                {
                    PhysicalEnd = boundary,
                    End = ReadHistoricalRevisionEnd(ref cursor, previousOffset, current.Offset)
                };
            }
            if (previous.Size > current.Size || previous.Rows.Count > MaximumRevisionRows - rowCount) throw Invalid();
            rowCount += previous.Rows.Count;
            current = previous;
            revisions.Add(current);
        }

        int start = FirstBodyByte;
        for (int index = revisions.Count - 1; index >= 0; index--)
        {
            _token.ThrowIfCancellationRequested();
            var revision = revisions[index];
            var physical = ApplyRevisionRows(revision.Rows.Values, start);
            if (revision.Linearization is { } firstPage)
                SetLinearizedObjectBounds(physical, start, revision, firstPage);
            else SetObjectBounds(physical, start, revision.PhysicalEnd);
            if (revision.IndexStream is { } stream)
            {
                if (stream.Offset < start || !_entries.TryGetValue(stream.Number, out var live) || !SamePhysical(live, stream))
                    throw Invalid();
                _structuralStreams.Add(stream.Number);
            }
            if (revision.HasTable &&
                (!_entries.TryGetValue(0, out var free) || free.InUse || free.Generation != 65_535))
                throw Invalid();

            if (_probeProtected) OpenProtectedSecurity(revision.Trailer);
            var unpacked = MaterializeCompressedObjects(start, revision.Rows);
            if (index == 0) ReadObjectEnvelopes();
            else
            {
                foreach (var entry in physical) ReadObjectEnvelope(entry, keepPageObject: false);
                foreach (var entry in unpacked) ReadObjectEnvelope(entry, keepPageObject: false);
            }

            var catalog = OpenEntry(GetEntry(revision.Root));
            var fields = catalog.ReadDictionary();
            if (ReadName(Required(fields, "Type")) != "Catalog") throw Invalid();
            catalog.ExpectKeyword("endobj"u8);
            if (!catalog.AtEnd) throw Invalid();
            start = revision.End;
        }
        _trailer = latest.Trailer;
        return latest.Root;
    }

    private IndexRevision ReadRevision(ref NativePdfStructureCursor cursor, int offset)
    {
        if (!_input.Span[offset..].StartsWith("xref"u8))
            return ReadCrossReferenceSection(ref cursor, offset);

        var table = ReadClassicSection(ref cursor, offset);
        if (!table.Trailer.Remove("XRefStm", out var pointer)) return table;
        if (_probeProtected) throw Invalid();
        int streamOffset = ReadInteger(pointer);
        if (streamOffset < FirstBodyByte || streamOffset >= offset) throw Invalid();
        var supplement = Cursor(streamOffset, offset);
        var additional = ReadCrossReferenceSection(ref supplement, streamOffset, physicalLimit: offset, supplemental: true, requireRoot: false);
        if (additional.Size > table.Size || additional.Root != default && additional.Root != table.Root) throw Invalid();
        // A hybrid stream supplies entries for this revision. The classic trailer supplies its history.
        foreach (var entry in additional.Rows.Values) table.Rows[entry.Number] = entry;
        return table with { IndexStream = additional.IndexStream };
    }

    private IndexRevision ReadClassicSection(ref NativePdfStructureCursor cursor, int offset,
        int? physicalLimit = null, bool requireRoot = true)
    {
        cursor.ExpectKeyword("xref"u8);
        var entries = new Dictionary<int, XrefEntry>();
        while (!cursor.TryKeyword("trailer"u8))
        {
            int first = cursor.ReadUnsigned(), count = cursor.ReadUnsigned();
            if (count == 0 || first >= _maximumClassicObjects || count > _maximumClassicObjects - first) throw Invalid();
            for (int index = 0; index < count; index++)
            {
                int number = first + index;
                var (address, generation, used) = cursor.ReadXrefLine();
                if (generation > 65_535 || used && (number == 0 || generation == 65_535 || address < FirstBodyByte ||
                        address >= (physicalLimit ?? offset)) ||
                    !entries.TryAdd(number, new(number, generation, address, used)))
                    throw Invalid();
            }
        }
        var trailer = cursor.ReadDictionary();
        int size = ReadInteger(Required(trailer, "Size"));
        if (size <= 1 || size > _maximumClassicObjects || entries.Count == 0 ||
            entries.Keys.Any(number => number >= size))
            throw Invalid();
        if (RejectUnopenedEncryption(trailer)) throw Invalid();
        return new(offset, size, ReadOptionalRoot(trailer, requireRoot), entries, trailer, HasTable: true);
    }

    private NativePdfReference ReadOptionalRoot(Dictionary<string, NativePdfValueRange> trailer, bool requireRoot) =>
        !requireRoot && !trailer.ContainsKey("Root") ? default : ReadReference(Required(trailer, "Root"));

    private XrefEntry[] ApplyRevisionRows(IEnumerable<XrefEntry> rows, int revisionStart)
    {
        var physical = new List<XrefEntry>();
        foreach (var current in rows)
        {
            _budget.Read();
            var row = current;
            _entries.TryGetValue(row.Number, out var inherited);
            if (row.InUse && row.StreamNumber == 0 && row.Offset < revisionStart)
            {
                // A repeated address must still identify the inherited live generation.
                if (inherited is null || !SamePhysical(inherited, row)) throw Invalid();
                continue;
            }
            if (row.GenerationOmitted && inherited is not null)
                row = row with { Generation = inherited.InUse ? 65_535 : inherited.Generation };
            if (inherited is not null && (row.Generation < inherited.Generation ||
                row.InUse && !inherited.InUse && row.Generation != inherited.Generation ||
                !row.InUse && inherited.InUse && row.Generation == inherited.Generation))
                throw Invalid();

            if (row.StreamNumber != 0 && inherited is { InUse: true } &&
                row.StreamNumber == inherited.StreamNumber && row.StreamIndex == inherited.StreamIndex)
                continue;
            UpdateCompressedStreamChildren(inherited?.StreamNumber ?? 0, row.StreamNumber);
            _structuralStreams.Remove(row.Number);
            _entries[row.Number] = row;
            if (row.InUse && row.StreamNumber == 0) physical.Add(row);
        }
        return [.. physical.OrderBy(entry => entry.Offset)];
    }

    private void UpdateCompressedStreamChildren(int previous, int current)
    {
        if (previous == current) return;
        if (previous != 0)
        {
            int remaining = _compressedStreamChildren[previous] - 1;
            if (remaining == 0) _compressedStreamChildren.Remove(previous);
            else _compressedStreamChildren[previous] = remaining;
        }
        if (current != 0)
            _compressedStreamChildren[current] = _compressedStreamChildren.GetValueOrDefault(current) + 1;
    }

    private static bool SamePhysical(XrefEntry existing, XrefEntry repeated) =>
        existing.InUse && existing.StreamNumber == 0 && repeated.InUse && repeated.StreamNumber == 0 &&
        existing.Offset == repeated.Offset && existing.Generation == repeated.Generation;

    private int ReadHistoricalRevisionEnd(ref NativePdfStructureCursor cursor, int expectedOffset, int limit)
    {
        cursor.ExpectKeyword("startxref"u8);
        if (cursor.ReadUnsigned() != expectedOffset) throw Invalid();
        var bytes = _input.Span;
        int position = cursor.Position;
        while (position < limit && NativePdfStructureCursor.IsWhitespace(bytes[position]) &&
            position - cursor.Position < 4096)
            position++;
        if (position == cursor.Position || !bytes[position..limit].StartsWith("%%EOF"u8)) throw Invalid();
        position += "%%EOF"u8.Length;
        int markerEnd = position;
        while (position < limit && bytes[position] is ((byte)' ' or (byte)'\t') && position - markerEnd < 4096)
            position++;
        if (position >= limit || bytes[position] is not ((byte)'\r' or (byte)'\n')) throw Invalid();
        if (bytes[position++] == '\r' && position < limit && bytes[position] == '\n') position++;
        return position;
    }

    private sealed record IndexRevision(int Offset, int Size, NativePdfReference Root,
        Dictionary<int, XrefEntry> Rows, Dictionary<string, NativePdfValueRange> Trailer, bool HasTable)
    {
        internal XrefEntry? IndexStream { get; init; }
        internal int PhysicalEnd { get; init; }
        internal int End { get; init; }
        internal LinearizedIndex? Linearization { get; init; }
    }
}
