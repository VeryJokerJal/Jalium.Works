using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace Jalium.Works.Output;

internal sealed partial class ManagedOpenTypeFace
{
    /// <summary>Rebuilds a static TrueType face for positioned output while preserving the original glyph IDs.</summary>
    internal bool TryCreateSubset(ReadOnlySpan<ushort> glyphs, int maximumBytes, [NotNullWhen(true)] out byte[]? sfnt,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        sfnt = null;
        const int permittedEmbedding = 0x0004 | 0x0008;
        if (_flavor != TrueType || !CanReadOutlines || !HasEmbeddingFlags || (EmbeddingFlags & ~permittedEmbedding) != 0 ||
            maximumBytes is < 12 or > MaxFontBytes || glyphs.Length > ushort.MaxValue || TableTags.Any(UnsupportedSubsetTable)) return false;
        var maxp = GetTable(MaxpTag).Span;
        var sourcePost = GetTable(PostTag).Span;
        var sourceOs2 = GetTable(Os2Tag).Span;
        if (maxp.Length < 32 || U32(maxp, 0) != TrueType || sourcePost.Length < 32 || sourceOs2.Length < 78 ||
            GetTable(NameTag).Length < 6) return false;

        var subset = new SubsetGlyphs(this, maximumBytes, token);
        if (!subset.Include(0)) return false;
        foreach (ushort glyph in glyphs)
            if (!subset.Include(glyph)) return false;

        if (!TryBuildSubsetCmap(subset, maximumBytes, token, out var cmap, out int first, out int last)) return false;
        bool longLocations = subset.GlyfLength > 2 * ushort.MaxValue;
        int locaSize = (GlyphCount + 1) * (longLocations ? 4 : 2);
        byte[] head = GetTable(HeadTag).ToArray();
        Put16(head, 50, longLocations ? 1 : 0);
        byte[] post = sourcePost[..32].ToArray();
        Put32(post, 0, 0x00030000); // The subset keeps its numeric glyph IDs and needs no glyph-name array.
        byte[] os2 = sourceOs2.ToArray();
        Put16(os2, 64, Math.Min(first, ushort.MaxValue));
        Put16(os2, 66, Math.Min(last, ushort.MaxValue));

        var tables = new List<(uint Tag, ReadOnlyMemory<byte> Bytes)>();
        foreach (uint tag in TableTags)
        {
            if (tag is HheaTag or HmtxTag or MaxpTag or NameTag or
                0x63767420 or 0x6670676D or 0x70726570 or 0x67617370) // cvt, fpgm, prep, gasp
                tables.Add((tag, GetTable(tag)));
        }
        tables.Add((CmapTag, cmap));
        tables.Add((HeadTag, head));
        tables.Add((Os2Tag, os2));
        tables.Add((PostTag, post));
        int length = 12 + (tables.Count + 2) * 16 + Pad4(subset.GlyfLength) + Pad4(locaSize);
        foreach (var (_, bytes) in tables) length += Pad4(bytes.Length);
        if (length > maximumBytes) return false;

        byte[] glyf = new byte[subset.GlyfLength], loca = new byte[locaSize];
        subset.WriteGlyphs(glyf, loca, longLocations);
        tables.Add((GlyfTag, glyf));
        tables.Add((LocaTag, loca));
        tables.Sort((firstTable, secondTable) => firstTable.Tag.CompareTo(secondTable.Tag));
        sfnt = WriteStandaloneSfnt(tables.ToArray(), length, token);
        return true;
    }

    private static bool UnsupportedSubsetTable(uint tag) => tag is
        0x43464620 or 0x43464632 or // CFF, CFF2
        0x66766172 or 0x67766172 or 0x61766172 or 0x63766172 or 0x48564152 or 0x56564152 or 0x4D564152; // variations

    private sealed class SubsetGlyphs(ManagedOpenTypeFace face, int maximumBytes, CancellationToken token)
    {
        private const int MaximumDepth = 24, MaximumGlyphComponents = 512, MaximumGlyphPoints = 65_536;
        private readonly GlyphEntry[] _entries = new GlyphEntry[face.GlyphCount];
        private readonly List<OpenTypePoint[]> _contours = [];
        private int _pointsRemaining = 2_000_000, _referencesRemaining = 262_144, _visits;
        internal int GlyfLength { get; private set; }

        internal bool Contains(uint glyph) => glyph < _entries.Length && _entries[glyph].Depth > 0;

