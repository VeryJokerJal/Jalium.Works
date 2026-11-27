using System.Buffers.Binary;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal static partial class RasterAssetDecoder
{
    /// <summary>Checks for an unprofiled JFIF or explicitly RGB JPEG that can be converted to sRGB channels.</summary>
    internal static bool TryGetJpegColorTransform(RasterAsset asset, out int transform)
    {
        ArgumentNullException.ThrowIfNull(asset);
        transform = 0;
        var bytes = asset.Bytes.AsSpan();
        if (asset.Format != RasterFormat.Jpeg || bytes.Length is < 4 or > MaximumEncodedBytes ||
            bytes[0] != 255 || bytes[1] != 216) return false;

        bool jfif = false, hasFrame = false, rgbIds = false, jfifIds = false, hasScan = false;
        int adobe = -1, offset = 2;
        while (offset < bytes.Length)
        {
            if (bytes[offset++] != 255) return false;
            while (offset < bytes.Length && bytes[offset] == 255) offset++;
            if (offset >= bytes.Length) return false;
            int marker = bytes[offset++];
            if (marker == 0xd9)
            {
                transform = jfif ? 1 : 0;
                return hasFrame && hasScan && (jfif ? jfifIds && adobe is -1 or 1 : adobe == 0 || adobe < 0 && rgbIds);
            }
            if (marker == 1) continue;
            if (marker is 0 or 0xd8 or >= 0xd0 and <= 0xd7 || bytes.Length - offset < 2) return false;
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
            if (length < 2 || length > bytes.Length - offset) return false;
            var body = bytes.Slice(offset + 2, length - 2);
            offset += length;
            switch (marker)
            {
                case 0xc0 or 0xc1 or 0xc2:
                    if (hasFrame || body.Length != 15 || body[0] != 8 || body[5] != 3 ||
                        BinaryPrimitives.ReadUInt16BigEndian(body[1..]) != asset.PixelHeight ||
                        BinaryPrimitives.ReadUInt16BigEndian(body[3..]) != asset.PixelWidth) return false;
                    hasFrame = true;
                    rgbIds = body[6] == 'R' && body[9] == 'G' && body[12] == 'B';
                    jfifIds = body[6] == 1 && body[9] == 2 && body[12] == 3;
                    break;
                case 0xe0:
                    if (body.Length >= 14 && body.StartsWith("JFIF\0"u8)) jfif = true;
                    break;
                // Exif, XMP, ICC, and Photoshop metadata can carry color or image interpretation settings.
                case 0xe1 or 0xe2 or 0xed: return false;
                case 0xee:
                    if (adobe >= 0 || body.Length != 12 || !body.StartsWith("Adobe"u8) || body[11] > 1) return false;
                    adobe = body[11];
                    break;
                case 0xda:
                    if (!hasFrame) return false;
                    hasScan = true;
                    offset = FindJpegMarkerAfterScan(bytes, offset);
                    break;
                case >= 0xc0 and <= 0xcf and not 0xc4:
                case 0xdc: return false;
            }
        }
        return false;
    }

    private static int FindJpegMarkerAfterScan(ReadOnlySpan<byte> bytes, int offset)
    {
        while (offset < bytes.Length)
        {
            int next = bytes[offset..].IndexOf((byte)255);
            if (next < 0) break;
            int start = offset + next;
            offset = start + 1;
            while (offset < bytes.Length && bytes[offset] == 255) offset++;
            if (offset >= bytes.Length) break;
            if (bytes[offset] is not (0 or >= 0xd0 and <= 0xd7)) return start;
            offset++;
        }
        return bytes.Length;
    }
}
