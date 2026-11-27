using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Text;

namespace Jalium.Works.Output;

internal readonly record struct OpenTypeBounds(short XMin, short YMin, short XMax, short YMax);
internal readonly record struct OpenTypePoint(float X, float Y, bool OnCurve);
internal sealed record OpenTypeOutline(OpenTypePoint[][] Contours);

/// <summary>A read-only view over one sfnt face. The caller owns the source bytes for the lifetime of the face.</summary>
internal sealed partial class ManagedOpenTypeFace
{
    private const uint TrueType = 0x00010000, AppleTrueType = 0x74727565, PostScript = 0x4F54544F, Collection = 0x74746366;
    private const uint HeadTag = 0x68656164, HheaTag = 0x68686561, HmtxTag = 0x686D7478, Os2Tag = 0x4F532F32;
    private const uint MaxpTag = 0x6D617870, NameTag = 0x6E616D65, CmapTag = 0x636D6170, PostTag = 0x706F7374;
    private const uint GlyfTag = 0x676C7966, LocaTag = 0x6C6F6361, SignatureTag = 0x44534947;
    private const int MaxFontBytes = 64 * 1024 * 1024, MaxTables = 128, MaxFaces = 256;
    private readonly ReadOnlyMemory<byte> _data, _horizontalMetrics, _locations, _glyphData;
    private readonly Dictionary<uint, TableRecord> _tables;
    private readonly Cmap _fullMap, _bmpMap;
    private readonly uint _flavor;
    private readonly int _horizontalMetricCount;
    private readonly bool _longLocations;

    private ManagedOpenTypeFace(ReadOnlyMemory<byte> data, int collectionIndex, uint flavor, Dictionary<uint, TableRecord> tables,
        Cmap fullMap, Cmap bmpMap)
    {
        _data = data;
        _tables = tables;
        _flavor = flavor;
        _fullMap = fullMap;
        _bmpMap = bmpMap;
        CollectionIndex = collectionIndex;
        TableTags = tables.Keys.Order().ToArray();
        var head = GetTable(HeadTag).Span;
        var hhea = GetTable(HheaTag).Span;
        var os2 = GetTable(Os2Tag).Span;
        var post = GetTable(PostTag).Span;
        UnitsPerEm = U16(head, 18);
        GlyphCount = U16(GetTable(MaxpTag).Span, 4);
        XMin = I16(head, 36);
        YMin = I16(head, 38);
        XMax = I16(head, 40);
        YMax = I16(head, 42);
        _horizontalMetricCount = U16(hhea, 34);
        _horizontalMetrics = GetTable(HmtxTag);
        HheaAscent = I16(hhea, 4);
        HheaDescent = I16(hhea, 6);
        HheaLineGap = I16(hhea, 8);
        bool useTypographicMetrics = os2.Length >= 74 && (U16(os2, 62) & 0x80) != 0;
        Ascent = useTypographicMetrics ? I16(os2, 68) : HheaAscent;
        Descent = useTypographicMetrics ? I16(os2, 70) : HheaDescent;
        LineGap = useTypographicMetrics ? I16(os2, 72) : HheaLineGap;
        var style = ReadStyle(head, os2);
        Weight = style.Weight;
        Width = style.Width;
        EmbeddingFlags = style.EmbeddingFlags;
        HasEmbeddingFlags = style.HasEmbeddingFlags;
        Italic = style.Italic;
        ItalicAngle = post.Length >= 8 ? I32(post, 4) / 65536f : 0;
        var names = ReadNames(GetTable(NameTag).Span);
        FamilyName = names.FamilyName;
        LegacyFamilyName = names.LegacyFamily ?? FamilyName;
        SubfamilyName = names.TypographicSubfamily ?? names.LegacySubfamily ?? "";
        PostScriptName = names.PostScript;

        _glyphData = GetTable(GlyfTag);
        _locations = GetTable(LocaTag);
        int offsetFormat = I16(head, 50);
        _longLocations = offsetFormat == 1;
        CanReadOutlines = _tables.ContainsKey(GlyfTag) && (offsetFormat is 0 or 1) &&
            _locations.Length >= (GlyphCount + 1) * (_longLocations ? 4 : 2);
        if (flavor == PostScript && !IsVariable && !GetTable(CffTag).IsEmpty) _cffGlyphs = [];
    }

