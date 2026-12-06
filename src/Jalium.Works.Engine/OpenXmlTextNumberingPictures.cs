using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static TextPictureBullet? ReadNumberingPicture(PackageReader package, string part, XElement definition,
        WordPictureReader pictures)
    {
        var drawing = ChildrenDeep(definition, "drawing").FirstOrDefault();
        var frame = Child(drawing, "inline") ?? Child(drawing, "anchor");
        var blip = frame is null ? null : ChildrenDeep(frame, "blip").FirstOrDefault();
        if (Attr(blip, "embed") is { } embedded && package.Related(part, "image", embedded) is { } rasterPath &&
            pictures.LoadAsset(rasterPath) is { } raster)
        {
            var extent = Child(frame, "extent");
            var properties = Child(frame, "docPr");
            return Make(raster, PicturePoints(Attr(extent, "cx"), raster.PixelWidth),
                PicturePoints(Attr(extent, "cy"), raster.PixelHeight), Attr(properties, "descr"));
        }

        var pict = ChildrenDeep(definition, "pict").FirstOrDefault();
        var image = pict?.Descendants(WordObjectVml + "imagedata").FirstOrDefault();
        string? relationship = Attr(image, "id") ?? Attr(image, "relid");
        if (relationship is null || package.Related(part, "image", relationship) is not { } path ||
            pictures.LoadAsset(path) is not { } asset)
            return null;
        string style = Attr(image?.Parent, "style") ?? "";
        return Make(asset, VmlDimension(style, "width", asset.PixelWidth * .75),
            VmlDimension(style, "height", asset.PixelHeight * .75), Attr(image?.Parent, "alt") ?? Attr(image, "title"));

        static double PicturePoints(string? value, int pixelSize) =>
            double.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out double emu) && emu > 0
                ? emu / 12700 : pixelSize * .75;

        static TextPictureBullet Make(RasterAsset raster, double width, double height, string? alternative) =>
            new(raster.Id, Math.Clamp(width, .01, 14_400), Math.Clamp(height, .01, 14_400),
                alternative is { Length: > 0 and <= 1024 } text && !text.Any(char.IsControl) ? text : null);
    }

    private sealed class WordNumberingPictures(PackageWriter package, TextDocument document)
    {
        private readonly Dictionary<TextPictureBullet, int> _ids = [];
        private readonly Dictionary<Guid, (string Id, string Type, string Target)> _relationships = [];
        private readonly List<XElement> _definitions = [];

        internal int Register(TextPictureBullet bullet)
        {
            if (_ids.TryGetValue(bullet, out int id)) return id;
            id = _ids.Count;
            _ids.Add(bullet, id);
            if (!_relationships.TryGetValue(bullet.AssetId, out var relation))
            {
                string name = package.Raster("word/media", document.Assets[bullet.AssetId]);
                relation = ($"rIdBullet{_relationships.Count + 1}", "image", "media/" + name);
                _relationships.Add(bullet.AssetId, relation);
            }
            string size = FormattableString.Invariant($"width:{bullet.Width:0.######}pt;height:{bullet.Height:0.######}pt");
            _definitions.Add(new XElement(W + "numPicBullet", new XAttribute(W + "numPicBulletId", id),
                new XElement(W + "pict", id == 0 ? VmlImageShapeType() : null, new XElement(WordObjectVml + "shape",
                    new XAttribute("id", $"_x0000_i{1025 + id}"), new XAttribute("type", "#_x0000_t75"),
                    new XAttribute("style", size), new XAttribute(WordObjectOffice + "bullet", "t"),
                    new XElement(WordObjectVml + "imagedata", new XAttribute(R + "id", relation.Id),
                        new XAttribute(WordObjectOffice + "title", bullet.AlternateText ?? ""))))));
            return id;
        }

        internal void Write(string part, XElement root)
        {
            if (_definitions.Count == 0) return;
            root.Add(new XAttribute(XNamespace.Xmlns + "r", R), new XAttribute(XNamespace.Xmlns + "v", WordObjectVml),
                new XAttribute(XNamespace.Xmlns + "o", WordObjectOffice));
            root.AddFirst(_definitions);
            package.Relationships(part, _relationships.Values.ToArray());
        }
    }
}
