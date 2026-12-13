using System.Collections.Immutable;
using System.Xml;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace Model3D = "http://schemas.microsoft.com/office/drawing/2017/model3d";
    private static readonly XNamespace SvgDrawing = "http://schemas.microsoft.com/office/drawing/2016/SVG/main";
    private static readonly XNamespace PictureDpi = "http://schemas.microsoft.com/office/drawing/2010/main";
    private const string Model3DRelationship = "http://schemas.microsoft.com/office/2017/06/relationships/model3d";
    private const string SvgExtension = "{96DAC541-7B7A-43D3-8B79-37D633B846F1}";
    private const string PictureDpiExtension = "{28A0092B-C50C-407E-A947-70E740481C1C}";
    private const string ModelAssetToken = "model";
    private const string ModelPosterToken = "poster";
    private const int ModelMarkupLimit = 32_768;
    private static readonly RasterAsset VisualPlaceholder = RasterAsset.Read(Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg=="));

    private static XElement? SvgReference(XElement? blip) => Items(Child(blip, "extLst"), "ext")
        .FirstOrDefault(item => Attr(item, "uri") == SvgExtension)?.Element(SvgDrawing + "svgBlip");

    private static XElement SvgBlipExtension(string? source, string? link = null) =>
        new(A + "extLst", new XElement(A + "ext", new XAttribute("uri", SvgExtension),
            new XElement(SvgDrawing + "svgBlip", new XAttribute(XNamespace.Xmlns + "asvg", SvgDrawing),
                source is null ? null : new XAttribute(R + "embed", source),
                link is null ? null : new XAttribute(R + "link", link))));

    private static XElement? ModelElement(XElement shape) => shape.Name == P + "graphicFrame" &&
        shape.Element(A + "graphic")?.Element(A + "graphicData") is { } data && Attr(data, "uri") == Model3D.NamespaceName
        ? data.Element(Model3D + "model3d") : null;

    private static XElement? NativeModelShape(XElement wrapper) => wrapper.Name == MarkupCompatibility + "AlternateContent"
        ? wrapper.Elements(MarkupCompatibility + "Choice").SelectMany(item => item.Elements(P + "graphicFrame"))
            .FirstOrDefault(frame => ModelElement(frame) is not null) : null;

    private sealed class SlideVisualReader(PackageReader package, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private readonly ImmutableDictionary<Guid, SlideVisualAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, SlideVisualAsset>();
        private readonly Dictionary<string, SlideVisualAsset> _parts = new(StringComparer.OrdinalIgnoreCase);
        private long _bytes;
        internal ImmutableDictionary<Guid, SlideVisualAsset> Assets => _assets.ToImmutable();

        internal SlideVisual? Svg(XElement? blip, string slidePart, CompatibilityTarget? target = null)
        {
            var reference = SvgReference(blip);
            if (reference is null && EmbedId(blip) is { } id &&
                package.Related(slidePart, "image", id)?.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) == true)
                reference = blip;
            if (reference is null) return null;
            var asset = Read(slidePart, reference, SlideVisualKind.Svg);
            if (asset is null) return null;
            if (SlideSvgDrawing.Read(asset.Bytes.AsSpan()).Limited)
                notices.Add(new("PPT-SVG-PREVIEW", slidePart, CompatibilityImpact.Limited,
                    "SVG 含当前渲染器未支持的特性。保留矢量原件，并显示可用的预览图。")
                {
                    Targets = target is null ? default : [target]
                });
            return new(SlideVisualKind.Svg, asset.Id);
        }

        internal (SlideVisual? Visual, string? PosterPart) Model(XElement shape, XElement model, string slidePart, CompatibilityTarget target)
        {
            var wrapper = shape.Parent?.Name == MarkupCompatibility + "Choice" ? shape.Parent.Parent : null;
            var fallback = wrapper?.Element(MarkupCompatibility + "Fallback")?.Element(P + "pic");
            var raster = model.Element(Model3D + "raster")?.Element(Model3D + "blip");
            var posterId = EmbedId(raster) ?? EmbedId(fallback?.Element(P + "blipFill")?.Element(A + "blip"));
            string? posterPart = posterId is null ? null : package.Related(slidePart, "image", posterId);
            var asset = Read(slidePart, model, SlideVisualKind.Model3D);
            if (asset is null) return (null, posterPart);
            var copy = new XElement(model);
            copy.SetAttributeValue(R + "embed", ModelAssetToken);
            copy.Element(Model3D + "raster")?.Element(Model3D + "blip")?.SetAttributeValue(R + "embed", ModelPosterToken);
            try
            {
                string markup = copy.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
                _ = ReadProtectedModelMarkup(markup);
                notices.Add(new("PPT-MODEL3D-POSTER", slidePart, CompatibilityImpact.Limited,
                    "三维模型和原生视图已保留。编辑器、放映和固定页使用可用的静态预览图。") { Targets = [target] });
                return (new(SlideVisualKind.Model3D, asset.Id, markup), posterPart);
            }
            catch (InvalidDataException error)
            {
                notices.Add(Loss("PPT-MODEL3D-UNSUPPORTED", slidePart, error.Message));
                return (null, posterPart);
            }
        }

        private SlideVisualAsset? Read(string slidePart, XElement source, SlideVisualKind kind)
        {
            var id = EmbedId(source);
            var path = id is null ? null : package.Related(slidePart, kind == SlideVisualKind.Svg ? "image" : Model3DRelationship, id);
            string code = kind == SlideVisualKind.Svg ? "PPT-SVG-UNSUPPORTED" : "PPT-MODEL3D-UNSUPPORTED";
            if (path is null || source.Attribute(R + "link") is not null)
            {
                notices.Add(Loss(code, slidePart, "未打开外部或缺少的绘图资源，保留可用的预览图。"));
                return null;
            }
            if (_parts.TryGetValue(path, out var cached)) return cached.Kind == kind ? cached : null;
            try
            {
                var bytes = package.ReadEmbeddedPart(path, kind == SlideVisualKind.Svg ? SlideVisualAsset.MaximumSvgBytes : SlideVisualAsset.MaximumModelBytes);
                var asset = kind == SlideVisualKind.Svg ? SlideVisualAsset.ReadSvg(bytes) : SlideVisualAsset.ReadGlb(bytes);
                if (!_assets.ContainsKey(asset.Id))
                {
                    if (_bytes + asset.Bytes.Length > SlideVisualAsset.MaximumTotalBytes)
                        throw new InvalidDataException("演示文件超出矢量或三维资源预算。");
                    _bytes += asset.Bytes.Length;
                    _assets.Add(asset.Id, asset);
                }
                _parts.Add(path, asset);
                return asset;
            }
            catch (InvalidDataException error)
            {
                notices.Add(Loss(code, path, error.Message));
                return null;
            }
        }
    }

    private sealed class SlideVisualWriter(PackageWriter package, PresentationDocument document)
    {
        private readonly HashSet<Guid> _written = [];

        internal XElement Write(SlideObject item, SlideVisual visual, int id, XElement? action,
            List<(string Id, string Type, string Target)> relations)
        {
            string previewRelation = $"rIdImage{id - 1}", sourceRelation = $"rIdVisual{id - 1}";
            var preview = item.AssetId is { } previewId ? document.Assets[previewId] : VisualPlaceholder;
            string previewName = package.Raster("ppt/media", preview);
            relations.Add((previewRelation, "image", "../media/" + previewName));
            var asset = document.VisualAssets[visual.AssetId];
            bool svg = visual.Kind == SlideVisualKind.Svg;
            string name = $"{asset.Id:N}.{(svg ? "svg" : "glb")}";
            if (_written.Add(asset.Id))
                package.AddEmbeddedPart($"ppt/media/{name}", asset.Bytes.AsSpan(), svg ? "image/svg+xml" : "model/gltf.binary");
            relations.Add((sourceRelation, svg ? "image" : Model3DRelationship, "../media/" + name));
            var picture = WriteShapeAccessibility(WritePicture(item, previewRelation, id, action), item);
            if (svg)
            {
                picture.Element(P + "blipFill")!.Element(A + "blip")!.Add(SvgBlipExtension(sourceRelation));
                return picture;
            }

            var model = visual.ModelMarkup is { } xml ? ReadProtectedModelMarkup(xml) : DefaultModel(item.Bounds);
            model.SetAttributeValue(R + "embed", sourceRelation);
            var raster = model.Element(Model3D + "raster")?.Element(Model3D + "blip");
            raster?.SetAttributeValue(R + "embed", previewRelation);
            var innerExtent = model.Element(Model3D + "spPr")?.Element(A + "xfrm")?.Element(A + "ext");
            innerExtent?.SetAttributeValue("cx", Emu(item.Bounds.Width));
            innerExtent?.SetAttributeValue("cy", Emu(item.Bounds.Height));
            var shape = new XElement(P + "graphicFrame", new XElement(P + "nvGraphicFramePr",
                    new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", $"3D Model {id - 1}"), action),
                    new XElement(P + "cNvGraphicFramePr"), new XElement(P + "nvPr")),
                new XElement(P + "xfrm", item.Rotation != 0 ? new XAttribute("rot", Math.Round(item.Rotation % 360 * 60_000)) : null,
                    XY("off", item.Bounds.X, item.Bounds.Y), Ext("ext", item.Bounds.Width, item.Bounds.Height)),
                new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", Model3D.NamespaceName), model)));
            return new XElement(MarkupCompatibility + "AlternateContent", new XAttribute(XNamespace.Xmlns + "mc", MarkupCompatibility),
                new XElement(MarkupCompatibility + "Choice", new XAttribute(XNamespace.Xmlns + "am3d", Model3D), new XAttribute("Requires", "am3d"),
                    WriteShapeAccessibility(shape, item)), new XElement(MarkupCompatibility + "Fallback", picture));
        }
    }

    private static XElement DefaultModel(LogicalBounds bounds) => new(Model3D + "model3d", new XAttribute(R + "embed", ModelAssetToken),
        new XElement(Model3D + "spPr", new XElement(A + "xfrm", XY("off", 0, 0), Ext("ext", bounds.Width, bounds.Height)),
            new XElement(A + "prstGeom", new XAttribute("prst", "rect"), new XElement(A + "avLst"))),
        new XElement(Model3D + "camera", ModelPoint("pos", 0, 0, 81_469_202), ModelDirection("up", 0, 36_000_000, 0), ModelPoint("lookAt", 0, 0, 0),
            new XElement(Model3D + "perspective", new XAttribute("fov", 2_700_000))),
        new XElement(Model3D + "trans", ModelRatio("meterPerModelUnit", 500_000), ModelDirection("preTrans", 0, 0, 0),
            new XElement(Model3D + "scale", ModelRatio("sx", 1_000_000), ModelRatio("sy", 1_000_000), ModelRatio("sz", 1_000_000)),
            new XElement(Model3D + "rot"), ModelDirection("postTrans", 0, 0, 0)),
        new XElement(Model3D + "raster", new XAttribute("rName", "Office3DRenderer"), new XAttribute("rVer", "16.0"),
            new XElement(Model3D + "blip", new XAttribute(R + "embed", ModelPosterToken))),
        new XElement(Model3D + "objViewport", new XAttribute("viewportSz", 3_338_805)),
        new XElement(Model3D + "ambientLight", new XElement(Model3D + "clr", new XElement(A + "srgbClr", new XAttribute("val", "FFFFFF"))),
            ModelRatio("illuminance", 500_000)));

    private static XElement ModelPoint(string name, int x, int y, int z) => new(Model3D + name, new XAttribute("x", x), new XAttribute("y", y), new XAttribute("z", z));
    private static XElement ModelDirection(string name, int x, int y, int z) => new(Model3D + name, new XAttribute("dx", x), new XAttribute("dy", y), new XAttribute("dz", z));
    private static XElement ModelRatio(string name, int n) => new(Model3D + name, new XAttribute("n", n), new XAttribute("d", 1_000_000));

    private static double? ReadPictureOpacity(XElement? blip, out bool unsupported) =>
        ReadPictureEffects(blip, includeColor: false, out unsupported).Opacity;

    private static (double? Opacity, PictureColorAdjustments? Color) ReadPictureEffects(XElement? blip,
        bool includeColor, out bool unsupported)
    {
        double opacity = 1;
        var color = default(PictureColorAdjustments);
        bool hasLuminance = false;
        unsupported = false;
        foreach (var effect in blip?.Elements() ?? [])
        {
            if (effect.Name == A + "extLst" && effect.Elements().All(extension =>
                Attr(extension, "uri") is SvgExtension or OriginalPictureExtension ||
                (Attr(extension, "uri") == PictureDpiExtension && extension.Elements().Count() == 1 &&
                 Attr(extension.Element(PictureDpi + "useLocalDpi"), "val") is "0" or "false")))
                continue;

            if (!effect.HasElements && string.IsNullOrWhiteSpace(effect.Value))
            {
                if (effect.Name == A + "alphaModFix" && ReadFraction(Attr(effect, "amt"), 1) is >= 0 and <= 1 and var fraction)
                {
                    opacity *= fraction;
                    continue;
                }
                if (includeColor && effect.Name == A + "grayscl")
                {
                    color = color with { Grayscale = true };
                    continue;
                }
                if (includeColor && !hasLuminance && effect.Name == A + "lum")
                {
                    var luminance = color with
                    {
                        Brightness = ReadFraction(Attr(effect, "bright"), 0),
                        Contrast = ReadFraction(Attr(effect, "contrast"), 0)
                    };
                    if (luminance.IsValid)
                    {
                        hasLuminance = true;
                        color = luminance;
                        continue;
                    }
                }
            }
            unsupported = true;
        }
        return (opacity < 1 ? opacity : null, color.IsIdentity ? null : color);

        static double ReadFraction(string? value, double fallback) => value is null ? fallback : value.EndsWith('%')
            ? Number(value[..^1], double.NaN) / 100 : Number(value, double.NaN) / 100_000;
    }

    internal static XElement ReadProtectedModelMarkup(string source)
    {
        if (source.Length is < 1 or > ModelMarkupLimit) throw new InvalidDataException("三维绘图属性超出预算。");
        try
        {
            using var input = new StringReader(source);
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = ModelMarkupLimit
            });
            var root = XElement.Load(reader);
            if (root.Name != Model3D + "model3d" || (string?)root.Attribute(R + "embed") != ModelAssetToken)
                throw new InvalidDataException("三维绘图缺少安全的嵌入资源标记。");
            foreach (var element in root.DescendantsAndSelf())
            {
                if (element.Ancestors().Count() > 16 || element.Name.Namespace != Model3D && element.Name.Namespace != A ||
                    element.Name.LocalName is "extLst" or "ext" && element.Name != A + "ext" ||
                    element.Nodes().Any(node => node is XProcessingInstruction) ||
                    element.Attributes().Any(attr => !attr.IsNamespaceDeclaration && (attr.Value.Length > 256 ||
                        attr.Name.Namespace != XNamespace.None && !(attr.Name == R + "embed" && (element == root ||
                            element.Name == Model3D + "blip" && element.Parent?.Name == Model3D + "raster" && attr.Value == ModelPosterToken)) ||
                        attr.Name.LocalName is "href" or "link" or "uri" or "src" || attr.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidDataException("三维绘图包含超出可保留范围的扩展或资源链接。");
            }
            return root;
        }
        catch (XmlException error) { throw new InvalidDataException("三维绘图属性无效。", error); }
    }
}