        internal bool Include(ushort glyph, int level = 0)
        {
            if ((++_visits & 1023) == 0) token.ThrowIfCancellationRequested();
            if (level == MaximumDepth || glyph >= _entries.Length) return false;
            ref var entry = ref _entries[glyph];
            if (entry.Depth != 0) return entry.Depth > 0;
            if (!face.TryGetGlyphData(glyph, out var data)) return false;
            entry = new(-1, 0, 0);
            int bytes = (data.Length + 1) & ~1;
            if (bytes > maximumBytes - GlyfLength) return false;
            GlyfLength += bytes;
            if (data.IsEmpty)
            {
                entry = new(1, 1, 0);
                return true;
            }
            if (data.Length < 10) return false;
            int contours = I16(data, 0);
            if (contours < 0) return IncludeComposite(data, level, out entry);
            int previousPoints = _pointsRemaining;
            _contours.Clear();
            if (!ReadSimpleOutline(data, contours, _contours, ref _pointsRemaining) || previousPoints - _pointsRemaining > MaximumGlyphPoints)
                return false;
            entry = new(1, 1, previousPoints - _pointsRemaining);
            return true;
        }

        private bool IncludeComposite(ReadOnlySpan<byte> data, int level, out GlyphEntry entry)
        {
            const int Wide = 0x0001, Coordinates = 0x0002, Scale = 0x0008, More = 0x0020, Axes = 0x0040,
                Matrix = 0x0080, Instructions = 0x0100, Offsets = 0x1800, Reserved = 0xE010;
            entry = new(-1, 0, 0);
            int offset = 10, flags, depth = 1, components = 1, points = 0;
            bool hasInstructions = false;
            do
            {
                if (_referencesRemaining-- <= 0 || !Fits(data, offset, 4)) return false;
                flags = U16(data, offset);
                int transformLength = (flags & (Scale | Axes | Matrix)) switch { 0 => 0, Scale => 2, Axes => 4, Matrix => 8, _ => -1 };
                int argumentWidth = (flags & Wide) != 0 ? 2 : 1;
                int child = U16(data, offset + 2);
                offset += 4;
                if ((flags & Reserved) != 0 || (flags & Offsets) == Offsets || transformLength < 0 ||
                    !Fits(data, offset, 2 * argumentWidth + transformLength) || !Include((ushort)child, level + 1)) return false;
                var component = _entries[child];
                if ((flags & Coordinates) == 0)
                {
                    int parentPoint = argumentWidth == 2 ? U16(data, offset) : data[offset];
                    int childPoint = argumentWidth == 2 ? U16(data, offset + 2) : data[offset + 1];
                    if (parentPoint >= points || childPoint >= component.Points) return false;
                }
                depth = Math.Max(depth, component.Depth + 1);
                components += component.Components;
                points += component.Points;
                if (depth > MaximumDepth || components > MaximumGlyphComponents || points > MaximumGlyphPoints) return false;
                hasInstructions |= (flags & Instructions) != 0;
                offset += 2 * argumentWidth + transformLength;
            } while ((flags & More) != 0);
            if (hasInstructions && (!Fits(data, offset, 2) || !Fits(data, offset + 2, U16(data, offset)))) return false;
            entry = new(depth, components, points);
            return true;
        }

        internal void WriteGlyphs(Span<byte> glyf, Span<byte> loca, bool longLocations)
        {
            int offset = 0;
            for (int id = 0; id <= _entries.Length; id++)
            {
                if ((id & 1023) == 0) token.ThrowIfCancellationRequested();
                if (longLocations) Put32(loca, id * 4, (uint)offset);
                else Put16(loca, id * 2, offset / 2);
                if (!Contains((uint)id)) continue;
                if (!face.TryGetGlyphData((ushort)id, out var glyph)) throw new InvalidDataException("The glyph source changed.");
                glyph.CopyTo(glyf[offset..]);
                offset += (glyph.Length + 1) & ~1;
            }
        }

        private readonly record struct GlyphEntry(int Depth, int Components, int Points);
    }

