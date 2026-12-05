using System.Buffers.Binary;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private static bool TryReadClip(string value, RasterAsset asset, out ImageCrop? crop)
    {
        crop = null;
        value = value.Trim();
        if (!value.StartsWith("rect(", StringComparison.Ordinal) || !value.EndsWith(')') || value.Length > 256) return false;
        var edges = value[5..^1].Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries);
        if (edges.Length != 4) return false;
        var (width, height) = OriginalPictureSize(asset);
        var result = new ImageCrop(Edge(3) / width, Edge(0) / height, Edge(1) / width, Edge(2) / height);
        if (!result.IsValid) return false;
        if (result.Left != 0 || result.Top != 0 || result.Right != 0 || result.Bottom != 0) crop = result;
        return true;

        double Edge(int index) => edges[index] == "auto" ? 0 : Length(edges[index]);
    }

    private static string WriteClip(ImageCrop crop, RasterAsset asset)
    {
        var (width, height) = OriginalPictureSize(asset);
        return $"rect({Point(crop.Top * height)}, {Point(crop.Right * width)}, {Point(crop.Bottom * height)}, {Point(crop.Left * width)})";
    }

    private static (double Width, double Height) OriginalPictureSize(RasterAsset asset)
    {
        const double pointPerPixel = .75;
        var data = asset.Bytes.AsSpan();
        if (asset.Format == RasterFormat.Png)
        {
            int offset = 8;
            while (data.Length - offset >= 12)
            {
                uint length = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
                if (length > data.Length - offset - 12) break;
                var name = data.Slice(offset + 4, 4);
                if (name.SequenceEqual("IDAT"u8)) break;
                if (name.SequenceEqual("pHYs"u8) && length == 9)
                {
                    var density = data.Slice(offset + 8, 9);
                    uint x = BinaryPrimitives.ReadUInt32BigEndian(density), y = BinaryPrimitives.ReadUInt32BigEndian(density[4..]);
                    if (density[8] == 1 && x > 0 && y > 0)
                        return (asset.PixelWidth * 72d / (.0254 * x), asset.PixelHeight * 72d / (.0254 * y));
                    break;
                }
                offset += (int)length + 12;
            }
        }
        else
        {
            int offset = 2;
            while (offset < data.Length && data[offset++] == 0xff)
            {
                while (offset < data.Length && data[offset] == 0xff) offset++;
                if (data.Length - offset < 3) break;
                byte code = data[offset++];
                if (code is 0xDA or 0xD9) break;
                if (code is >= 0xD0 and <= 0xD7 or 0x01) continue;
                int length = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
                if (length < 2 || length > data.Length - offset) break;
                if (code == 0xE0 && length >= 16 && data.Slice(offset + 2, 5).SequenceEqual("JFIF\0"u8))
                {
                    byte unit = data[offset + 9];
                    int x = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 10)..]);
                    int y = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 12)..]);
                    double points = unit == 1 ? 72 : 72 / 2.54;
                    if (unit is 1 or 2 && x > 0 && y > 0)
                        return (asset.PixelWidth * points / x, asset.PixelHeight * points / y);
                }
                offset += length;
            }
        }
        return (asset.PixelWidth * pointPerPixel, asset.PixelHeight * pointPerPixel);
    }
}
