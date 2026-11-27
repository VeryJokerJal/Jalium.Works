using Jalium.Works.Engine;

namespace Jalium.Works.Output;

/// <summary>A top-down row-major buffer of straight-alpha RGBA8 pixels.</summary>
internal sealed record DecodedRaster(int Width, int Height, byte[] Pixels, bool HasAlpha);

internal static partial class RasterAssetDecoder
{
    private const int MaximumEncodedBytes = 16 * 1024 * 1024;
    private const int MaximumPixels = 20_000_000;

    internal static DecodedRaster Decode(RasterAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.Bytes.IsDefaultOrEmpty || asset.Bytes.Length > MaximumEncodedBytes)
            throw new InvalidDataException("图片内容为空或超出 16 MiB 解码预算。");
        EnsureDimensions(asset.PixelWidth, asset.PixelHeight);
        return asset.Format switch
        {
            RasterFormat.Png => DecodePng(asset.Bytes.AsSpan(), asset.PixelWidth, asset.PixelHeight),
            RasterFormat.Jpeg => DecodeJpeg(asset.Bytes.AsSpan(), asset.PixelWidth, asset.PixelHeight),
            _ => throw new NotSupportedException("固定页面支持 PNG 和 JPEG 图片。")
        };
    }

    private static void EnsureDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaximumPixels)
            throw new InvalidDataException("图片尺寸超出 2,000 万像素的解码预算。");
    }
}
