using System.Buffers.Binary;

namespace Jalium.Works.Output;

internal readonly record struct NativePdfVerticalMetrics(double AdvanceY, double OriginX, double OriginY);

internal sealed record NativePdfCidFont(NativePdfCidCMap Encoding, double DefaultWidth, Dictionary<ushort, double> Widths,
    NativePdfEmbeddedFontGeometry? Geometry, double DefaultAdvanceY, double DefaultOriginY,
    Dictionary<ushort, NativePdfVerticalMetrics>? VerticalOverrides)
{
    internal double Width(ushort cid) => Widths.GetValueOrDefault(cid, DefaultWidth);

    internal NativePdfVerticalMetrics VerticalMetrics(ushort cid) =>
        VerticalOverrides?.TryGetValue(cid, out var metrics) == true
            ? metrics : new(DefaultAdvanceY, Width(cid) / 2, DefaultOriginY);
}

internal sealed class NativePdfCidGeometry(ManagedOpenTypeFace face, byte[]? cidToGlyph, int resourceOffset)
    : NativePdfEmbeddedFontGeometry(resourceOffset)
{
    internal override NativePdfTextGlyph Place(ushort cid, string text, double width, double points, double size, NativePdfTextMatrix matrix)
    {
        if (cidToGlyph is { } map && cid * 2 >= map.Length) throw NativePdfStructure.Invalid();
        ushort glyph = cidToGlyph is { } numbers ? BinaryPrimitives.ReadUInt16BigEndian(numbers.AsSpan(cid * 2, 2)) : cid;
        return NativePdfTextFontGeometry.PlaceGlyph(face, glyph, text, width, points, size, matrix, ResourceOffset);
    }
}

internal sealed partial class NativePdfStructure
{
    private NativePdfCidFont ReadCidFont(Dictionary<string, NativePdfValueRange> descendant, NativePdfCidCMap encoding,
        bool withGeometry, int resourceOffset, bool cff)
    {
        double defaultWidth = descendant.TryGetValue("DW", out var width) ? ReadCidDefaultWidth(width) : 1000;
        var widths = new Dictionary<ushort, double>();
        if (descendant.TryGetValue("W", out var value))
        {
            var cursor = Cursor(value.Start, value.End);
            bool indirect = cursor.Next != '[';
            if (indirect) cursor = OpenEntry(GetEntry(ReadReference(value)));
            cursor.OpenArray();
            while (!cursor.TryCloseArray())
            {
                int first = ReadCid(ref cursor);
                if (cursor.Next == '[')
                {
                    cursor.OpenArray();
                    int code = first;
                    do
                    {
                        if (code > ushort.MaxValue) throw Invalid();
                        AddWidth(code++, ReadCidWidth(ref cursor));
                    }
                    while (!cursor.TryCloseArray());
                }
                else
                {
                    int last = ReadCid(ref cursor);
                    if (last < first) throw Invalid();
                    double assigned = ReadCidWidth(ref cursor);
                    for (int code = first; code <= last; code++)
                    {
                        _budget.Read();
                        AddWidth(code, assigned);
                    }
                }
            }
            if (indirect && !cursor.TryKeyword("endobj"u8) || !cursor.AtEnd) throw Invalid();
        }

        var (advanceY, originY, verticalOverrides) = ReadCidVerticalMetrics(descendant, encoding.IsVertical);
        var geometry = withGeometry ? ReadCidGeometry(descendant, resourceOffset, cff) : null;
        return new(encoding, defaultWidth, widths, geometry, advanceY, originY, verticalOverrides);

        void AddWidth(int code, double assigned)
        {
            if (!widths.TryAdd((ushort)code, assigned)) throw Invalid();
        }
    }

