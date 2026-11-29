using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private sealed class PresentationImageReader(PackageReader package, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private readonly ImmutableDictionary<Guid, RasterAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        private readonly Dictionary<string, RasterAsset> _parts = new(StringComparer.OrdinalIgnoreCase);
        private long _bytes;
        internal ImmutableDictionary<Guid, RasterAsset> Assets => _assets.ToImmutable();

        internal RasterAsset? Read(string? imagePart, string ownerPart, bool required)
        {
            if (imagePart is null)
            {
                if (required) notices.Add(Loss("PPT-PICTURE", ownerPart, "链接图片或封面仅随原件保留。"));
                return null;
            }
            if (_parts.TryGetValue(imagePart, out var cached)) return cached;
            RasterAsset asset;
            try { asset = package.ReadRaster(imagePart); }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                notices.Add(Loss("PPT-IMAGE-FORMAT", imagePart, error.Message));
                return null;
            }
            if (_assets.TryGetValue(asset.Id, out var existing)) asset = existing;
            else
            {
                if (_bytes + asset.Bytes.Length > RasterAsset.MaximumTotalBytes)
                {
                    notices.Add(Loss("PPT-IMAGE-BUDGET", imagePart, "部分图片超出文档的资源预算，仅随原件保留。"));
                    return null;
                }
                _bytes += asset.Bytes.Length;
                _assets.Add(asset.Id, asset);
            }
            _parts.Add(imagePart, asset);
            return asset;
        }
    }

    private static ImageCrop? PictureCrop(XElement? pictureFill) => Child(pictureFill, "srcRect") is { } region
        ? new(Number(Attr(region, "l")) / 100_000, Number(Attr(region, "t")) / 100_000,
            Number(Attr(region, "r")) / 100_000, Number(Attr(region, "b")) / 100_000) : null;

    private static SlidePictureMask ReadPictureMask(XElement? properties, out bool limited)
    {
        string? preset = Attr(Child(properties, "prstGeom"), "prst");
        limited = preset is not (null or "rect" or "ellipse") || Child(properties, "custGeom") is not null;
        return preset == "ellipse" ? SlidePictureMask.Ellipse : SlidePictureMask.Rectangle;
    }

    private static XElement WriteRasterPicture(PackageWriter package, SlideObject item, RasterAsset asset, int id, XElement? action,
        List<(string Id, string Type, string Target)> relations)
    {
        string relationship = $"rIdImage{id - 1}";
        string file = package.Raster("ppt/media", asset);
        relations.Add((relationship, "image", "../media/" + file));
        return WriteShapeAccessibility(WritePicture(item, relationship, id, action), item);
    }
}
