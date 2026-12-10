using System.Globalization;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

internal static class RemotePngOptions
{
    internal static PngPageOptions Normalize(PngPageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.WorksheetSource is not null)
            throw new ArgumentException("远程 PNG 作业使用上传文档的页面设置。", nameof(options));
        PngPageWriter.ValidateOptions(options);

        var crop = options.Clip;
        if (crop is not null)
        {
            double right = crop.X + crop.Width;
            double bottom = crop.Y + crop.Height;
            if (!double.IsFinite(right) || !double.IsFinite(bottom))
                throw new ArgumentException("PNG 裁剪区域的坐标和尺寸必须为有限值。", nameof(options));

            // The worker checks actual page bounds. Use the requested crop bounds here to check geometry and pixel budgets.
            PngPageReceipt geometry;
            try { geometry = PngPageWriter.Prepare(0, options, right, bottom); }
            catch (InvalidDataException error) { throw new ArgumentException(error.Message, nameof(options), error); }
            if (geometry.PixelWidth < 1 || geometry.PixelHeight < 1)
                throw new ArgumentException("PNG 裁剪区域必须至少覆盖一个像素。", nameof(options));
            crop = crop with { X = crop.X == 0 ? 0 : crop.X, Y = crop.Y == 0 ? 0 : crop.Y };
        }

        return options with
        {
            Clip = crop,
            CalculationTime = options.CalculationTime?.ToUniversalTime(),
            CultureName = CultureInfo.GetCultureInfo(options.CultureName?.Trim() ?? "").Name
        };
    }
}
