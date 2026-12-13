using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace WordDrawing = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace DrawingPicture = "http://schemas.openxmlformats.org/drawingml/2006/picture";
    private static readonly XNamespace WordObjectVml = "urn:schemas-microsoft-com:vml";
    private static readonly XNamespace WordObjectOffice = "urn:schemas-microsoft-com:office:office";

    private static string WordPictureKey(Guid paragraph, int index) => $"paragraph:{paragraph}:picture:{index}";

    private static bool IsWordObject(XElement item) => item.Name.LocalName == "object" ||
        item.Name.LocalName == "pict" && item.Descendants(WordObjectOffice + "OLEObject").Any();

    private sealed class WordPictureReader(PackageReader package, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private readonly Dictionary<string, RasterAsset> _parts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SvgImageAsset?> _svgParts = new(StringComparer.OrdinalIgnoreCase);
        private readonly ImmutableDictionary<Guid, RasterAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        private long _bytes;
        private int _count;

        internal ImmutableDictionary<Guid, RasterAsset> Assets => _assets.ToImmutable();

        internal TextPicture? Read(XElement drawing, Guid paragraphId, int index, bool allowFloating)
        {
            var floating = Child(drawing, "anchor");
            var frame = Child(drawing, "inline") ?? floating;
            var graphic = Child(Child(frame, "graphic"), "graphicData");
            var picture = Child(graphic, "pic");
            var imageProperties = Child(picture, "blipFill");
            var blip = Child(imageProperties, "blip");
            if (frame is null || picture is null || blip is null)
            {
                notices.Add(Loss("DOC-PICTURE", part, "未识别的绘图对象仅随原件保留。"));
                return null;
            }
            if (_count >= TextPictures.MaximumPictures)
            {
                notices.Add(Loss("DOC-PICTURE-BUDGET", part, "图片对象超出文档预算，其余图片仍随原件保留。"));
                return null;
            }
            var vectorRef = SvgReference(blip);
            string? imagePart = EmbedId(blip) is { } embeddedId ? package.Related(part, "image", embeddedId) : null;
            bool directSvg = vectorRef is null && imagePart is not null && SvgImageAsset.IsSvgPath(imagePart);
            string? svgPart = directSvg ? imagePart :
                EmbedId(vectorRef) is { } svgId ? package.Related(part, "image", svgId) : null;
            var svg = svgPart is null ? null : LoadSvg(svgPart);
            string? linkedId = LinkId(vectorRef) ?? (svg is null ? LinkId(blip) : null);
            string? link = null;
            if (linkedId is not null)
            {
                link = TextPictureLinks.Normalize(package.ExternalRelationship(part, linkedId, "image"));
                if (link is not null) package.PreserveExternal(part, linkedId);
                else notices.Add(Loss("DOC-PICTURE-LINK", part, "图片的外部引用缺失或使用了不支持的位置。"));
            }
            bool svgLink = link is not null && (LinkId(vectorRef) is not null || SvgImageAsset.IsSvgPath(link));
            var asset = imagePart is null || directSvg ? null : LoadAsset(imagePart);
            if ((svg is not null || svgLink) && asset?.Id == VisualPlaceholder.Id) asset = null;
            var pictureId = package.Identity(WordPictureKey(paragraphId, index));
            if (svg?.Drawing.Limited == true)
                notices.Add(new("DOC-SVG-PREVIEW", part, CompatibilityImpact.Limited,
                    "SVG 含当前渲染器未支持的特性。保留矢量原件和可用预览。") { Targets = [new(paragraphId, pictureId)] });
            if (link is null && asset is null && svg is null)
            {
                if (linkedId is null && imagePart is null) notices.Add(Loss("DOC-PICTURE", part, "找不到图片资源。"));
                return null;
            }

            TextPictureAnchor? anchor = null;
            if (floating is not null)
            {
                if (allowFloating)
                {
                    anchor = ReadWordPictureAnchor(floating, out bool approximate);
                    if (approximate)
                        notices.Add(Loss("DOC-PICTURE-ANCHOR", part, anchor is null ? "不支持的图片锚点在编辑副本中以嵌入型显示。"
                            : "部分高级锚点效果以当前支持的矩形环绕及偏移近似呈现。"));
                }
                else notices.Add(Loss("DOC-PICTURE-ANCHOR", part, "表格单元格中的浮动图片在编辑副本中以嵌入型显示。"));
            }

            var options = Child(frame, "docPr");
            var transform = Child(Child(picture, "spPr"), "xfrm");
            var geometry = Attr(Child(Child(picture, "spPr"), "prstGeom"), "prst");
            var extent = Child(frame, "extent") ?? Child(transform, "ext");
            var clip = Child(imageProperties, "srcRect");
            var crop = clip is null ? null : new ImageCrop(Number(Attr(clip, "l")) / 100_000, Number(Attr(clip, "t")) / 100_000,
                Number(Attr(clip, "r")) / 100_000, Number(Attr(clip, "b")) / 100_000);
            double width = Number(Attr(extent, "cx"), Emu((svg?.Width ?? asset?.PixelWidth ?? 96) * .75)) / EmuPerPoint;
            double height = Number(Attr(extent, "cy"), Emu((svg?.Height ?? asset?.PixelHeight ?? 64) * .75)) / EmuPerPoint;
            var (opacity, color) = ReadPictureEffects(blip, includeColor: true, out bool unsupportedEffect);
            string alternative = Attr(options, "descr") ?? Attr(Child(Child(picture, "nvPicPr"), "cNvPr"), "descr") ?? Attr(options, "title") ?? "";
            if (crop is { IsValid: false } || width is <= 0 or > 14_400 || height is <= 0 or > 14_400
                || Attr(transform, "flipH") is "1" or "true" || Attr(transform, "flipV") is "1" or "true"
                || geometry is not (null or "rect") || unsupportedEffect ||
                Items(Child(blip, "extLst"), "ext").Any(item => Attr(item, "uri") == OriginalPictureExtension)
                || Child(imageProperties, "tile") is not null || Child(options, "hlinkClick") is not null)
                notices.Add(Loss("DOC-PICTURE-STYLE", imagePart ?? part, "图片的特殊裁剪、翻转或其他效果仍随原件保留。"));
            _count++;
            return new TextPicture(pictureId, asset?.Id ?? Guid.Empty, Math.Clamp(width, .01, 14_400),
                Math.Clamp(height, .01, 14_400), crop is { IsValid: true } && crop != new ImageCrop(0, 0, 0, 0) ? crop : null,
                Number(Attr(transform, "rot")) / 60_000, alternative[..Math.Min(alternative.Length, 4096)])
            { Anchor = anchor, LinkTarget = link, Svg = svg, IsSvgLink = svgLink, Opacity = opacity, ColorAdjustments = color };

            static string? LinkId(XElement? source) => source?.Attributes().FirstOrDefault(attribute =>
                attribute.Name.LocalName == "link" && (attribute.Name.Namespace == R ||
                    attribute.Name.NamespaceName == StrictRelationship.TrimEnd('/')))?.Value;
        }

        private SvgImageAsset? LoadSvg(string path)
        {
            if (_svgParts.TryGetValue(path, out var cached)) return cached;
            SvgImageAsset? svg = null;
            try { svg = SvgImageAsset.Read(package.ReadEmbeddedPart(path, SvgImageAsset.MaximumBytes)); }
            catch (InvalidDataException error) { notices.Add(Loss("DOC-SVG-UNSUPPORTED", path, error.Message)); }
            _svgParts.Add(path, svg);
            return svg;
        }

        internal RasterAsset? LoadAsset(string imagePart)
        {
            if (_parts.TryGetValue(imagePart, out var asset)) return asset;
            try { asset = package.ReadRaster(imagePart); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException)
            {
                notices.Add(Loss("DOC-PICTURE-FORMAT", imagePart, error.Message));
                return null;
            }
            if (!_assets.ContainsKey(asset.Id))
            {
                if (_assets.Count >= 2000 || _bytes + asset.Bytes.Length > RasterAsset.MaximumTotalBytes)
                {
                    notices.Add(Loss("DOC-PICTURE-BUDGET", imagePart, "图片资源超出文档预算，仍随原件保留。"));
                    return null;
                }
                _assets.Add(asset.Id, asset);
                _bytes += asset.Bytes.Length;
            }
            _parts.Add(imagePart, asset);
            return asset;
        }

        internal TextPicture? ReadObjectPreview(XElement source, Guid paragraph, int index)
        {
            var ole = source.Descendants(WordObjectOffice + "OLEObject").FirstOrDefault();
            bool linked = string.Equals(Attr(ole, "Type"), "Link", StringComparison.OrdinalIgnoreCase) ||
                RelationshipId(ole) is { } relation && package.ExternalRelationship(part, relation, "oleObject") is not null;
            var image = source.Descendants(WordObjectVml + "imagedata").FirstOrDefault();
            var fallback = _count < TextPictures.MaximumPictures && RelationshipId(image) is { } id &&
                package.Related(part, "image", id) is { } path ? LoadAsset(path) : null;
            string message = linked
                ? "链接对象的数据源未打开。原链接随源文件保留。"
                : "嵌入对象本体随源文件保留。";
            message += fallback is null ? "没有可以显示的本地预览。" : "当前显示文档已有的静态图片。";
            notices.Add(Loss(linked ? "DOC-LINKED-OBJECT" : "DOC-EMBEDDED-OBJECT", part, message));
            if (fallback is null) return null;

            string style = Attr(image?.Parent, "style") ?? "";
            double width = VmlDimension(style, "width", fallback.PixelWidth * .75);
            double height = VmlDimension(style, "height", fallback.PixelHeight * .75);
            _count++;
            return new TextPicture(package.Identity(WordPictureKey(paragraph, index)), fallback.Id, Math.Clamp(width, .01, 14_400),
                Math.Clamp(height, .01, 14_400), AlternateText: linked ? "链接对象的静态预览" : "嵌入对象的静态预览");
        }
    }

    private sealed class WordPictureWriter(PackageWriter package, ImmutableDictionary<Guid, RasterAsset> assets)
    {
        private readonly Dictionary<Guid, (string Id, string Type, string Target)> _relations = [];
        private readonly Dictionary<Guid, (string Id, string Type, string Target)> _vectors = [];
        private readonly Dictionary<string, (string Id, string Type, string Target)> _links = new(StringComparer.Ordinal);
        private int _index;

        internal IEnumerable<(string Id, string Type, string Target)> Relationships => _relations.Values.Concat(_vectors.Values);
        internal IEnumerable<(string Id, string Type, string Target)> ExternalRelationships => _links.Values;
        internal XAttribute[] Namespaces => _relations.Count == 0 && _vectors.Count == 0 && _links.Count == 0 ? [] :
            [new(XNamespace.Xmlns + "wp", WordDrawing), new(XNamespace.Xmlns + "a", A), new(XNamespace.Xmlns + "pic", DrawingPicture)];

        internal XElement Write(TextPicture picture, Guid paragraphId, int index, double? watermarkOpacity = null, int? globalId = null)
        {
            package.Identity(WordPictureKey(paragraphId, index), picture.Id);
            var blip = new XElement(A + "blip");
            var asset = assets.GetValueOrDefault(picture.AssetId);
            if (asset is null && (picture.Svg is not null || picture.IsSvgLink)) asset = VisualPlaceholder;
            if (asset is not null)
            {
                if (!_relations.TryGetValue(asset.Id, out var relationship))
                {
                    string name = package.Raster("word/media", asset);
                    relationship = ($"rIdPicture{_relations.Count + 1}", "image", "media/" + name);
                    _relations.Add(asset.Id, relationship);
                }
                blip.Add(new XAttribute(R + "embed", relationship.Id));
            }
            string? linkId = null;
            if (TextPictureLinks.Normalize(picture.LinkTarget) is { } target)
            {
                if (!_links.TryGetValue(target, out var relationship))
                {
                    relationship = ($"rIdPictureLink{_links.Count + 1}", "image", target);
                    _links.Add(target, relationship);
                }
                linkId = relationship.Id;
                if (!picture.IsSvgLink) blip.Add(new XAttribute(R + "link", linkId));
            }
            if ((watermarkOpacity ?? picture.Opacity) is { } opacity)
                blip.Add(new XElement(A + "alphaModFix", Percent("amt", opacity)));
            if (picture.ColorAdjustments is { } color)
            {
                if (color.Grayscale) blip.Add(new XElement(A + "grayscl"));
                if (color.Brightness != 0 || color.Contrast != 0)
                    blip.Add(new XElement(A + "lum", Percent("bright", color.Brightness), Percent("contrast", color.Contrast)));
            }
            string? svgId = picture.Svg is { } svg ? WriteSvg(svg) : null;
            if (svgId is not null || picture.IsSvgLink)
                blip.Add(SvgBlipExtension(svgId, picture.IsSvgLink ? linkId : null));
            int docId = globalId ?? ++_index;
            long width = Math.Max(1, Emu(picture.Width)), height = Math.Max(1, Emu(picture.Height));
            string label = watermarkOpacity is null ? $"Picture {docId}" : "Jalium Watermark";
            var image = new XElement(DrawingPicture + "pic",
                new XElement(DrawingPicture + "nvPicPr",
                    new XElement(DrawingPicture + "cNvPr", new XAttribute("id", 0), new XAttribute("name", label)),
                    new XElement(DrawingPicture + "cNvPicPr")),
                new XElement(DrawingPicture + "blipFill", blip,
                    picture.Crop is { } crop ? new XElement(A + "srcRect",
                        Percent("l", crop.Left), Percent("t", crop.Top), Percent("r", crop.Right), Percent("b", crop.Bottom)) : null,
                    new XElement(A + "stretch", new XElement(A + "fillRect"))),
                new XElement(DrawingPicture + "spPr",
                    new XElement(A + "xfrm", picture.Rotation % 360 != 0 ? new XAttribute("rot", (int)Math.Round(picture.Rotation % 360 * 60_000)) : null,
                        XY("off", 0, 0), new XElement(A + "ext", new XAttribute("cx", width), new XAttribute("cy", height))),
                    new XElement(A + "prstGeom", new XAttribute("prst", "rect"), new XElement(A + "avLst"))));
            var extent = new XElement(WordDrawing + "extent", new XAttribute("cx", width), new XAttribute("cy", height));
            var properties = new object[] {
                new XElement(WordDrawing + "docPr", new XAttribute("id", docId), new XAttribute("name", label),
                    picture.AlternateText.Length == 0 ? null : new XAttribute("descr", picture.AlternateText)),
                new XElement(WordDrawing + "cNvGraphicFramePr", new XElement(A + "graphicFrameLocks", new XAttribute("noChangeAspect", 1))),
                new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", DrawingPicture.NamespaceName), image)) };
            var frame = picture.Anchor is { } anchor ? WriteWordPictureAnchor(anchor, extent, properties)
                : new XElement(WordDrawing + "inline", extent, properties);
            return new XElement(W + "r", new XElement(W + "drawing", frame));

            static XAttribute Percent(string name, double value) => new(name, (int)Math.Round(value * 100_000));
        }

        private string WriteSvg(SvgImageAsset svg)
        {
            if (_vectors.TryGetValue(svg.ContentId, out var relationship)) return relationship.Id;

            string name = $"media/{svg.ContentId:N}.svg";
            package.AddEmbeddedPart("word/" + name, svg.Bytes.AsSpan(), SvgImageAsset.MediaType);
            relationship = ($"rIdPictureSvg{_vectors.Count + 1}", "image", name);
            _vectors.Add(svg.ContentId, relationship);
            return relationship.Id;
        }
    }
}
