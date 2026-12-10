using System.Security.Cryptography;
using System.Text.Json;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

internal static class RemotePngReceipt
{
    internal static void ValidateEnvironment(PngPageOptions expected, DateTimeOffset effectiveTime, PngRenderEnvironment environment,
        PngPageReceipt? receipt = null)
    {
        if (environment.Settings is not { } settings ||
            !settings.CalculationTime.EqualsExact(effectiveTime.ToUniversalTime()) ||
            settings.TimeZoneId != TimeZoneInfo.Utc.Id || settings.CultureName != (expected.CultureName ?? "") ||
            settings.WorksheetSource != expected.WorksheetSource ||
            environment.LayoutVersion is not { Length: > 0 and <= 128 } ||
            environment.RendererVersion is not { Length: > 0 and <= 128 } ||
            environment.RuntimeIdentifier is not { Length: > 0 and <= 128 } ||
            !double.IsFinite(environment.PageWidth) || environment.PageWidth <= 0 ||
            !double.IsFinite(environment.PageHeight) || environment.PageHeight <= 0 ||
            !IsDigest(environment.PixelSha256) || !IsDigest(environment.FontManifestSha256) ||
            environment.Fonts.IsDefault || environment.Fonts.Length > 256)
            throw new InvalidDataException("PNG 渲染环境与作业设置不一致。");

        foreach (var font in environment.Fonts)
        {
            if (font is null || !Enum.IsDefined(font.Source) ||
                font.ResolvedFamily is not { Length: > 0 and <= 128 } ||
                font.RequestedFamily is { Length: > 128 } || font.ResolvedPostScriptName is { Length: > 128 } ||
                font.MissingCodePoints.IsDefault || font.MissingCodePoints.Length > 32)
                throw new InvalidDataException("PNG 字体清单无效。");

            if (font.Fingerprint is { } fingerprint)
            {
                if (!IsDigest(fingerprint.Sha256) || !Enum.IsDefined(fingerprint.Kind) || fingerprint.CollectionIndex is < 0)
                    throw new InvalidDataException("PNG 字体指纹无效。");
            }
            else if (environment.FontManifestComplete)
                throw new InvalidDataException("PNG 完整字体清单缺少文件指纹。");
        }

        var manifest = JsonSerializer.SerializeToUtf8Bytes(environment.Fonts, FixedPageEnvironmentJson.Default.FontManifest);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(manifest)), environment.FontManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("PNG 字体清单摘要无效。");

        if (receipt is null) return;
        try
        {
            var calculated = PngPageWriter.Prepare(receipt.Revision, expected, environment.PageWidth, environment.PageHeight);
            if (calculated != receipt)
                throw new InvalidDataException("PNG 渲染环境的页幅与图像回执不符。");
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException("PNG 渲染环境的页面区域无效。", error);
        }
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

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
