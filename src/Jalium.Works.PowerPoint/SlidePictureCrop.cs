using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

internal sealed class SlidePictureCrop
{
    private static readonly ImageCrop Uncropped = new(0, 0, 0, 0);
    private readonly SlideObject _picture;
    private readonly double _horizontal, _vertical;
    private readonly LogicalBounds _source;

    internal SlidePictureCrop(SlideObject picture)
    {
        _picture = picture;
        _horizontal = picture.FlipHorizontal ? -1 : 1;
        _vertical = picture.FlipVertical ? -1 : 1;
        var bounds = picture.Bounds;
        var crop = picture.Crop ?? Uncropped;
        double width = bounds.Width / (1 - crop.Left - crop.Right);
        double height = bounds.Height / (1 - crop.Top - crop.Bottom);
        var (x, y) = Offset(crop.Right - crop.Left, crop.Bottom - crop.Top, width, height);
        _source = new(bounds.X + (bounds.Width - width) / 2 + x, bounds.Y + (bounds.Height - height) / 2 + y, width, height);
    }

    internal static bool Supports(SlideObject? picture) =>
        picture is { Kind: SlideObjectKind.Image, Visual.Kind: SlideVisualKind.Svg } or
            { Kind: SlideObjectKind.Image, Visual: null, AssetId: not null };

    internal bool CanPreview => ValidBounds(_source);

    internal SlideObject Source => _picture with
    {
        Bounds = _source, Crop = null, PictureMask = SlidePictureMask.Rectangle,
        PictureMaskAdjustments = default, PictureOutline = null
    };

    internal SlideObject WithCrop(ImageCrop? crop, SlidePictureMask? mask = null) => WithCrop(crop, mask ?? _picture.PictureMask,
        mask is null || mask == _picture.PictureMask ? _picture.PictureMaskAdjustments : default,
        mask is null ? _picture.PictureOutline : null);

    internal SlideObject WithCrop(ImageCrop? crop, SlidePictureMask mask, ImmutableArray<SlidePictureMaskAdjustment> adjustments,
        SlidePicturePath? outline = null)
    {
        if (!Enum.IsDefined(mask)) throw new ArgumentOutOfRangeException(nameof(mask));
        if (!SlidePictureGeometry.ValidAdjustments(mask, adjustments))
            throw new ArgumentException("图片形状参数与所选形状不匹配。", nameof(adjustments));
        if (outline is not null && (mask != SlidePictureMask.Rectangle || !outline.IsValid()))
            throw new ArgumentException("图片轮廓必须包含有效的闭合路径。", nameof(outline));
        if (adjustments.IsDefaultOrEmpty) adjustments = default;
        if (_picture.PictureOutline?.SameAs(outline) == true) outline = _picture.PictureOutline;
        var updated = _picture with { PictureMask = mask, PictureMaskAdjustments = adjustments, PictureOutline = outline };
        if (crop == Uncropped) crop = null;
        if ((_picture.Crop ?? Uncropped) == (crop ?? Uncropped))
            return _picture.PictureMask == mask && _picture.PictureMaskAdjustments.AsSpan().SequenceEqual(adjustments.AsSpan()) &&
                _picture.PictureOutline == outline ? _picture : updated;
        if (crop is { } range && !CanSave(range))
            throw new ArgumentException("裁剪必须在原图范围内，并保留可见区域。", nameof(crop));

        var region = crop ?? Uncropped;
        double width = _source.Width * (1 - region.Left - region.Right);
        double height = _source.Height * (1 - region.Top - region.Bottom);
        var (x, y) = Offset(region.Left - region.Right, region.Top - region.Bottom, _source.Width, _source.Height);
        var bounds = new LogicalBounds(_source.X + (_source.Width - width) / 2 + x,
            _source.Y + (_source.Height - height) / 2 + y, width, height);
        // An imported crop can describe an uncropped image larger than the maximum object extent.
        if (crop is null && !ValidBounds(bounds)) bounds = _picture.Bounds;
        if (!ValidBounds(bounds)) throw new ArgumentException("裁剪后的图片超出支持的几何范围。", nameof(crop));
        return updated with { Bounds = bounds, Crop = crop };
    }

    internal SlideObject Drag(SlideObject start, SlideResizeHandle handle, double slideX, double slideY)
    {
        var (x, y) = SlideSelectionTransform.Direction(handle);
        var (dx, dy) = SlideObjectTree.Rotate(slideX, slideY, -_picture.Rotation);
        var crop = start.Crop ?? Uncropped;
        var (left, right) = ClipAxis(crop.Left, crop.Right, x * _horizontal, dx * _horizontal, _source.Width);
        var (top, bottom) = ClipAxis(crop.Top, crop.Bottom, y * _vertical, dy * _vertical, _source.Height);
        var updated = new ImageCrop(left, top, right, bottom);
        return CanSave(updated) ? WithCrop(updated, start.PictureMask, start.PictureMaskAdjustments, start.PictureOutline) : start;
    }

    private (double X, double Y) Offset(double x, double y, double width, double height) =>
        SlideObjectTree.Rotate(x * width / 2 * _horizontal, y * height / 2 * _vertical, _picture.Rotation);

    private static (double Leading, double Trailing) ClipAxis(double leading, double trailing, double side, double displacement, double extent)
    {
        // Keep at least the current visible extent for imported sub-point crops until the user expands it.
        double minimum = Math.Min(1 - leading - trailing, Math.Min(1, Math.Max(.00002, 1 / extent)));
        double delta = displacement / extent;
        if (side < 0) leading = Math.Clamp(leading + delta, 0, Math.Max(0, 1 - trailing - minimum));
        if (side > 0) trailing = Math.Clamp(trailing - delta, 0, Math.Max(0, 1 - leading - minimum));
        return (leading, trailing);
    }

    private static bool CanSave(ImageCrop crop) => crop.IsValid &&
        Math.Round(crop.Left * 100_000) + Math.Round(crop.Right * 100_000) < 100_000 &&
        Math.Round(crop.Top * 100_000) + Math.Round(crop.Bottom * 100_000) < 100_000;
    private static bool ValidBounds(LogicalBounds bounds) =>
        SlideObjectTree.ValidFrame(bounds) && bounds.Width > 0 && bounds.Height > 0;
}
