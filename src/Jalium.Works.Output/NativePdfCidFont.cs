using System.Buffers.Binary;

namespace Jalium.Works.Output;

internal sealed record NativePdfCidFont(NativePdfCidCMap Encoding, double DefaultWidth, Dictionary<ushort, double> Widths,
    NativePdfEmbeddedFontGeometry? Geometry)
{
    internal double Width(ushort cid) => Widths.GetValueOrDefault(cid, DefaultWidth);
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

        var geometry = withGeometry ? ReadCidGeometry(descendant, resourceOffset, cff) : null;
        return new(encoding, defaultWidth, widths, geometry);

        void AddWidth(int code, double assigned)
        {
            if (!widths.TryAdd((ushort)code, assigned)) throw Invalid();
        }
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
