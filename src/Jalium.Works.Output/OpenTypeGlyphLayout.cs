using System.Buffers.Binary;

namespace Jalium.Works.Output;

internal readonly struct OpenTypeLayoutData(ReadOnlyMemory<byte> bytes)
{
    internal bool IsEmpty => bytes.IsEmpty;
    internal ushort Word(int offset) => BinaryPrimitives.ReadUInt16BigEndian(At(offset, 2));
    internal short SignedWord(int offset) => BinaryPrimitives.ReadInt16BigEndian(At(offset, 2));
    internal uint Long(int offset) => BinaryPrimitives.ReadUInt32BigEndian(At(offset, 4));

    internal void Require(int offset, int size) => _ = At(offset, size);

    internal int Offset(int origin, int field, bool optional = false) =>
        ResolveOffset(origin, Word(field), optional);

    internal int LongOffset(int origin, int field, bool optional = false) =>
        ResolveOffset(origin, Long(field), optional);

    private int ResolveOffset(int origin, uint displacement, bool optional)
    {
        if (displacement == 0 && optional) return -1;
        long target = (long)origin + displacement;
        if (displacement == 0 || target > bytes.Length - 2) throw Invalid();
        return (int)target;
    }

    private ReadOnlySpan<byte> At(int offset, int size)
    {
        if (offset < 0 || size < 0 || offset > bytes.Length || size > bytes.Length - offset) throw Invalid();
        return bytes.Span.Slice(offset, size);
    }

    internal int Coverage(int coverage, ushort glyph)
    {
        int format = Word(coverage), count = Word(coverage + 2);
        int start = coverage + 4;
        switch (format)
        {
            case 1:
                Require(start, count * 2);
                int index = LowerBound(start, count, 2, glyph);
                return index < count && Word(start + index * 2) == glyph ? index : -1;
            case 2:
                Require(start, count * 6);
                int range = LowerBound(start + 2, count, 6, glyph);
                int row = start + range * 6;
                return range < count && glyph >= Word(row) ? Word(row + 4) + glyph - Word(row) : -1;
            default:
                throw Invalid();
        }
    }

    internal int GlyphClass(int definition, ushort glyph)
    {
        if (definition < 0) return 0;
        switch (Word(definition))
        {
            case 1:
                int first = Word(definition + 2), length = Word(definition + 4);
                Require(definition + 6, 2 * length);
                int offset = glyph - first;
                return (uint)offset < (uint)length ? Word(definition + 6 + 2 * offset) : 0;
            case 2:
                int count = Word(definition + 2), start = definition + 4;
                Require(start, count * 6);
                int range = LowerBound(start + 2, count, 6, glyph);
                int row = start + range * 6;
                return range < count && glyph >= Word(row) ? Word(row + 4) : 0;
            default:
                throw Invalid();
        }
    }

    private int LowerBound(int start, int count, int stride, ushort glyph)
    {
        int low = 0, high = count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (Word(start + mid * stride) < glyph) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    internal static InvalidDataException Invalid() => new("Invalid or unsupported OpenType layout data.");
}

internal sealed class OpenTypeGlyphLayout
{
    private const int MaximumLookupCount = 4096;
    private const int MaximumFeatureCount = 1024;
    private readonly int _lookupList;
    private readonly int _lookupCount;
    private readonly Dictionary<uint, int[]> _features = [];
    private readonly int[] _required = [];

    internal OpenTypeGlyphLayout(ReadOnlyMemory<byte> bytes, uint script, bool positioning, uint alternateScript = 0)
    {
        Data = new(bytes);
        Positioning = positioning;
        if (Data.IsEmpty) return;
        if (Data.Word(0) != 1 || Data.Word(2) > 1) throw OpenTypeLayoutData.Invalid();
        int scripts = Data.Offset(0, 4);
        int featureList = Data.Offset(0, 6);
        _lookupList = Data.Offset(0, 8);
        _lookupCount = Data.Word(_lookupList);
        if (_lookupCount > MaximumLookupCount) throw OpenTypeLayoutData.Invalid();
        Data.Require(_lookupList + 2, 2 * _lookupCount);
        int selected = FindScript(scripts, script);
        if (selected < 0 && alternateScript != 0) selected = FindScript(scripts, script = alternateScript);
        if (selected < 0 && script != 0x44464C54) selected = FindScript(scripts, script = 0x44464C54); // DFLT
        if (selected < 0 || Data.Offset(selected, selected, optional: true) is not (>= 0 and var language)) return;
        Script = script;

        int featureCount = Data.Word(featureList);
        if (featureCount > MaximumFeatureCount) throw OpenTypeLayoutData.Invalid();
        Data.Require(featureList + 2, featureCount * 6);
        int required = Data.Word(language + 2), count = Data.Word(language + 4);
        if (count > featureCount) throw OpenTypeLayoutData.Invalid();
        Data.Require(language + 6, 2 * count);
        int remaining = MaximumLookupCount * 2;
        if (required != ushort.MaxValue)
            _required = ReadFeature(featureList, featureCount, required, ref remaining).Lookups;
        for (int index = 0; index < count; index++)
        {
            var feature = ReadFeature(featureList, featureCount, Data.Word(language + 6 + 2 * index), ref remaining);
            if (_features.TryGetValue(feature.Tag, out var earlier))
                _features[feature.Tag] = [.. earlier, .. feature.Lookups];
            else _features.Add(feature.Tag, feature.Lookups);
        }
    }

    internal OpenTypeLayoutData Data { get; }
    internal bool Positioning { get; }
    internal uint Script { get; }
    internal bool HasFeature(uint tag) => _features.TryGetValue(tag, out var lookups) && lookups.Length > 0;

    internal int[] Lookups(ReadOnlySpan<uint> tags, bool required)
    {
        var selected = new SortedSet<int>();
        if (required) selected.UnionWith(_required);
        foreach (uint tag in tags)
            if (_features.TryGetValue(tag, out var lookups)) selected.UnionWith(lookups);
        return [.. selected];
    }

    internal int Lookup(int index)
    {
        if ((uint)index >= (uint)_lookupCount) throw OpenTypeLayoutData.Invalid();
        return Data.Offset(_lookupList, _lookupList + 2 + 2 * index);
    }

    private int FindScript(int list, uint tag)
    {
        int count = Data.Word(list);
        Data.Require(list + 2, 6 * count);
        for (int index = 0; index < count; index++)
        {
            int record = list + 2 + 6 * index;
            if (Data.Long(record) == tag) return Data.Offset(list, record + 4);
        }
        return -1;
    }

    private (uint Tag, int[] Lookups) ReadFeature(int list, int count, int index, ref int remaining)
    {
        if ((uint)index >= (uint)count) throw OpenTypeLayoutData.Invalid();
        int record = list + 2 + 6 * index;
        int feature = Data.Offset(list, record + 4);
        int lookupCount = Data.Word(feature + 2);
        if (lookupCount > remaining) throw OpenTypeLayoutData.Invalid();
        remaining -= lookupCount;
        Data.Require(feature + 4, 2 * lookupCount);
        var lookups = new int[lookupCount];
        for (int item = 0; item < lookupCount; item++)
        {
            int lookup = Data.Word(feature + 4 + 2 * item);
            if (lookup >= _lookupCount) throw OpenTypeLayoutData.Invalid();
            lookups[item] = lookup;
        }
        return (Data.Long(record), lookups);
    }
}
