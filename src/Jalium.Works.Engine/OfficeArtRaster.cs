namespace Jalium.Works.Engine;

internal static class OfficeArtRaster
{
    internal static RasterAsset Read(PptRecord record)
    {
        int skip = (record.Type, record.Instance) switch
        {
            (0xf01d or 0xf02a, 0x46a or 0x6e2) or (0xf01e, 0x6e0) => 17,
            (0xf01d or 0xf02a, 0x46b or 0x6e3) or (0xf01e, 0x6e1) => 33,
            _ => throw new NotSupportedException("此旧版图片使用尚未转换的位图或矢量格式。")
        };
        if (record.Data.Length <= skip) throw new InvalidDataException("旧版图片数据无效。");
        var asset = RasterAsset.Read(record.Data.Span[skip..]);
        if (asset.Format != (record.Type == 0xf01e ? RasterFormat.Png : RasterFormat.Jpeg))
            throw new InvalidDataException("旧版图片记录与图像类型不符。");
        return asset;
    }
}
