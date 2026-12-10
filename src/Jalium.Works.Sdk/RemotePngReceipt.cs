using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

internal static class RemotePngReceipt
{
    internal static void Validate(PngPageOptions expected, PngPageReceipt receipt)
    {
        if (receipt.Revision < 0 || receipt.Region is not { } region ||
            receipt.PixelWidth <= 0 || receipt.PixelHeight <= 0 ||
            (expected.Clip is { } clip ? region != clip : region.X != 0 || region.Y != 0))
            throw new InvalidDataException("PNG 回执中的页面区域无效。");

        PngPageReceipt calculated;
        try
        {
            double right = region.X + region.Width, bottom = region.Y + region.Height;
            if (!double.IsFinite(right) || !double.IsFinite(bottom))
                throw new ArgumentException("PNG 回执中的裁剪坐标无效。");
            calculated = PngPageWriter.Prepare(receipt.Revision, expected with { Clip = region }, right, bottom);
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException("PNG 回执中的页面区域无效。", error);
        }
        if (calculated != receipt)
            throw new InvalidDataException("PNG 回执与请求的页面、分辨率或背景不符。");
    }
}
