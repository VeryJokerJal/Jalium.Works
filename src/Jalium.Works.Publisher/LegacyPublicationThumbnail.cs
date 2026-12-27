using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Publisher;

internal sealed partial class LegacyPublicationReader
{
    // Read only the embedded bitmap in PIDSI_THUMBNAIL. No native clipboard, WMF playback or OLE activation.
    private RasterAsset ReadThumbnail(byte[]? summary)
    {
        if (summary is not { Length: >= 48 } || U16(summary, 0) != 0xfffe || U32(summary, 24) != 1 ||
            new Guid(summary.AsSpan(28, 16)) != new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9")) throw Bad();
        int start = U32(summary, 44);
        if (start < 48 || start > summary.Length - 8) throw Bad();
        var section = summary.AsSpan(start, U32(summary, start));
        int properties = U32(section, 4);
        if (properties is < 1 or > 256 || 8 + properties * 8 > section.Length) throw Bad();
        int found = 0;
        for (int index = 0; index < properties; index++)
        {
            if (U32(section, 8 + index * 8) != 17) continue;
            if (found != 0) throw Bad();
            found = U32(section, 12 + index * 8);
            if (found < 8 + properties * 8 || found > section.Length - 16) throw Bad();
        }
        if (found == 0 || U32(section, found) != 71) throw Bad();
        var clipboard = section.Slice(found + 8, U32(section, found + 4));
        if (I32(clipboard, 0) != -1) throw Bad();
        return U32(clipboard, 4) switch
        {
            3 => ReadWmfBitmap(clipboard[16..]),
            8 => ReadDib(clipboard[8..]),
            _ => throw Bad()
        };
    }

    private RasterAsset ReadWmfBitmap(ReadOnlySpan<byte> data)
    {
        if (data.Length < 18 || U16(data, 0) is not (1 or 2) || U16(data, 2) != 9 ||
            U32(data, 6) * 2L != data.Length) throw Bad();
        int position = 18;
        ReadOnlySpan<byte> dib = default;
        for (int index = 0; index < 512; index++)
        {
            token.ThrowIfCancellationRequested();
            int length = checked(U32(data, position) * 2);
            if (length < 6 || length > data.Length - position) throw Bad();
            var record = data.Slice(position, length);
            position += length;
            int offset = U16(record, 4) switch
            {
                0x0940 => 22, // META_DIBBITBLT
                0x0B41 => 26, // META_DIBSTRETCHBLT
                0x0F43 => 28, // META_STRETCHDIB
                0 => -1,
                _ => 0
            };
            if (offset < 0)
            {
                if (dib.IsEmpty || length != 6 || position != data.Length) throw Bad();
                return ReadDib(dib);
            }
            if (offset == 0) continue;
            if (!dib.IsEmpty || U32(record, 6) != 0x00CC0020) throw Bad();
            dib = record[offset..];
        }
        throw Bad();
    }

    private RasterAsset ReadDib(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 40 || U32(dib, 0) != 40 || U16(dib, 12) != 1 || U32(dib, 16) != 0) throw Bad();
        int width = I32(dib, 4), signedHeight = I32(dib, 8), height = Math.Abs(signedHeight);
        int bits = U16(dib, 14);
        if (width is < 1 or > 4096 || height is < 1 or > 4096 || width * height > 2_000_000 ||
            bits is not (1 or 4 or 8 or 24 or 32)) throw Bad();
        int colors = U32(dib, 32);
        if (colors == 0 && bits <= 8) colors = 1 << bits;
        if (colors > (bits <= 8 ? 1 << bits : 0)) throw Bad();
        int stride = (width * bits + 31) / 32 * 4;
        int baseOffset = 40 + colors * 4;
        if (baseOffset + stride * height > dib.Length) throw Bad();
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = baseOffset + (signedHeight < 0 ? y : height - 1 - y) * stride;
            for (int x = 0; x < width; x++)
            {
                int source = row + x * bits / 8;
                if (bits <= 8)
                {
                    int color = (dib[source] >> (8 - bits - x * bits % 8)) & ((1 << bits) - 1);
                    if (color >= colors) throw Bad();
                    source = 40 + color * 4;
                }
                int destination = (y * width + x) * 4;
                pixels[destination] = dib[source + 2];
                pixels[destination + 1] = dib[source + 1];
                pixels[destination + 2] = dib[source];
                pixels[destination + 3] = 255;
            }
        }
        return RasterAsset.Read(PngPageWriter.EncodeCompactPicture(new(width, height, pixels, false),
            8 * 1024 * 1024, token) ?? throw Bad());
    }
}
