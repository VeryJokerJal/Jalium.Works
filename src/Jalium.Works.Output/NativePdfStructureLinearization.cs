namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private LinearizedLayout? ReadLinearizedLayout()
    {
        int maximumHeader = Math.Min(_input.Length, _headerOffset + 4096);
        if (_input.Span[FirstBodyByte..maximumHeader].IndexOf("/Linearized"u8) < 0) return null;

        var cursor = Cursor(FirstBodyByte, maximumHeader);
        cursor.SkipTrivia();
        int offset = cursor.Position;
        int number = cursor.ReadUnsigned(), generation = cursor.ReadUnsigned();
        cursor.ExpectKeyword("obj"u8);
        if (!cursor.AtDictionary) return null;
        var dictionary = cursor.ReadDictionary();
        if (!dictionary.TryGetValue("Linearized", out var version) || dictionary.ContainsKey("Type")) return null;
        var value = CursorFor(version);
        if (value.ReadReal() != 1 || !value.AtEnd || number is <= 0 or >= MaximumObjects || generation != 0)
            throw Invalid();
        cursor.ExpectKeyword("endobj"u8);
        cursor.SkipTrivia();
        int length = ReadInteger(Required(dictionary, "L"));
        if (length <= cursor.Position || length > _input.Length) throw Invalid();
        var (firstIndex, mainMarker) = ReadTail(_input.Span[..length]);
        if (firstIndex != cursor.Position) throw Invalid();

        int firstPage = ReadInteger(Required(dictionary, "O")), pageCount = ReadInteger(Required(dictionary, "N"));
        int firstOrdinal = dictionary.TryGetValue("P", out var ordinal) ? ReadInteger(ordinal) : 0;
        int endFirstPage = ReadInteger(Required(dictionary, "E")), mainHint = ReadInteger(Required(dictionary, "T"));
        if (pageCount is < 1 or > MaximumPages || firstOrdinal < 0 || firstOrdinal >= pageCount ||
            firstPage <= 0 || firstPage >= _maximumClassicObjects || endFirstPage <= firstIndex ||
            mainHint < endFirstPage - 1 || mainHint >= mainMarker)
            throw Invalid();

        var ranges = CursorFor(Required(dictionary, "H"));
        ranges.OpenArray();
        var hints = new List<NativePdfValueRange>(2);
        while (!ranges.TryCloseArray())
        {
            int start = ranges.ReadUnsigned(), count = ranges.ReadUnsigned();
            if (hints.Count == 2 || start <= firstIndex || start >= mainMarker || count <= 0 || count > mainMarker - start ||
                hints.Any(hint => hint.Start < start + count && start < hint.End))
                throw Invalid();
            hints.Add(new(start, start + count));
        }
        if (!ranges.AtEnd || hints.Count == 0) throw Invalid();
        return new(length, firstIndex, mainMarker, mainHint, endFirstPage, pageCount, firstOrdinal, firstPage,
            new(number, generation, offset, true), hints);
    }

    private IndexRevision ReadLinearizedRevision(LinearizedLayout layout)
    {
        var cursor = Cursor(layout.FirstIndex, layout.MainMarker);
        var first = ReadLinearizedSection(ref cursor, layout.FirstIndex, layout.MainMarker, requireRoot: true);
        int firstStreamEnd = cursor.Position;
        if (!first.Trailer.Remove("Prev", out var pointer)) throw Invalid();
        int mainOffset = ReadInteger(pointer);
        if (mainOffset < layout.EndFirstPage || mainOffset >= layout.MainMarker || layout.MainHint < mainOffset - 1)
            throw Invalid();
        int firstData;
        if (first.HasTable || cursor.Next == 's')
            firstData = ReadHistoricalRevisionEnd(ref cursor, expectedOffset: 0, mainOffset);
        else
        {
            cursor.SkipTrivia();
            firstData = cursor.Position;
        }
        if (firstData > layout.EndFirstPage) throw Invalid();

        var mainCursor = Cursor(mainOffset, layout.MainMarker);
        var main = ReadLinearizedSection(ref mainCursor, mainOffset, layout.MainMarker, requireRoot: false);
        if (!mainCursor.AtEnd || main.Trailer.ContainsKey("Prev") || first.HasTable != main.HasTable ||
            main.Size > first.Size || main.Root != default && main.Root != first.Root)
            throw Invalid();
        foreach (var (number, entry) in main.Rows)
            if (!first.Rows.TryAdd(number, entry)) throw Invalid();
        return first with
        {
            End = layout.Length,
            PhysicalEnd = main.HasTable ? mainOffset : layout.MainMarker,
            IndexStream = main.IndexStream,
            Linearization = new(layout, first.IndexStream, firstStreamEnd, firstData)
        };
    }

    private IndexRevision ReadLinearizedSection(ref NativePdfStructureCursor cursor, int offset, int limit, bool requireRoot)
    {
        var section = _input.Span[offset..limit].StartsWith("xref"u8)
            ? ReadClassicSection(ref cursor, offset, physicalLimit: limit, requireRoot: requireRoot)
            : ReadCrossReferenceSection(ref cursor, offset, physicalLimit: limit, requireRoot: requireRoot);
        if (section.Trailer.ContainsKey("XRefStm")) throw Invalid();
        return section;
    }

    private void SetLinearizedObjectBounds(XrefEntry[] physical, int start, IndexRevision revision, LinearizedIndex prefix)
    {
        if (start != FirstBodyByte) throw Invalid();
        var initial = new List<XrefEntry>();
        var remaining = new List<XrefEntry>();
        foreach (var entry in physical)
        {
            if (entry.Offset < revision.Offset) initial.Add(entry);
            else if (entry.Offset >= prefix.FirstData) remaining.Add(entry);
            else if (prefix.FirstStream is { } stream && entry.Number == stream.Number && SamePhysical(entry, stream))
                entry.End = prefix.FirstStreamEnd;
            else throw Invalid();
        }
        if (initial.Count != 1 || !SamePhysical(initial[0], prefix.Layout.Dictionary) ||
            revision.HasTable != (prefix.FirstStream is null))
            throw Invalid();
        SetObjectBounds([.. initial], start, revision.Offset);
        SetObjectBounds([.. remaining], prefix.FirstData, revision.PhysicalEnd);
        _structuralStreams.Add(initial[0].Number);
        if (prefix.FirstStream is { } first)
        {
            if (!_entries.TryGetValue(first.Number, out var live) || !SamePhysical(live, first) || live.End <= live.Offset)
                throw Invalid();
            _structuralStreams.Add(first.Number);
        }
        foreach (var hint in prefix.Layout.Hints)
        {
            var entry = remaining.FirstOrDefault(candidate => candidate.Offset == hint.Start);
            if (entry is null || hint.End > entry.End || !_structuralStreams.Add(entry.Number)) throw Invalid();
            var cursor = OpenEntry(entry);
            var fields = cursor.ReadDictionary();
            cursor.ExpectKeyword("stream"u8);
            cursor.SkipStream(ReadStreamLength(Required(fields, "Length")));
            cursor.ExpectKeyword("endobj"u8);
            if (cursor.Position > hint.End || !Cursor(cursor.Position, hint.End).AtEnd) throw Invalid();
        }
    }

    private sealed record LinearizedLayout(int Length, int FirstIndex, int MainMarker, int MainHint, int EndFirstPage,
        int PageCount, int FirstPageIndex, int FirstPageObject, XrefEntry Dictionary, List<NativePdfValueRange> Hints);

    private sealed record LinearizedIndex(LinearizedLayout Layout, XrefEntry? FirstStream, int FirstStreamEnd, int FirstData);
}
