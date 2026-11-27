using System.Collections.Immutable;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk;

/// <summary>An embedded clipboard picture with its original encoded image and optional object formatting.</summary>
public sealed record WorksClipboardImage(RasterAsset Asset, string AlternateText = "", ImageCrop? Crop = null, double Rotation = 0);

public static partial class WorksClipboard
{
    public const string ImageFormat = "Jalium Works Image 1";
    public const int MaximumImagesPerPaste = 16;
    internal const int MaximumImagePixels = 20_000_000;
    private const int MaximumImageClipboardBytes = 24 * 1024 * 1024;

    public static WorksClipboardImage ReadImage(ReadOnlySpan<byte> bytes, string alternateText = "")
    {
        var image = new WorksClipboardImage(RasterAsset.Read(bytes), alternateText);
        ValidateImage(image);
        return image;
    }

    public static async Task<WorksClipboardImage> OpenImageAsync(string path, CancellationToken cancellationToken = default)
    {
        var asset = await RasterAsset.OpenAsync(path, cancellationToken).ConfigureAwait(false);
        var result = new WorksClipboardImage(asset, Path.GetFileNameWithoutExtension(path));
        ValidateImage(result);
        return result;
    }

    /// <summary>Encodes straight-alpha BGRA rows as a portable PNG. Stride may include row padding.</summary>
    public static WorksClipboardImage ReadBgra32(ReadOnlySpan<byte> bytes, int width, int height, int stride, string alternateText = "")
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaximumImagePixels ||
            stride < 4L * width || (long)(height - 1) * stride + 4L * width > bytes.Length)
            throw new ArgumentException("剪贴板位图的尺寸或行步长无效。", nameof(bytes));
        var rgba = GC.AllocateUninitializedArray<byte>(width * height * 4);
        int rowLength = width * 4;
        for (int row = 0; row < height; row++)
        {
            var source = bytes.Slice(row * stride, rowLength);
            var target = rgba.AsSpan(row * rowLength, rowLength);
            for (int index = 0; index < rowLength; index += 4)
            {
                target[index] = source[index + 2];
                target[index + 1] = source[index + 1];
                target[index + 2] = source[index];
                target[index + 3] = source[index + 3];
            }
        }
        return ReadImage(PngPageWriter.EncodeRgba(width, height, rgba), alternateText);
    }

    public static byte[] EncodeImage(WorksClipboardImage image)
    {
        ValidateImage(image);
        var data = JsonSerializer.SerializeToUtf8Bytes(image, WorksClipboardJson.Default.WorksClipboardImage);
        if (data.Length > MaximumImageClipboardBytes) throw InvalidImage();
        return data;
    }

    public static WorksClipboardImage DecodeImage(ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > MaximumImageClipboardBytes) throw InvalidImage();
        WorksClipboardImage image;
        try { image = JsonSerializer.Deserialize(data, WorksClipboardJson.Default.WorksClipboardImage) ?? throw InvalidImage(); }
        catch (JsonException error) { throw new InvalidDataException("图片剪贴板格式无效。", error); }
        ValidateImage(image);
        return image;
    }

    internal static void ValidateImages(ImmutableArray<WorksClipboardImage> images)
    {
        if (images.IsDefaultOrEmpty || images.Length > MaximumImagesPerPaste)
            throw new ArgumentException("一次可粘贴 1 至 16 张图片。", nameof(images));
        long length = 0;
        foreach (var image in images)
        {
            ValidateImage(image);
            length += image.Asset.Bytes.Length;
            if (length > 64 * 1024 * 1024) throw InvalidImage();
        }
    }

    internal static (double Width, double Height, double RotatedWidth, double RotatedHeight) FitImage(
        WorksClipboardImage image, double unitsPerPixel, double maximumWidth, double maximumHeight)
    {
        double width = unitsPerPixel * image.Asset.PixelWidth;
        double height = unitsPerPixel * image.Asset.PixelHeight;
        double angle = image.Rotation * Math.PI / 180;
        double cosine = Math.Abs(Math.Cos(angle)), sine = Math.Abs(Math.Sin(angle));
        double rotatedWidth = width * cosine + height * sine, rotatedHeight = width * sine + height * cosine;
        double scale = Math.Min(1, Math.Min(maximumWidth / rotatedWidth, maximumHeight / rotatedHeight));
        return (width * scale, height * scale, rotatedWidth * scale, rotatedHeight * scale);
    }

    private static void ValidateImage(WorksClipboardImage? image)
    {
        if (image?.Asset is not { } asset || !ValidText(image.AlternateText, 2048) || image.Crop is { IsValid: false } ||
            !double.IsFinite(image.Rotation) || image.Rotation is < -360 or > 360) throw InvalidImage();
        asset.Validate();
    }

    private static InvalidDataException InvalidImage() => new("剪贴板图片的格式、尺寸或资源超出支持范围。");
}
