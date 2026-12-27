using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal static class RasterPictureCompression
{
    internal static RasterAsset? Encode(RasterAsset original, int width, int height, int byteLimit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool png = original.Format == RasterFormat.Png;
        if (png && !RasterAssetDecoder.CanDecodePngAsSrgb(original, forCompression: true))
            throw new NotSupportedException("这张 PNG 的颜色配置、方向或动画需要使用原图。");
        if (png && original.Bytes[24] == 16 && width == original.PixelWidth && height == original.PixelHeight)
            return null;

        var input = RasterAssetDecoder.Decode(original);
        var picture = Resize(input, width, height, token);
        byte[]? encoded = png
            ? PngPageWriter.EncodeCompactPicture(picture, byteLimit, token)
            : ManagedJpegPicture.Encode(picture, original.Bytes.AsSpan(), byteLimit, token);
        return encoded is null ? null : RasterAsset.Read(encoded);
    }

    internal static DecodedRaster Resize(DecodedRaster image, int width, int height, CancellationToken token)
    {
        if (width == image.Width && height == image.Height) return image;
        byte[] output = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        double columnScale = (double)image.Width / width, rowScale = (double)image.Height / height;
        double area = columnScale * rowScale;
        for (int row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            double top = row * rowScale, bottom = Math.Min(image.Height, (row + 1) * rowScale);
            for (int column = 0; column < width; column++)
            {
                double left = column * columnScale, right = Math.Min(image.Width, (column + 1) * columnScale);
                double alpha = 0, red = 0, green = 0, blue = 0;
                for (int y = (int)top; y < bottom; y++)
                {
                    double vertical = Math.Min(y + 1, bottom) - Math.Max(y, top);
                    for (int x = (int)left; x < right; x++)
                    {
                        int offset = (y * image.Width + x) * 4;
                        double weight = vertical * (Math.Min(x + 1, right) - Math.Max(x, left)) * image.Pixels[offset + 3];
                        alpha += weight;
                        red += image.Pixels[offset] * weight;
                        green += image.Pixels[offset + 1] * weight;
                        blue += image.Pixels[offset + 2] * weight;
                    }
                }
                int pixel = (row * width + column) * 4;
                byte coverage = Channel(alpha / area);
                output[pixel] = coverage == 0 ? (byte)0 : Channel(red / alpha);
                output[pixel + 1] = coverage == 0 ? (byte)0 : Channel(green / alpha);
                output[pixel + 2] = coverage == 0 ? (byte)0 : Channel(blue / alpha);
                output[pixel + 3] = coverage;
            }
        }
        return new(width, height, output, image.HasAlpha);
    }

    private static byte Channel(double value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);
}
