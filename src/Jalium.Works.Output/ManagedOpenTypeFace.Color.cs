namespace Jalium.Works.Output;

internal readonly record struct OpenTypeColorLayer(ushort Id, uint Color);

internal sealed partial class ManagedOpenTypeFace
{
    internal OpenTypeColorLayer[]? ReadColorLayers(ushort glyph, uint foreground)
    {
        var colr = GetTable(0x434F4C52).Span;
        if (colr.Length < 14 || U16(colr, 0) > 1) return null;
        int count = U16(colr, 2), layerCount = U16(colr, 12);
        uint bases = U32(colr, 4), layers = U32(colr, 8);
        if (count == 0 || bases < 14 || layers < 14 || bases + count * 6L > colr.Length ||
            layers + layerCount * 4L > colr.Length) return null;

        int low = 0, high = count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            int offset = (int)bases + middle * 6;
            ushort id = U16(colr, offset);
            if (glyph == id)
                return ReadPalette(colr, (int)layers, layerCount, U16(colr, offset + 2), U16(colr, offset + 4), foreground);
            if (glyph < id) high = middle;
            else low = middle + 1;
        }
        return null;
    }

    private OpenTypeColorLayer[]? ReadPalette(ReadOnlySpan<byte> colr, int layerOffset, int layers, int first, int count,
        uint foreground)
    {
        const int MaximumLayers = 128;
        var palette = GetTable(0x4350414C).Span;
        if (count is < 1 or > MaximumLayers || first + count > layers || palette.Length < 14 || U16(palette, 0) > 1 ||
            U16(palette, 4) == 0) return null;
        int entries = U16(palette, 2), colors = U16(palette, 6), firstColor = U16(palette, 12);
        uint colorOffset = U32(palette, 8);
        if (entries == 0 || firstColor + entries > colors || colorOffset + colors * 4L > palette.Length) return null;

        var result = new OpenTypeColorLayer[count];
        for (int index = 0; index < count; index++)
        {
            int at = layerOffset + (first + index) * 4;
            ushort id = U16(colr, at), entry = U16(colr, at + 2);
            if (id >= GlyphCount || entry >= entries && entry != 0xffff) return null;
            uint color = foreground;
            if (entry != 0xffff)
            {
                int record = (int)colorOffset + (firstColor + entry) * 4;
                byte alpha = (byte)((palette[record + 3] * (foreground >> 24) + 127) / 255);
                color = FixedPageColor.Rgb(palette[record + 2], palette[record + 1], palette[record], alpha);
            }
            result[index] = new(id, color);
        }
        return result;
    }
}
