using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly XNamespace WatermarkVml = "urn:schemas-microsoft-com:vml";
    private static readonly XNamespace WatermarkOffice = "urn:schemas-microsoft-com:office:office";
    private static readonly Guid DecorationMarker = new("80277c0e-4557-4426-ae47-bf8a557c8158");

    private static string DecorationKey(int section) => $"word:page-decorations:{section}";
    private static string InheritedDecorativeHeaderKey(int section, string variant) => $"word:decorative-header:{section}:{variant}";

    private static string? ReadWordBackground(XElement root, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (Child(root, "background") is not { } background) return null;
        if (background.HasElements || Attr(background, "themeColor") is not null)
            notices.Add(Loss("DOC-PAGE-BACKGROUND", part, "渐变、主题或图片底纹仍随原件保留，可编辑底色使用其明确颜色。"));
        return HexColor(Attr(background, "color"));
    }

    private static TextPageBorder? ReadWordPageBorder(XElement? section, string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (Child(section, "pgBorders") is not { } borders || !borders.HasElements) return null;
        var edges = new[] { "top", "left", "bottom", "right" }.Select(name => Child(borders, name)).ToArray();
        if (edges.All(edge => edge is null || Attr(edge, "val") is "none" or "nil")) return null;
        var settings = edges.Select(edge => (Style: Attr(edge, "val"), Width: Integer(Attr(edge, "sz"), 4),
            Color: HexColor(Attr(edge, "color")) ?? "#000000", Distance: Integer(Attr(edge, "space")))).ToArray();
        var first = settings[0];
        string? display = Attr(borders, "display"), offset = Attr(borders, "offsetFrom");
        if (edges.Any(edge => edge is null || edge.HasElements || Attr(edge, "themeColor") is not null || PageFlag(Child(edge, "shadow"))) ||
            settings.Any(edge => edge != first) || first.Style is not ("single" or "dotted" or "dashed" or "double") ||
            first.Width is < 2 or > 96 || first.Distance is < 0 or > 31 || display is not (null or "allPages" or "firstPage" or "notFirstPage") ||
            offset is not (null or "text" or "page"))
        {
            notices.Add(Loss("DOC-PAGE-BORDER", part, "不对称、艺术或主题边框仍随原件保留。"));
            return null;
        }
        return new(first.Color, first.Width / 8d, first.Distance, first.Style switch
        {
            "double" => TextPageBorderStyle.Double, "dotted" => TextPageBorderStyle.Dotted,
            "dashed" => TextPageBorderStyle.Dashed, _ => TextPageBorderStyle.Solid
        }, display switch
        {
            "firstPage" => TextPageBorderPages.First, "notFirstPage" => TextPageBorderPages.ExceptFirst, _ => TextPageBorderPages.All
        }, offset != "page");
    }

    private static XElement? WriteWordPageBorder(TextPageBorder? border)
    {
        if (border is null) return null;
        return new XElement(W + "pgBorders", new XAttribute(W + "offsetFrom", border.OffsetFromText ? "text" : "page"),
            new XAttribute(W + "zOrder", "back"), new XAttribute(W + "display", border.Pages switch
            {
                TextPageBorderPages.First => "firstPage", TextPageBorderPages.ExceptFirst => "notFirstPage", _ => "allPages"
            }), new[] { "top", "left", "bottom", "right" }.Select(name => new XElement(W + name,
                new XAttribute(W + "val", border.Style switch
                {
                    TextPageBorderStyle.Double => "double", TextPageBorderStyle.Dotted => "dotted",
                    TextPageBorderStyle.Dashed => "dashed", _ => "single"
                }), new XAttribute(W + "sz", (int)Math.Round(border.Width * 8)), new XAttribute(W + "space", border.Distance),
                new XAttribute(W + "color", ColorValue(border.Color)))));
    }

    private sealed record HeaderWatermark(TextPageWatermark Watermark, XElement Element);

    private sealed class WordWatermarkReader(PackageReader package, WordPictureReader pictures, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        internal HeaderWatermark? Read(XElement header, string path)
        {
            HeaderWatermark? result = null;
            foreach (var item in header.Descendants().Where(item => item.Name.LocalName is "pict" or "drawing"))
            {
                var watermark = item.Name.LocalName == "pict" ? ReadLegacy(item, path) : ReadDrawing(item, path);
                if (watermark is null) continue;
                if (result is not null)
                {
                    notices.Add(Loss("DOC-WATERMARK-LAYERS", path, "多个水印图层中保留首个可识别水印。"));
                    break;
                }
                result = new(watermark, item);
            }
            return result;
        }

        private TextPageWatermark? ReadLegacy(XElement item, string header)
        {
            var shape = item.Elements(WatermarkVml + "shape").FirstOrDefault(shape =>
                (string?)shape.Attribute("id") is { } id && id.Contains("WaterMark", StringComparison.OrdinalIgnoreCase));
            if (shape is null) return null;
            string? style = (string?)shape.Attribute("style");
            double width = VmlPoints(Style(style, "width")), height = VmlPoints(Style(style, "height"));
            double rotation = Number(Style(style, "rotation"));
            double opacity = VmlOpacity((string?)shape.Element(WatermarkVml + "fill")?.Attribute("opacity"));
            if (!TextPageDecorationValidation.Dimensions(width) || !TextPageDecorationValidation.Dimensions(height) || !double.IsFinite(rotation) || Math.Abs(rotation) > 360)
                return null;
            if (shape.Element(WatermarkVml + "textpath") is { } path && (string?)path.Attribute("string") is { } value &&
                TextPageDecorationValidation.Printable(value, 120))
            {
                string? font = Style((string?)path.Attribute("style"), "font-family")?.Trim('\'', '"');
                if (font is not null && (!TextPageDecorationValidation.Printable(font, 120) || font.Contains('\''))) font = null;
                return new(value, Color: HexColor((string?)shape.Attribute("fillcolor")) ?? "#808080", Font: font, Width: width,
                    Height: height, Opacity: opacity, Rotation: rotation);
            }
            if (shape.Element(WatermarkVml + "imagedata") is { } image && RelationshipId(image) is { } relation &&
                package.Related(header, "image", relation) is { } target && pictures.LoadAsset(target) is { } asset)
            {
                if (image.Attribute("gain") is not null || image.Attribute("blacklevel") is not null)
                {
                    opacity = opacity == 1 ? .24 : opacity;
                    notices.Add(Loss("DOC-WATERMARK-WASHOUT", header, "旧版图片水印的漂白处理以透明度近似呈现。"));
                }
                return new(AssetId: asset.Id, Width: width, Height: height, Opacity: opacity, Rotation: rotation);
            }
            return null;
        }

        private TextPageWatermark? ReadDrawing(XElement item, string header)
        {
            var anchor = Child(item, "anchor");
            if (Attr(Child(anchor, "docPr"), "name") is not { } name || !name.Contains("watermark", StringComparison.OrdinalIgnoreCase) ||
                Attr(anchor, "behindDoc") is not ("1" or "true") || Child(anchor, "positionH") is not { } horizontal ||
                Child(anchor, "positionV") is not { } vertical || Attr(horizontal, "relativeFrom") != "page" || Attr(vertical, "relativeFrom") != "page" ||
                Child(horizontal, "align")?.Value != "center" || Child(vertical, "align")?.Value != "center") return null;
            var picture = Child(Child(Child(anchor, "graphic"), "graphicData"), "pic");
            var extent = Child(anchor, "extent");
            var blip = Child(Child(picture, "blipFill"), "blip");
            double width = Number(Attr(extent, "cx")) / EmuPerPoint, height = Number(Attr(extent, "cy")) / EmuPerPoint;
            double rotation = Number(Attr(Child(Child(picture, "spPr"), "xfrm"), "rot")) / 60_000;
            double opacity = Number(Attr(Child(blip, "alphaModFix"), "amt"), 100_000) / 100_000;
            if (!TextPageDecorationValidation.Dimensions(width) || !TextPageDecorationValidation.Dimensions(height) || !double.IsFinite(rotation) || Math.Abs(rotation) > 360 ||
                opacity is < .01 or > 1 || !double.IsFinite(opacity) || EmbedId(blip) is not { } relation ||
                package.Related(header, "image", relation) is not { } target || pictures.LoadAsset(target) is not { } asset) return null;
            if (blip!.Elements().Any(node => node.Name != A + "alphaModFix") || Child(Child(picture, "blipFill"), "srcRect") is not null)
                notices.Add(Loss("DOC-WATERMARK-STYLE", header, "图片水印的高级裁剪与滤镜仍随原件保留。"));
            return new(AssetId: asset.Id, Width: width, Height: height, Opacity: opacity, Rotation: rotation);
        }

        private static string? Style(string? style, string key)
        {
            if (style is null || style.Length > 8192) return null;
            foreach (var setting in style.Split(';'))
            {
                int separator = setting.IndexOf(':');
                if (separator > 0 && setting.AsSpan(0, separator).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                    return setting[(separator + 1)..].Trim();
            }
            return null;
        }

        private static double VmlPoints(string? value) => value is { } length && length.EndsWith("pt", StringComparison.OrdinalIgnoreCase)
            ? Number(length[..^2]) : 0;

        private static double VmlOpacity(string? value) => value is null ? 1 : Math.Clamp(value.EndsWith('f')
            ? Number(value[..^1], 65536) / 65536 : value.EndsWith('%') ? Number(value[..^1], 100) / 100 : Number(value, 1), .01, 1);
    }

    private static XElement WriteWordTextWatermark(TextPageWatermark watermark, int id)
    {
        var v = WatermarkVml;
        string style = FormattableString.Invariant($"position:absolute;width:{watermark.Width:0.####}pt;height:{watermark.Height:0.####}pt;rotation:{watermark.Rotation:0.####};z-index:-251654144;mso-wrap-style:none;mso-position-horizontal:center;mso-position-horizontal-relative:page;mso-position-vertical:center;mso-position-vertical-relative:page");
        var shapeType = new XElement(v + "shapetype", new XAttribute("id", "_x0000_t136"), new XAttribute("coordsize", "21600,21600"),
            new XAttribute(WatermarkOffice + "spt", "136"), new XAttribute("path", "m0,0l21600,0m0,21600l21600,21600e"),
            new XElement(v + "path", new XAttribute("textpathok", "t")), new XElement(v + "textpath", new XAttribute("on", "t"), new XAttribute("fitshape", "t")));
        var shape = new XElement(v + "shape", new XAttribute("id", $"PowerPlusWaterMarkObject{id}"), new XAttribute("type", "#_x0000_t136"),
            new XAttribute("style", style), new XAttribute("fillcolor", watermark.Color), new XAttribute("stroked", "f"),
            new XElement(v + "fill", new XAttribute("opacity", watermark.Opacity.ToString("0.#####", CultureInfo.InvariantCulture))),
            new XElement(v + "textpath", new XAttribute("string", watermark.Text!), new XAttribute("on", "t"), new XAttribute("fitshape", "t"),
                watermark.Font is { } font ? new XAttribute("style", $"font-family:'{font}'") : null));
        return new XElement(W + "r", new XElement(W + "pict", new XAttribute(XNamespace.Xmlns + "v", v),
            new XAttribute(XNamespace.Xmlns + "o", WatermarkOffice), shapeType, shape));
    }
}