    private bool TryBuildSubsetCmap(SubsetGlyphs glyphs, int maximumBytes, CancellationToken token,
        [NotNullWhen(true)] out byte[]? cmap, out int first, out int last)
    {
        cmap = null;
        first = last = ushort.MaxValue;
        var ranges = new List<SubsetCmapRange>();
        int rangeLimit = Math.Min(65_535, maximumBytes / 2);
        for (int scalar = 0; scalar < ushort.MaxValue; scalar++)
        {
            if ((scalar & 4095) == 0) token.ThrowIfCancellationRequested();
            ushort glyph = FindGlyph(scalar);
            if (!Add(scalar, glyph)) return false;
        }
        int bmpCount = ranges.Count;
        var unicode = _fullMap.Bytes.Span;
        for (int group = 0; group < _fullMap.Entries; group++)
        {
            if ((group & 1023) == 0) token.ThrowIfCancellationRequested();
            int offset = 16 + group * 12;
            uint start = U32(unicode, offset), end = U32(unicode, offset + 4), glyph = U32(unicode, offset + 8);
            for (uint scalar = Math.Max(0x10000u, start); scalar <= end; scalar++)
            {
                if ((scalar & 4095) == 0) token.ThrowIfCancellationRequested();
                ulong index = _fullMap.Format == 12 ? glyph + (ulong)(scalar - start) : glyph;
                if (index < (uint)GlyphCount && !Add((int)scalar, (uint)index)) return false;
            }
        }

        bool supplementary = ranges.Count > bmpCount;
        int bmpLength = 16 + 8 * (bmpCount + 1);
        List<(int Start, int End)>? indexed = null;
        if (bmpLength > ushort.MaxValue)
        {
            indexed = CompactBmpCmap(ranges, bmpCount, out bmpLength);
            if (bmpLength > ushort.MaxValue)
            {
                if (!supplementary) return false;
                bmpLength = 0;
            }
        }
        int tables = bmpLength == 0 || !supplementary ? 1 : 2;
        int length = 4 + tables * 8 + bmpLength + (supplementary ? 16 + ranges.Count * 12 : 0);
        if (length > maximumBytes) return false;
        cmap = new byte[length];
        Put16(cmap, 2, tables);
        int subtable = 4 + tables * 8;
        if (bmpLength > 0)
        {
            Put16(cmap, 4, 3);
            Put16(cmap, 6, 1);
            Put32(cmap, 8, (uint)subtable);
            WriteBmpCmap(cmap.AsSpan(subtable, bmpLength), ranges, bmpCount, indexed);
            subtable += bmpLength;
        }
        if (supplementary)
        {
            int record = bmpLength > 0 ? 12 : 4;
            Put16(cmap, record, 3);
            Put16(cmap, record + 2, 10);
            Put32(cmap, record + 4, (uint)subtable);
            var map = cmap.AsSpan(subtable);
            Put16(map, 0, 12);
            Put32(map, 4, (uint)map.Length);
            Put32(map, 12, (uint)ranges.Count);
            for (int index = 0; index < ranges.Count; index++)
            {
                var range = ranges[index];
                Put32(map, 16 + index * 12, (uint)range.First);
                Put32(map, 20 + index * 12, (uint)range.Last);
                Put32(map, 24 + index * 12, range.Glyph);
            }
        }
        if (ranges.Count > 0) { first = ranges[0].First; last = ranges[^1].Last; }
        return true;

        bool Add(int scalar, uint glyph)
        {
            if (glyph == 0 || !glyphs.Contains(glyph)) return true;
            if (ranges.Count > 0 && ranges[^1] is var prior && prior.Last + 1 == scalar &&
                prior.Glyph + scalar - prior.First == glyph)
            {
                ranges[^1] = prior with { Last = scalar };
                return true;
            }
            if (ranges.Count == rangeLimit) return false;
            ranges.Add(new(scalar, scalar, glyph));
            return true;
        }
    }

    private static List<(int Start, int End)> CompactBmpCmap(List<SubsetCmapRange> ranges, int count, out int length)
    {
        var indexed = new List<(int Start, int End)>();
        length = 24;
        for (int next = 0; next < count;)
        {
            int start = next++;
            // Dense but nonsequential GIDs can share an explicit glyph array rather than separate delta records.
            while (next < count && ranges[next].First - ranges[next - 1].Last <= 4) next++;
            indexed.Add((start, next));
            length += 8;
            if (next - start > 1) length += 2 * (ranges[next - 1].Last - ranges[start].First + 1);
        }
        return indexed;
    }

    private static void WriteBmpCmap(Span<byte> data, List<SubsetCmapRange> ranges, int count,
        List<(int Start, int End)>? indexed)
    {
        int mappedSegments = indexed?.Count ?? count;
        int segments = mappedSegments + 1; // A format 4 subtable ends with the U+FFFF sentinel.
        int selector = BitOperations.Log2((uint)segments);
        int searchRange = 2 << selector;
        Put16(data, 0, 4);
        Put16(data, 2, data.Length);
        Put16(data, 6, segments * 2);
        Put16(data, 8, searchRange);
        Put16(data, 10, selector);
        Put16(data, 12, segments * 2 - searchRange);
        int glyphArray = 16 + segments * 8;
        for (int index = 0; index < segments; index++)
        {
            bool sentinel = index == mappedSegments;
            var (start, end) = sentinel || indexed is null ? (index, index + 1) : indexed[index];
            int first = sentinel ? ushort.MaxValue : ranges[start].First;
            int last = sentinel ? ushort.MaxValue : ranges[end - 1].Last;
            Put16(data, 14 + index * 2, last);
            Put16(data, 16 + (segments + index) * 2, first);
            if (end - start == 1)
            {
                int glyph = sentinel ? 0 : (int)ranges[start].Glyph;
                Put16(data, 16 + (2 * segments + index) * 2, glyph - first);
                continue;
            }
            int rangeOffset = 16 + (3 * segments + index) * 2;
            Put16(data, rangeOffset, glyphArray - rangeOffset);
            for (int rangeIndex = start; rangeIndex < end; rangeIndex++)
            {
                var range = ranges[rangeIndex];
                for (int scalar = range.First; scalar <= range.Last; scalar++)
                    Put16(data, glyphArray + (scalar - first) * 2, (int)range.Glyph + scalar - range.First);
            }
            glyphArray += (last - first + 1) * 2;
        }
    }

    private readonly record struct SubsetCmapRange(int First, int Last, uint Glyph);
}