    internal int CollectionIndex { get; }
    internal ReadOnlyMemory<byte> SourceData => _data;
    internal string FamilyName { get; }
    internal string LegacyFamilyName { get; }
    internal string SubfamilyName { get; }
    internal string? PostScriptName { get; }
    internal int Weight { get; }
    internal int Width { get; }
    internal bool Italic { get; }
    internal float ItalicAngle { get; }
    internal ushort EmbeddingFlags { get; }
    internal bool HasEmbeddingFlags { get; }
    internal bool IsVariable => _tables.ContainsKey(VariationTag);
    internal int UnitsPerEm { get; }
    internal int GlyphCount { get; }
    internal int Ascent { get; }
    internal int Descent { get; }
    internal int LineGap { get; }
    internal int HheaAscent { get; }
    internal int HheaDescent { get; }
    internal int HheaLineGap { get; }
    internal short XMin { get; }
    internal short YMin { get; }
    internal short XMax { get; }
    internal short YMax { get; }
    internal OpenTypeBounds Bounds => new(XMin, YMin, XMax, YMax);
    internal bool CanReadOutlines { get; }
    internal IReadOnlyList<uint> TableTags { get; }

    internal static int CountFaces(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 12 or > MaxFontBytes) return 0;
        uint signature = U32(data, 0);
        if (SupportedFlavor(signature)) return 1;
        if (signature != Collection || U32(data, 4) is not (0x00010000 or 0x00020000)) return 0;
        uint count = U32(data, 8);
        return count is >= 1 and <= MaxFaces && Fits(data, 12, (int)count * 4) ? (int)count : 0;
    }

    internal static bool TryOpen(ReadOnlyMemory<byte> bytes, int collectionIndex, [NotNullWhen(true)] out ManagedOpenTypeFace? face) =>
        TryOpen(bytes, collectionIndex, requireCharacterMap: true, out face);

    // A PDF CIDFont with an explicit glyph selection map can embed only glyph-level tables.
    internal static bool TryOpenForGlyphIds(ReadOnlyMemory<byte> bytes, int collectionIndex,
        [NotNullWhen(true)] out ManagedOpenTypeFace? face) => TryOpen(bytes, collectionIndex, requireCharacterMap: false, out face);

    private static bool TryOpen(ReadOnlyMemory<byte> bytes, int collectionIndex, bool requireCharacterMap,
        [NotNullWhen(true)] out ManagedOpenTypeFace? face)
    {
        face = null;
        var data = bytes.Span;
        if ((uint)collectionIndex >= (uint)CountFaces(data)) return false;
        uint sfntOffset = U32(data, 0) == Collection ? U32(data, 12 + collectionIndex * 4) : 0;
        if (sfntOffset > int.MaxValue || !Fits(data, (int)sfntOffset, 12)) return false;
        int offset = (int)sfntOffset;
        uint flavor = U32(data, offset);
        int count = U16(data, offset + 4);
        if (!SupportedFlavor(flavor) || count is < 1 or > MaxTables || !Fits(data, offset + 12, count * 16)) return false;
        if (!TryReadTableDirectory(data.Slice(offset + 12, count * 16), data.Length, out var tables)) return false;
        if (!FindTable(HeadTag, 54, out var head) || !FindTable(MaxpTag, 6, out var maxp) ||
            !FindTable(HheaTag, 36, out var hhea) || !FindTable(HmtxTag, 4, out var hmtx))
            return false;
        var header = data.Slice(head.Offset, head.Length);
        int glyphCount = U16(data, maxp.Offset + 4);
        int metricCount = U16(data, hhea.Offset + 34);
        if (U32(header, 12) != 0x5F0F3CF5 || U16(header, 18) is < 16 or > 16384 ||
            glyphCount == 0 || metricCount < 1 || metricCount > glyphCount ||
            hmtx.Length < metricCount * 4 + (glyphCount - metricCount) * 2)
            return false;
        Cmap full = default, bmp = default;
        if (requireCharacterMap &&
            (!FindTable(CmapTag, 4, out var cmap) || !ReadCmaps(bytes.Slice(cmap.Offset, cmap.Length), out full, out bmp)))
            return false;
        face = new(bytes, collectionIndex, flavor, tables, full, bmp);
        return true;

        bool FindTable(uint tag, int minimum, out TableRecord info) => tables.TryGetValue(tag, out info) && info.Length >= minimum;
    }

    private static bool TryReadTableDirectory(ReadOnlySpan<byte> directory, long fileLength,
        [NotNullWhen(true)] out Dictionary<uint, TableRecord>? tables)
    {
        var records = new Dictionary<uint, TableRecord>(directory.Length / 16);
        tables = null;
        long footprint = 12 + directory.Length;
        for (int offset = 0; offset < directory.Length; offset += 16)
        {
            uint tag = U32(directory, offset);
            uint start = U32(directory, offset + 8), length = U32(directory, offset + 12);
            if (start > fileLength || length > fileLength - start || !records.TryAdd(tag, new((int)start, (int)length)))
                return false;
            footprint += (length + 3L) & ~3L;
            if (footprint > MaxFontBytes) return false;
        }
        tables = records;
        return true;
    }

    internal ReadOnlyMemory<byte> GetTable(uint tag) => _tables.TryGetValue(tag, out var info) ? _data.Slice(info.Offset, info.Length) : default;

    internal ushort FindGlyph(int scalar)
    {
        if (!Rune.IsValid(scalar)) return 0;
        uint glyph = _fullMap.Lookup(scalar);
        if (glyph == 0) glyph = _bmpMap.Lookup(scalar);
        return glyph < GlyphCount ? (ushort)glyph : (ushort)0;
    }

    internal int GetAdvance(ushort glyph) => glyph < GlyphCount
        ? U16(_horizontalMetrics.Span, Math.Min(glyph, _horizontalMetricCount - 1) * 4) : 0;

    internal int GetLeftSideBearing(ushort glyph) => glyph < GlyphCount
        ? I16(_horizontalMetrics.Span, glyph < _horizontalMetricCount ? glyph * 4 + 2 :
            _horizontalMetricCount * 4 + (glyph - _horizontalMetricCount) * 2) : 0;

    internal OpenTypeBounds? GetGlyphBounds(ushort glyph)
    {
        if (CanReadCffOutlines) return ReadCffBounds(glyph);
        return TryGetGlyphData(glyph, out var data) && data.Length >= 10
            ? new(I16(data, 2), I16(data, 4), I16(data, 6), I16(data, 8)) : null;
    }

    /// <summary>Reads default-instance TrueType contours in font units. Hinting bytecode is skipped.</summary>
    internal bool TryReadOutline(ushort glyph, [NotNullWhen(true)] out OpenTypeOutline? outline)
    {
        outline = null;
        var contours = new List<OpenTypePoint[]>();
        Span<ushort> ancestors = stackalloc ushort[24];
        int pointsRemaining = 65_536, glyphsRemaining = 512;
        if (!ReadOutline(glyph, contours, ancestors, 0, ref pointsRemaining, ref glyphsRemaining)) return false;
        outline = new(contours.ToArray());
        return true;
    }

    private bool TryGetGlyphData(ushort glyph, out ReadOnlySpan<byte> data)
    {
        data = default;
        if (!CanReadOutlines || glyph >= GlyphCount) return false;
        var offsets = _locations.Span;
        uint first = _longLocations ? U32(offsets, glyph * 4) : 2u * U16(offsets, glyph * 2);
        uint end = _longLocations ? U32(offsets, (glyph + 1) * 4) : 2u * U16(offsets, (glyph + 1) * 2);
        if (first > end || end > _glyphData.Length) return false;
        data = _glyphData.Span.Slice((int)first, (int)(end - first));
        return true;
    }

    private bool ReadOutline(ushort glyph, List<OpenTypePoint[]> contours, Span<ushort> ancestors, int depth,
        ref int pointsRemaining, ref int glyphsRemaining)
    {
        if (depth == ancestors.Length || glyphsRemaining-- <= 0 || ancestors[..depth].Contains(glyph) ||
            !TryGetGlyphData(glyph, out var data))
            return false;
        if (data.IsEmpty) return true;
        if (data.Length < 10) return false;
        int contourCount = I16(data, 0);
        if (contourCount >= 0) return ReadSimpleOutline(data, contourCount, contours, ref pointsRemaining);
        ancestors[depth] = glyph;
        return ReadCompoundOutline(data, contours, ancestors, depth + 1, ref pointsRemaining, ref glyphsRemaining);
    }

    private static bool ReadSimpleOutline(ReadOnlySpan<byte> data, int contourCount, List<OpenTypePoint[]> contours, ref int pointsRemaining)
    {
        if (contourCount == 0) return data.Length == 10 || Fits(data, 12, data.Length >= 12 ? U16(data, 10) : 0);
        int offset = 10 + 2 * contourCount;
        if (contourCount > 4_096 - contours.Count || !Fits(data, offset, 2)) return false;
        int pointCount = U16(data, offset - 2) + 1;
        int previous = -1;
        for (int index = 0; index < contourCount; index++)
        {
            int end = U16(data, 10 + index * 2);
            if (end <= previous) return false;
            previous = end;
        }
        int instructions = U16(data, offset);
        offset += 2;
        if (pointCount > pointsRemaining || !Fits(data, offset, instructions)) return false;
        pointsRemaining -= pointCount;
        offset += instructions;
        var flags = new byte[pointCount];
        for (int point = 0; point < pointCount;)
        {
            if (offset == data.Length) return false;
            byte value = data[offset++];
            int repeat = 1;
            if ((value & 8) != 0)
            {
                if (offset == data.Length) return false;
                repeat += data[offset++];
            }
            if (repeat > pointCount - point) return false;
            flags.AsSpan(point, repeat).Fill(value);
            point += repeat;
        }
        var xCoordinates = new int[pointCount];
        int x = 0, y = 0;
        for (int point = 0; point < pointCount; point++)
        {
            if (!ReadCoordinate(data, ref offset, flags[point], 2, 16, ref x)) return false;
            xCoordinates[point] = x;
        }
        int first = 0;
        for (int contour = 0; contour < contourCount; contour++)
        {
            int end = U16(data, 10 + contour * 2) + 1;
            var points = new OpenTypePoint[end - first];
            for (int index = first; index < end; index++)
            {
                byte flag = flags[index];
                if (!ReadCoordinate(data, ref offset, flag, 4, 32, ref y)) return false;
                points[index - first] = new(xCoordinates[index], y, (flag & 1) != 0);
            }
            contours.Add(points);
            first = end;
        }
        return true;
    }

    private static bool ReadCoordinate(ReadOnlySpan<byte> data, ref int offset, byte flag, int shortMask, int sameMask, ref int value)
    {
        if ((flag & shortMask) != 0)
        {
            if (offset == data.Length) return false;
            int delta = data[offset++];
            value += (flag & sameMask) != 0 ? delta : -delta;
        }
        else if ((flag & sameMask) == 0)
        {
            if (!Fits(data, offset, 2)) return false;
            value += I16(data, offset);
            offset += 2;
        }
        return value is >= short.MinValue and <= short.MaxValue;
    }

    private bool ReadCompoundOutline(ReadOnlySpan<byte> data, List<OpenTypePoint[]> contours, Span<ushort> ancestors, int depth,
        ref int pointsRemaining, ref int glyphsRemaining)
    {
        const int LargeArguments = 0x0001, AtCoordinate = 0x0002, Scale = 0x0008, More = 0x0020;
        const int ScaleAxes = 0x0040, Matrix = 0x0080, Instructions = 0x0100, ScaledOffset = 0x0800, UnscaledOffset = 0x1000;
        int firstContour = contours.Count, offset = 10, flags;
        bool hasInstructions = false;
        do
        {
            if (!Fits(data, offset, 4)) return false;
            flags = U16(data, offset);
            ushort child = U16(data, offset + 2);
            offset += 4;
            bool wide = (flags & LargeArguments) != 0, atCoordinate = (flags & AtCoordinate) != 0;
            if (!Fits(data, offset, wide ? 4 : 2)) return false;
            int arg1 = wide ? atCoordinate ? I16(data, offset) : U16(data, offset) :
                atCoordinate ? unchecked((sbyte)data[offset]) : data[offset];
            int arg2 = wide ? atCoordinate ? I16(data, offset + 2) : U16(data, offset + 2) :
                atCoordinate ? unchecked((sbyte)data[offset + 1]) : data[offset + 1];
            offset += wide ? 4 : 2;
            float xx = 1, xy = 0, yx = 0, yy = 1;
            int matrixFlags = flags & (Scale | ScaleAxes | Matrix);
            switch (matrixFlags)
            {
                case 0:
                    break;
                case Scale:
                    if (!Fits(data, offset, 2)) return false;
                    xx = yy = I16(data, offset) / 16384f;
                    offset += 2;
                    break;
                case ScaleAxes:
                    if (!Fits(data, offset, 4)) return false;
                    xx = I16(data, offset) / 16384f;
                    yy = I16(data, offset + 2) / 16384f;
                    offset += 4;
                    break;
                case Matrix:
                    if (!Fits(data, offset, 8)) return false;
                    xx = I16(data, offset) / 16384f;
                    xy = I16(data, offset + 2) / 16384f;
                    yx = I16(data, offset + 4) / 16384f;
                    yy = I16(data, offset + 6) / 16384f;
                    offset += 8;
                    break;
                default:
                    return false;
            }
            int childStart = contours.Count;
            if (!ReadOutline(child, contours, ancestors, depth, ref pointsRemaining, ref glyphsRemaining)) return false;
            float dx, dy;
            if (atCoordinate)
            {
                bool transformOffset = (flags & (ScaledOffset | UnscaledOffset)) == ScaledOffset;
                dx = transformOffset ? xx * arg1 + yx * arg2 : arg1;
                dy = transformOffset ? xy * arg1 + yy * arg2 : arg2;
            }
            else
            {
                if (!FindPoint(contours, firstContour, childStart, arg1, out var parentPoint) ||
                    !FindPoint(contours, childStart, contours.Count, arg2, out var childPoint))
                    return false;
                dx = parentPoint.X - xx * childPoint.X - yx * childPoint.Y;
                dy = parentPoint.Y - xy * childPoint.X - yy * childPoint.Y;
            }
            for (int index = childStart; index < contours.Count; index++)
            {
                var points = contours[index];
                for (int point = 0; point < points.Length; point++)
                {
                    var value = points[point];
                    float x = xx * value.X + yx * value.Y + dx, y = xy * value.X + yy * value.Y + dy;
                    if (Math.Abs(x) > 16_777_216 || Math.Abs(y) > 16_777_216) return false;
                    points[point] = new(x, y, value.OnCurve);
                }
            }
            hasInstructions |= (flags & Instructions) != 0;
        } while ((flags & More) != 0);
        return !hasInstructions || Fits(data, offset, 2) && Fits(data, offset + 2, U16(data, offset));
    }

    private static bool FindPoint(List<OpenTypePoint[]> contours, int start, int end, int index, out OpenTypePoint point)
    {
        for (int contour = start; contour < end; contour++)
        {
            var points = contours[contour];
            if (index < points.Length) { point = points[index]; return true; }
            index -= points.Length;
        }
        point = default;
        return false;
    }

    /// <summary>Rebuilds the selected face as an sfnt, including its table checksums and required head adjustment.</summary>
    internal byte[] CreateStandaloneFont() => WriteStandaloneSfnt(
        TableTags.Where(tag => tag != SignatureTag).Select(tag => (tag, GetTable(tag))).ToArray(), StandaloneFontSize);

    internal int StandaloneFontSize => 12 + TableTags.Where(tag => tag != SignatureTag)
        .Sum(tag => 16 + Pad4(_tables[tag].Length));

    private byte[] WriteStandaloneSfnt((uint Tag, ReadOnlyMemory<byte> Bytes)[] parts, int length,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        int count = parts.Length;
        int offset = 12 + count * 16;
        var output = new byte[length];
        Put32(output, 0, _flavor);
        Put16(output, 4, count);
        int selector = BitOperations.Log2((uint)count);
        int searchRange = 16 << selector;
        Put16(output, 6, searchRange);
        Put16(output, 8, selector);
        Put16(output, 10, count * 16 - searchRange);
        int adjustment = -1;
        for (int index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var (tag, data) = parts[index];
            var destination = output.AsSpan(offset, data.Length);
            data.Span.CopyTo(destination);
            if (tag == HeadTag)
            {
                destination.Slice(8, 4).Clear();
                adjustment = offset + 8;
            }
            int entry = 12 + index * 16;
            Put32(output, entry, tag);
            Put32(output, entry + 4, Checksum(output.AsSpan(offset, Pad4(data.Length))));
            Put32(output, entry + 8, (uint)offset);
            Put32(output, entry + 12, (uint)data.Length);
            offset += Pad4(data.Length);
        }
        Put32(output, adjustment, unchecked(0xB1B0AFBAu - Checksum(output)));
        token.ThrowIfCancellationRequested();
        return output;
    }

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint checksum = 0;
        for (int i = 0; i < data.Length; i += 4)
            checksum = unchecked(checksum + U32(data, i));
        return checksum;
    }

    private static int Pad4(int value) => (value + 3) & ~3;
    private static bool SupportedFlavor(uint value) => value is TrueType or AppleTrueType or PostScript;
    private static bool Fits(ReadOnlySpan<byte> data, int offset, int length) =>
        offset >= 0 && length >= 0 && offset <= data.Length && length <= data.Length - offset;
    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
    private static short I16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt16BigEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
    private static int I32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32BigEndian(data[offset..]);
    private static void Put16(Span<byte> data, int offset, int value) => BinaryPrimitives.WriteUInt16BigEndian(data[offset..], (ushort)value);
    private static void Put32(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(data[offset..], value);
    private readonly record struct TableRecord(int Offset, int Length);

    private static OpenTypeFontStyle ReadStyle(ReadOnlySpan<byte> head, ReadOnlySpan<byte> os2)
    {
        ushort macStyle = U16(head, 44);
        int weight = os2.Length >= 6 && U16(os2, 4) is >= 1 and <= 1000 and var declaredWeight
            ? declaredWeight : (macStyle & 1) != 0 ? 700 : 400;
        int width = os2.Length >= 8 && U16(os2, 6) is >= 1 and <= 9 and var declaredWidth ? declaredWidth : 5;
        bool italic = (macStyle & 2) != 0 || os2.Length >= 64 && (U16(os2, 62) & 0x0201) != 0;
        ushort embedding = os2.Length >= 10 ? U16(os2, 8) : (ushort)0;
        return new(weight, width, italic, os2.Length >= 10, embedding);
    }

    private static FontNames ReadNames(ReadOnlySpan<byte> names, HashSet<string>? familyAliases = null)
    {
        if (names.Length < 6 || U16(names, 0) > 1) return default;
        int count = U16(names, 2), storage = U16(names, 4);
        if (!Fits(names, 6, count * 12) || storage < 6 + count * 12 || storage > names.Length) return default;
        var values = new string?[18];
        var priorities = new int[values.Length];
        for (int index = 0; index < count; index++)
        {
            int entry = 6 + index * 12;
            int id = U16(names, entry + 6);
            if (id is not (1 or 2 or 4 or 6 or 16 or 17 or 21)) continue;
            bool captureAlias = familyAliases is { Count: < MaxCatalogAliases } && id is 1 or 16 or 21;
            int platform = U16(names, entry), encoding = U16(names, entry + 2), language = U16(names, entry + 4);
            int priority = platform switch
            {
                3 when encoding is 0 or 1 or 10 => (language == 0x0409 ? 6 : (language & 0x3FF) == 9 ? 5 : 3),
                0 => 4, 1 when encoding == 0 => language == 0 ? 2 : 1, _ => 0
            };
            int size = U16(names, entry + 8), offset = storage + U16(names, entry + 10);
            if (priority == 0 || !captureAlias && (id == 21 || priority <= priorities[id]) ||
                size is < 1 or > 1024 || !Fits(names, offset, size) || platform != 1 && (size & 1) != 0)
                continue;
            var encoded = names.Slice(offset, size);
            if (platform == 1 && encoded.IndexOfAnyInRange((byte)128, byte.MaxValue) >= 0) continue;
            string value = (platform == 1 ? Encoding.ASCII.GetString(encoded) : Encoding.BigEndianUnicode.GetString(encoded)).Trim();
            if (value.Length == 0 || value.Any(character => char.IsControl(character) || character == '\uFFFD')) continue;
            if (captureAlias) familyAliases!.Add(value);
            if (id == 21 || priority <= priorities[id]) continue;
            priorities[id] = priority;
            values[id] = value;
        }
        return new(values[1], values[2], values[4], values[6], values[16], values[17]);
    }

    private readonly record struct FontNames(string? LegacyFamily, string? LegacySubfamily, string? FullName, string? PostScript,
        string? TypographicFamily, string? TypographicSubfamily)
    {
        internal string FamilyName => TypographicFamily ?? LegacyFamily ?? FullName ?? PostScript ?? "";
    }

    private static bool ReadCmaps(ReadOnlyMemory<byte> storage, out Cmap full, out Cmap bmp)
    {
        full = default;
        bmp = default;
        var data = storage.Span;
        int count = U16(data, 2), bestFull = 0, bestBmp = 0, validationBudget = 2_000_000;
        if (U16(data, 0) != 0 || count > 256 || !Fits(data, 4, count * 8)) return false;
        var examined = new Dictionary<int, Cmap>();
        for (int index = 0; index < count; index++)
        {
            int entry = 4 + index * 8;
            int platform = U16(data, entry), encoding = U16(data, entry + 2);
            int priority = platform switch { 3 when encoding == 10 => 3, 0 => 2, 3 when encoding == 1 => 1, _ => 0 };
            uint offset = U32(data, entry + 4);
            if (priority == 0 || offset > int.MaxValue || !Fits(data, (int)offset, 2)) continue;
            int at = (int)offset;
            if (!examined.TryGetValue(at, out var map))
            {
                map = Cmap.Read(storage[at..], ref validationBudget);
                examined.Add(at, map);
            }
            if (map.Format is 12 or 13)
            {
                int score = priority + (map.Format == 12 ? 4 : 0);
                if (score > bestFull) { full = map; bestFull = score; }
            }
            else if (map.Format is 4 or 6 or 0 && !map.Bytes.IsEmpty)
            {
                int score = priority + (map.Format == 4 ? 8 : map.Format == 6 ? 4 : 0);
                if (score > bestBmp) { bmp = map; bestBmp = score; }
            }
        }
        return bestFull != 0 || bestBmp != 0;
    }

    private readonly record struct Cmap(ReadOnlyMemory<byte> Bytes, int Format, int Entries)
    {
        internal static Cmap Read(ReadOnlyMemory<byte> storage, ref int validationBudget)
        {
            var data = storage.Span;
            int format = U16(data, 0);
            if (format is 12 or 13)
            {
                if (data.Length < 16 || U16(data, 2) != 0) return default;
                uint length = U32(data, 4), groups = U32(data, 12);
                if (length > data.Length || groups > 0x110000 || groups > validationBudget || 16L + groups * 12L > length)
                    return default;
                validationBudget -= (int)groups;
                uint last = 0;
                for (int index = 0; index < groups; index++)
                {
                    int at = 16 + index * 12;
                    uint first = U32(data, at), end = U32(data, at + 4);
                    if (first > end || end > 0x10FFFF || index != 0 && first <= last) return default;
                    last = end;
                }
                return new(storage[..(int)length], format, (int)groups);
            }
            if (data.Length < 6 || format is not (0 or 4 or 6)) return default;
            int size = U16(data, 2);
            if (size < 6 || size > data.Length) return default;
            data = data[..size];
            if (format == 0) return size >= 262 ? new(storage[..size], format, 256) : default;
            if (format == 6)
            {
                if (size < 10) return default;
                int count = U16(data, 8);
                return 10 + count * 2 <= size ? new(storage[..size], format, count) : default;
            }
            if (size < 24 || (U16(data, 6) & 1) != 0) return default;
            int segments = U16(data, 6) / 2;
            if (segments == 0 || segments > validationBudget || 16 + segments * 8 > size) return default;
            validationBudget -= segments;
            int previous = -1;
            for (int index = 0; index < segments; index++)
            {
                int last = U16(data, 14 + 2 * index);
                int first = U16(data, 16 + 2 * (segments + index));
                int cell = 16 + 2 * (3 * segments + index);
                int relative = U16(data, cell);
                if (first > last || first <= previous || relative != 0 &&
                    ((relative & 1) != 0 || !Fits(data, cell + relative, (last - first + 1) * 2)))
                    return default;
                previous = last;
            }
            return new(storage[..size], format, segments);
        }

        internal uint Lookup(int scalar)
        {
            if (Bytes.IsEmpty) return 0;
            var data = Bytes.Span;
            if (Format == 0) return scalar < 256 ? data[6 + scalar] : 0U;
            if (Format == 6)
            {
                int index = scalar - U16(data, 6);
                return (uint)index < (uint)Entries ? U16(data, 10 + index * 2) : 0U;
            }
            if (Format == 4 && scalar > 0xFFFF) return 0;
            int low = 0, high = Entries;
            while (low < high)
            {
                int middle = (low + high) / 2;
                uint last = Format == 4 ? U16(data, 14 + 2 * middle) : U32(data, 20 + middle * 12);
                if ((uint)scalar > last) low = middle + 1;
                else high = middle;
            }
            if (low == Entries) return 0;
            if (Format is 12 or 13)
            {
                int entry = 16 + low * 12;
                uint start = U32(data, entry);
                uint groupGlyph = U32(data, entry + 8);
                if ((uint)scalar < start) return 0;
                long glyph = Format == 12 ? groupGlyph + (long)scalar - start : groupGlyph;
                return glyph <= ushort.MaxValue ? (uint)glyph : 0;
            }
            int first = U16(data, 16 + 2 * (Entries + low));
            if (scalar < first) return 0;
            short delta = I16(data, 16 + 2 * (2 * Entries + low));
            int at = 16 + 2 * (3 * Entries + low);
            int offset = U16(data, at);
            if (offset == 0) return unchecked((ushort)(scalar + delta));
            int address = at + offset + (scalar - first) * 2;
            if (!Fits(data, address, 2)) return 0;
            int mapped = U16(data, address);
            return mapped == 0 ? 0u : unchecked((ushort)(mapped + delta));
        }
    }
}
