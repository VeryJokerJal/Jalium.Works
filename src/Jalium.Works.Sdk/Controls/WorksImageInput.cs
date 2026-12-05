using System.Collections.Immutable;
using System.Collections.Specialized;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk.UI;

/// <summary>Owns the data required after an OLE drop event returns.</summary>
internal sealed record WorksImageInput(ImmutableArray<WorksClipboardImage> Images, ImmutableArray<string> Paths)
{
    internal async Task<ImmutableArray<WorksClipboardImage>> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (!Images.IsDefaultOrEmpty) return Images;
        var result = ImmutableArray.CreateBuilder<WorksClipboardImage>(Paths.Length);
        long totalBytes = 0;
        foreach (var path in Paths)
        {
            var image = await WorksClipboard.OpenImageAsync(path, cancellationToken).ConfigureAwait(false);
            totalBytes += image.Asset.Bytes.Length;
            if (totalBytes > RasterAsset.MaximumTotalBytes)
                throw new InvalidDataException("所选图片合计超出 64 MB。");
            result.Add(image);
        }
        return result.MoveToImmutable();
    }
}

internal static partial class WorksClipboardHost
{
    private const string Png = "PNG";
    private const string Jpeg = "JFIF";

    internal static bool HasRichOrImageClipboard() => Clipboard.GetDataObject() is { } data &&
        (HasRichText(data) || HasBitmap(data) || FilePaths(data) is { IsEmpty: false } paths && paths.All(IsRasterPath));

    internal static void CopyImage(WorksClipboardImage image)
    {
        byte[] original = image.Asset.Bytes.ToArray();
        bool windows = OperatingSystem.IsWindows();
        bool png = image.Asset.Format == RasterFormat.Png;
        string format = windows ? (png ? Png : Jpeg) : (png ? "image/png" : "image/jpeg");
        var data = new DataObject();
        data.SetData(WorksClipboard.ImageFormat, WorksClipboard.EncodeImage(image), autoConvert: false);
        data.SetData(format, original, autoConvert: false);
        using var bitmap = windows ? BitmapImage.FromBytes(original) : null;
        if (bitmap is not null)
            data.SetData(DataFormats.Bitmap, bitmap, autoConvert: false);
        Clipboard.SetDataObject(data, copy: true);
    }

    internal static ImmutableArray<string> FilePaths(IDataObject data) => data.GetData(DataFormats.FileDrop, autoConvert: false) switch
    {
        string[] files => files.ToImmutableArray(),
        StringCollection files => files.Cast<string>().ToImmutableArray(),
        _ => []
    };

    internal static bool IsRasterPath(string path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg";

    internal static bool ImageDropAvailable(DragEventArgs e)
    {
        if ((e.AllowedEffects & DragDropEffects.Copy) == 0) return false;
        if (e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false))
        {
            var paths = FilePaths(e.Data);
            return !paths.IsEmpty && paths.All(IsRasterPath);
        }
        return HasBitmap(e.Data);
    }

    private static bool HasBitmap(IDataObject data) => data.GetDataPresent(WorksClipboard.ImageFormat, autoConvert: false) ||
        data.GetDataPresent(Png, autoConvert: false) || data.GetDataPresent("image/png", autoConvert: false) ||
        data.GetDataPresent(Jpeg, autoConvert: false) || data.GetDataPresent("image/jpeg", autoConvert: false) ||
        data.GetDataPresent(DataFormats.Bitmap);

    internal static void AcceptPasteDrop(DragEventArgs e, string description)
    {
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        e.SetDropDescription(DropImageType.Copy, description, null);
    }

    internal static Point DropPoint(DragEventArgs e, UIElement target)
    {
        // Jalium's native drop event stores the cursor in window-client coordinates.
        return Window.GetWindow(target) is { } window ? window.TranslatePoint(e.GetPosition(null), target) : e.GetPosition(target);
    }

    internal static WorksImageInput? ReadImages(IDataObject data, bool preferPlainText = false)
    {
        if (data.GetDataPresent(WorksClipboard.ImageFormat, autoConvert: false))
        {
            var packed = data.GetData(WorksClipboard.ImageFormat, autoConvert: false) as byte[]
                ?? throw new InvalidDataException("无法读取剪贴板中的 Works 图片。");
            return new([WorksClipboard.DecodeImage(packed.AsSpan().TrimEnd((byte)0))], []);
        }

        var paths = FilePaths(data);
        if (!paths.IsEmpty)
        {
            if (!paths.All(IsRasterPath)) return null;
            if (paths.Length > WorksClipboard.MaximumImagesPerPaste)
                throw new InvalidDataException("一次最多可插入 16 张图片。");
            return new([], paths);
        }
        // Office producers can include a bitmap preview of a copied text or cell range.
        if (preferPlainText && data.GetData(DataFormats.UnicodeText) is string { Length: > 0 }) return null;
        if ((data.GetData(Png, autoConvert: false) ?? data.GetData("image/png", autoConvert: false) ??
             data.GetData(Jpeg, autoConvert: false) ?? data.GetData("image/jpeg", autoConvert: false)) is byte[] encoded)
            return new([WorksClipboard.ReadImage(encoded.AsSpan().TrimEnd((byte)0))], []);
        if (data.GetData(DataFormats.Bitmap) is not BitmapSource bitmap) return null;

        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
        if (width <= 0 || height <= 0 || (long)width * height > WorksClipboard.MaximumImagePixels)
            throw new InvalidDataException("剪贴板位图的尺寸超出 2,000 万像素。");
        BitmapSource source = bitmap.Format == PixelFormat.Bgra32
            ? bitmap : new FormatConvertedBitmap(bitmap, PixelFormat.Bgra32, null, 0);
        int stride = width * 4;
        var pixels = GC.AllocateUninitializedArray<byte>(stride * height);
        source.CopyPixels(pixels, stride, 0);
        return new([WorksClipboard.ReadBgra32(pixels, width, height, stride)], []);
    }
}