    private (double AdvanceY, double OriginY, Dictionary<ushort, NativePdfVerticalMetrics>? Overrides)
        ReadCidVerticalMetrics(Dictionary<string, NativePdfValueRange> descendant, bool vertical)
    {
        const double defaultAdvanceY = -1000, defaultOriginY = 880;
        double advanceY = defaultAdvanceY, originY = defaultOriginY;
        if (!vertical) return (advanceY, originY, null);
        if (descendant.TryGetValue("DW2", out var defaults))
        {
            var cursor = OpenPageValue(defaults, out bool indirect);
            cursor.OpenArray();
            originY = ReadCidVerticalComponent(ref cursor);
            advanceY = ReadCidVerticalComponent(ref cursor);
            if (!cursor.TryCloseArray()) throw Invalid();
            FinishPageValue(ref cursor, indirect);
        }

        if (!descendant.TryGetValue("W2", out var entries)) return (advanceY, originY, null);
        var metrics = new Dictionary<ushort, NativePdfVerticalMetrics>();
        var array = OpenPageValue(entries, out bool indirectArray);
        array.OpenArray();
        while (!array.TryCloseArray())
        {
            int first = ReadCid(ref array);
            if (array.Next == '[')
            {
                array.OpenArray();
                int code = first;
                do
                {
                    if (code > ushort.MaxValue) throw Invalid();
                    Add(code++, ReadCidVerticalOverride(ref array));
                }
                while (!array.TryCloseArray());
            }
            else
            {
                int last = ReadCid(ref array);
                if (last < first) throw Invalid();
                var shared = ReadCidVerticalOverride(ref array);
                for (int code = first; code <= last; code++)
                {
                    _budget.Read();
                    Add(code, shared);
                }
            }
        }
        FinishPageValue(ref array, indirectArray);
        return (advanceY, originY, metrics);

        void Add(int code, NativePdfVerticalMetrics value)
        {
            if (!metrics.TryAdd((ushort)code, value)) throw Invalid();
        }
    }

    private static NativePdfVerticalMetrics ReadCidVerticalOverride(ref NativePdfStructureCursor cursor) =>
        new(ReadCidVerticalComponent(ref cursor), ReadCidVerticalComponent(ref cursor), ReadCidVerticalComponent(ref cursor));

    private static double ReadCidVerticalComponent(ref NativePdfStructureCursor cursor)
    {
        double number = cursor.ReadReal();
        return number is >= -10_000 and <= 10_000 ? number : throw Invalid();
    }

    private double ReadCidDefaultWidth(NativePdfValueRange value)
    {
        var cursor = Cursor(value.Start, value.End);
        double width = ReadCidWidth(ref cursor);
        return cursor.AtEnd ? width : throw Invalid();
    }

    private NativePdfEmbeddedFontGeometry ReadCidGeometry(Dictionary<string, NativePdfValueRange> descendant, int resourceOffset, bool cff)
    {
        var descriptor = ReadDictionary(Required(descendant, "FontDescriptor"));
        if (cff)
        {
            if (descendant.ContainsKey("CIDToGIDMap")) throw Invalid();
            return new NativePdfCffGeometry(ReadTextCffFont(descriptor, cidKeyed: true), null, resourceOffset);
        }
        var face = ReadTextTrueTypeFace(descriptor, byGlyphId: true);
        byte[]? glyphs = null;
        if (descendant.TryGetValue("CIDToGIDMap", out var mapping))
        {
            var cursor = Cursor(mapping.Start, mapping.End);
            if (cursor.Next == '/')
            {
                if (cursor.ReadName() != "Identity" || !cursor.AtEnd) throw Invalid();
            }
            else
            {
                glyphs = ReadFontStream(mapping);
                if (glyphs.Length is < 2 or > 131_072 || (glyphs.Length & 1) != 0) throw Invalid();
            }
        }
        return new NativePdfCidGeometry(face, glyphs, resourceOffset);
    }

    private static double ReadCidWidth(ref NativePdfStructureCursor cursor)
    {
        double width = cursor.ReadReal();
        return width is >= 0 and <= 10_000 ? width : throw Invalid();
    }

    private static int ReadCid(ref NativePdfStructureCursor cursor)
    {
        int code = cursor.ReadUnsigned();
        return code <= ushort.MaxValue ? code : throw Invalid();
    }
}
