using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace WorksPicture = "https://schemas.jalium.works/presentation/pictures/2026";
    private const string OriginalPictureExtension = "{4B1A3FE6-5E24-4E21-BE8A-F25755FF7168}";

    private sealed class PresentationImageReader(PackageReader package, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private readonly ImmutableDictionary<Guid, RasterAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        private readonly Dictionary<string, RasterAsset> _parts = new(StringComparer.OrdinalIgnoreCase);
        private long _bytes;
        internal ImmutableDictionary<Guid, RasterAsset> Assets => _assets.ToImmutable();

        internal Func<XElement, SlidePictureBullet?> BulletReader(string part) => blip =>
            (string?)blip.Attribute(R + "embed") is { Length: > 0 } id &&
            Read(package.Related(part, "image", id), part, required: false) is { } asset
                ? SlidePictureBullet.FromAsset(asset) : null;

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

        internal Guid? ReadOriginal(XElement? blip, string ownerPart, RasterAsset? displayed)
        {
            var extensions = blip?.Elements(A + "extLst").Elements(A + "ext")
                .Where(item => Attr(item, "uri") == OriginalPictureExtension).Take(2).ToArray() ?? [];
            if (extensions.Length == 0) return null;
            if (displayed is not null && extensions is [var extension] &&
                extension.Elements().Take(2).ToArray() is [var original] && original.Name == WorksPicture + "originalPicture" &&
                (string?)original.Attribute(R + "embed") is { } id &&
                Read(package.Related(ownerPart, "image", id), ownerPart, required: false) is { } asset && asset.Id != displayed.Id)
                return asset.Id;

            notices.Add(Loss("PPT-PICTURE-ORIGINAL", ownerPart, "无法读取压缩图片保存的原图资源。"));
            return null;
        }
    }

    private sealed class PresentationBulletWriter(PackageWriter package, ImmutableDictionary<Guid, RasterAsset> assets,
        List<(string Id, string Type, string Target)> relationships)
    {
        private readonly Dictionary<Guid, string> _ids = [];

        internal XElement Write(SlidePictureBullet picture)
        {
            if (!_ids.TryGetValue(picture.AssetId, out string? id))
            {
                id = $"rIdPictureBullet{_ids.Count + 1}";
                string file = package.Raster("ppt/media", assets[picture.AssetId]);
                relationships.Add((id, "image", "../media/" + file));
                _ids.Add(picture.AssetId, id);
            }
            return new(A + "buBlip", new XElement(A + "blip", new XAttribute(R + "embed", id)));
        }
    }

    private static ImageCrop? PictureCrop(XElement? pictureFill) => Child(pictureFill, "srcRect") is { } region
        ? new(Number(Attr(region, "l")) / 100_000, Number(Attr(region, "t")) / 100_000,
            Number(Attr(region, "r")) / 100_000, Number(Attr(region, "b")) / 100_000) : null;

    private static SlidePictureMask ReadPictureMask(XElement? properties, out ImmutableArray<SlidePictureMaskAdjustment> adjustments,
        out SlidePicturePath? outline, out bool limited)
    {
        adjustments = default;
        outline = null;
        limited = false;
        if (Child(properties, "custGeom") is { } custom)
        {
            outline = ReadPictureOutline(properties!, custom);
            limited = outline is null || Child(properties, "prstGeom") is not null;
            return SlidePictureMask.Rectangle;
        }
        if (Child(properties, "prstGeom") is not { } geometry) return SlidePictureMask.Rectangle;
        if (!SlidePictureGeometry.TryReadMask(Attr(geometry, "prst") ?? "", out var mask))
        {
            limited = true;
            return SlidePictureMask.Rectangle;
        }
        if (Child(geometry, "avLst") is not { } guides) return mask;
        var parsed = ImmutableArray.CreateBuilder<SlidePictureMaskAdjustment>();
        foreach (var guide in guides.Elements())
        {
            if (parsed.Count == 3 || guide.Name != geometry.Name.Namespace + "gd" || Attr(guide, "name") is not { } name ||
                Attr(guide, "fmla") is not { } formula || !formula.StartsWith("val ", StringComparison.Ordinal) ||
                !int.TryParse(formula.AsSpan(4).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value))
            {
                limited = true;
                return mask;
            }
            parsed.Add(new(name, value));
        }
        if (parsed.Count == 0) return mask;
        var candidates = parsed.ToImmutable();
        if (SlidePictureGeometry.ValidAdjustments(mask, candidates)) adjustments = candidates;
        else limited = true;
        return mask;
    }

    private static XElement WritePictureMask(SlideObject item) => item.PictureOutline is { } outline ? WritePictureOutline(outline) :
        new(A + "prstGeom", new XAttribute("prst", SlidePictureGeometry.NativeName(item.PictureMask)),
            new XElement(A + "avLst", item.PictureMaskAdjustments.IsDefaultOrEmpty ? null :
                item.PictureMaskAdjustments.Select(adjustment => new XElement(A + "gd",
                    new XAttribute("name", adjustment.Name),
                    new XAttribute("fmla", "val " + adjustment.Value.ToString(CultureInfo.InvariantCulture))))));

    private static XElement WriteRasterPicture(PackageWriter package, SlideObject item, ImmutableDictionary<Guid, RasterAsset> assets,
        int id, XElement? action,
        List<(string Id, string Type, string Target)> relations)
    {
        string relationship = $"rIdImage{id - 1}";
        string file = package.Raster("ppt/media", assets[item.AssetId!.Value]);
        relations.Add((relationship, "image", "../media/" + file));
        var picture = WritePicture(item, relationship, id, action);
        if (item.OriginalPictureAssetId is { } source)
        {
            string originalRelationship = $"rIdOriginalImage{id - 1}";
            relations.Add((originalRelationship, "image", "../media/" + package.Raster("ppt/media", assets[source])));
            Child(Child(picture, "blipFill"), "blip")!.Add(new XElement(A + "extLst",
                new XElement(A + "ext", new XAttribute("uri", OriginalPictureExtension),
                    new XElement(WorksPicture + "originalPicture", new XAttribute(R + "embed", originalRelationship)))));
        }
        return WriteShapeAccessibility(picture, item);
    }
}
