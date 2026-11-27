using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly string[] PageBandTags = ["oddHeader", "oddFooter", "evenHeader", "evenFooter", "firstHeader", "firstFooter"];
    private static readonly string[] PageBandPictureSuffixes = ["H", "F", "HEVEN", "FEVEN", "HFIRST", "FFIRST"];

    private static WorksheetPageBands? ReadWorksheetPageBands(PackageReader package, XElement sheet, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var source = Child(sheet, "headerFooter");
        var drawing = Child(sheet, "legacyDrawingHF");
        if (source is null && drawing is null) return null;
        bool malformed = false, missingImage = false, unsupportedFormat = false;
        var pictures = ReadWorksheetPageBandPictures(package, drawing, part, out bool unsupportedPictures);
        if (source is not null && (!HasOnlyAttributes(source, "differentFirst", "differentOddEven", "scaleWithDoc", "alignWithMargins") ||
            source.Elements().Any(item => !PageBandTags.Contains(item.Name.LocalName))))
            malformed = true;
        var result = new WorksheetPageBands
        {
            Header = ReadBand(0), Footer = ReadBand(1), EvenHeader = ReadBand(2), EvenFooter = ReadBand(3),
            FirstHeader = ReadBand(4), FirstFooter = ReadBand(5),
            DifferentFirst = Flag("differentFirst", false), DifferentOddEven = Flag("differentOddEven", false),
            ScaleWithDocument = Flag("scaleWithDoc", true), AlignWithMargins = Flag("alignWithMargins", true)
        };
        if (missingImage || unsupportedPictures || pictures.Count > 0)
            notices.Add(Loss("XLS-BAND-IMAGE", part, "部分页眉页脚图片或图片效果只能保留在原工作簿中。"));
        if (malformed)
            notices.Add(Loss("XLS-BAND-TEMPLATE", part, "部分页眉页脚结构或超过 255 字符的模板只能保留在原工作簿中。"));
        if (unsupportedFormat)
            notices.Add(new("XLS-BAND-FORMAT", part, CompatibilityImpact.Limited,
                "页眉页脚保留源格式代码。固定页输出简化主题字体、主题颜色、上下标及其他扩展格式。"));
        return result;

        bool Flag(string name, bool defaultValue)
        {
            var value = Attr(source, name);
            if (value is null) return defaultValue;
            if (value is "1" or "true") return true;
            if (value is not ("0" or "false")) malformed = true;
            return false;
        }

        WorksheetPageBand? ReadBand(int slot)
        {
            var entries = Items(source, PageBandTags[slot]).Take(2).ToArray();
            if (entries.Length == 0) return null;
            var item = entries[0];
            string text = DecodeSpreadsheetText(item.Value);
            if (entries.Length != 1 || item.HasElements || text.Length > WorksheetPageBandCodes.MaximumCodeLength)
            {
                malformed = true;
                return null;
            }
            var band = WorksheetPageBandCodes.Split(text);
            if (band.ToExcel().Length > WorksheetPageBandCodes.MaximumCodeLength) { malformed = true; return null; }
            try { System.Xml.XmlConvert.VerifyXmlChars(text); }
            catch (System.Xml.XmlException) { malformed = true; return null; }
            unsupportedFormat |= WorksheetPageBandCodes.HasUnsupportedFormatting(band.Left) ||
                WorksheetPageBandCodes.HasUnsupportedFormatting(band.Center) || WorksheetPageBandCodes.HasUnsupportedFormatting(band.Right);
            return band with
            {
                LeftImage = ReadImage("L", band.Left), CenterImage = ReadImage("C", band.Center), RightImage = ReadImage("R", band.Right)
            };

            WorksheetPageBandImage? ReadImage(string prefix, string codes)
            {
                if (!WorksheetPageBandCodes.HasPicture(codes)) return null;
                if (pictures.Remove(prefix + PageBandPictureSuffixes[slot], out var image)) return image;
                missingImage = true;
                return null;
            }
        }
    }

    private static Dictionary<string, WorksheetPageBandImage> ReadWorksheetPageBandPictures(PackageReader package, XElement? drawing,
        string part, out bool incomplete)
    {
        var results = new Dictionary<string, WorksheetPageBandImage>(StringComparer.OrdinalIgnoreCase);
        incomplete = false;
        if (drawing is null) return results;
        if (RelationshipId(drawing) is not { } relation || package.Related(part, "vmlDrawing", relation) is not { } path ||
            OptionalNoteXml(package, path) is not { } markup)
        {
            incomplete = true;
            return results;
        }
        long bytes = 0;
        foreach (var shape in markup.Elements())
        {
            package.CheckCancellation();
            if (shape.Name == NoteVml + "shapetype" || shape.Name == NoteOffice + "shapelayout") continue;
            var image = shape.Element(NoteVml + "imagedata");
            string? position = Attr(shape, "id");
            string? imageRelation = (string?)image?.Attribute(NoteOffice + "relid") ?? RelationshipId(image);
            if (shape.Name != NoteVml + "shape" || position is not { Length: >= 2 } ||
                char.ToUpperInvariant(position[0]) is not ('L' or 'C' or 'R') ||
                !PageBandPictureSuffixes.Contains(position[1..], StringComparer.OrdinalIgnoreCase) ||
                imageRelation is null || package.Related(path, "image", imageRelation) is not { } assetPart ||
                results.ContainsKey(position))
            {
                incomplete = true;
                continue;
            }
            try
            {
                var asset = package.ReadRaster(assetPart);
                if (bytes + asset.Bytes.Length > RasterAsset.MaximumTotalBytes) { incomplete = true; continue; }
                string style = Attr(shape, "style") ?? "";
                double width = VmlDimension(style, "width", asset.PixelWidth * .75);
                double height = VmlDimension(style, "height", asset.PixelHeight * .75);
                var crop = new ImageCrop(VmlCrop(Attr(image, "cropleft")), VmlCrop(Attr(image, "croptop")),
                    VmlCrop(Attr(image, "cropright")), VmlCrop(Attr(image, "cropbottom")));
                if (width is < 1 or > 1440 || height is < 1 or > 1440 || !crop.IsValid)
                { incomplete = true; continue; }
                bool pictureEffects = image!.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                    attribute.Name.LocalName is not ("relid" or "id" or "title" or "cropleft" or "croptop" or "cropright" or "cropbottom"));
                incomplete |= pictureEffects || VmlDimension(style, "margin-left", 0) != 0 || VmlDimension(style, "margin-top", 0) != 0;
                results.Add(position, new(asset, width, height, crop == new ImageCrop(0, 0, 0, 0) ? null : crop));
                bytes += asset.Bytes.Length;
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException) { incomplete = true; }
        }
        return results;
    }

    private static double VmlDimension(string style, string name, double fallback)
    {
        foreach (string item in style.Split(';', StringSplitOptions.TrimEntries))
        {
            int separator = item.IndexOf(':');
            if (separator < 0 || !item.AsSpan(0, separator).Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            var value = item.AsSpan(separator + 1).Trim();
            double scale = value.EndsWith("pt", StringComparison.OrdinalIgnoreCase) ? 1 :
                value.EndsWith("px", StringComparison.OrdinalIgnoreCase) ? .75 : 0;
            if (scale == 0) return value.SequenceEqual("0") ? 0 : fallback;
            if (double.TryParse(value[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double points) && double.IsFinite(points))
                return points * scale;
        }
        return fallback;
    }

    private static double VmlCrop(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double scale = text.EndsWith('f') ? 65536 : text.EndsWith('%') ? 100 : 1;
        var value = scale == 1 ? text.AsSpan() : text.AsSpan(0, text.Length - 1);
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed / scale : double.NaN;
    }

    private static XElement? WriteWorksheetPageBands(WorksheetPageBands? settings)
    {
        if (settings is null) return null;
        return new XElement(S + "headerFooter", new XAttribute("differentFirst", settings.DifferentFirst),
            new XAttribute("differentOddEven", settings.DifferentOddEven), new XAttribute("scaleWithDoc", settings.ScaleWithDocument),
            new XAttribute("alignWithMargins", settings.AlignWithMargins), settings.All().Select((band, index) =>
                band is null ? null : Literal(S + PageBandTags[index], EncodeSpreadsheetText(band.ToExcel()).Replace("\n", "_x000A_", StringComparison.Ordinal))));
    }

    private static XElement? WriteWorksheetPageBandPictures(PackageWriter package, WorksheetPageBands? settings, int sheetOrdinal,
        List<(string Id, string Type, string Target)> worksheetRelationships)
    {
        if (settings is null) return null;
        var positions = new List<(string Slot, WorksheetPageBandImage Image)>();
        int bandIndex = 0;
        foreach (var band in settings.All())
        {
            string suffix = PageBandPictureSuffixes[bandIndex++];
            if (band?.LeftImage is { } left) positions.Add(("L" + suffix, left));
            if (band?.CenterImage is { } center) positions.Add(("C" + suffix, center));
            if (band?.RightImage is { } right) positions.Add(("R" + suffix, right));
        }
        if (positions.Count == 0) return null;

        string filename = $"drawings/vmlDrawingHF{sheetOrdinal + 1}.vml";
        const string relationship = "rIdHeaderFooterImages";
        worksheetRelationships.Add((relationship, "vmlDrawing", "../" + filename));
        int block = 8192 + sheetOrdinal;
        var body = new XElement("xml", new XAttribute(XNamespace.Xmlns + "v", NoteVml), new XAttribute(XNamespace.Xmlns + "o", NoteOffice),
            new XElement(NoteOffice + "shapelayout", new XAttribute(NoteVml + "ext", "edit"),
                new XElement(NoteOffice + "idmap", new XAttribute(NoteVml + "ext", "edit"), new XAttribute("data", block))),
            VmlImageShapeType());
        var imageRelationships = new List<(string Id, string Type, string Target)>();
        foreach (var (slot, image) in positions)
        {
            string media = package.Raster("xl/media", image.Asset);
            string id = "rId" + slot;
            imageRelationships.Add((id, "image", "../media/" + media));
            string style = FormattableString.Invariant($"position:absolute;margin-left:0;margin-top:0;width:{image.Width:R}pt;height:{image.Height:R}pt;z-index:1");
            body.Add(new XElement(NoteVml + "shape", new XAttribute("id", slot),
                new XAttribute(NoteOffice + "spid", "_x0000_s" + (block * 1024 + imageRelationships.Count).ToString(CultureInfo.InvariantCulture)),
                new XAttribute("type", "#_x0000_t75"), new XAttribute("style", style),
                new XElement(NoteVml + "imagedata", new XAttribute(NoteOffice + "relid", id),
                    image.Crop is { } crop ? WriteVmlCrop(crop) : null),
                new XElement(NoteOffice + "lock", new XAttribute(NoteVml + "ext", "edit"), new XAttribute("rotation", "t"))));
        }
        string part = "xl/" + filename;
        package.Add(part, body, "application/vnd.openxmlformats-officedocument.vmlDrawing");
        package.Relationships(part, imageRelationships, []);
        return new XElement(S + "legacyDrawingHF", new XAttribute(R + "id", relationship));
    }

    private static XElement VmlImageShapeType() => new(NoteVml + "shapetype", new XAttribute("id", "_x0000_t75"),
        new XAttribute("coordsize", "21600,21600"), new XAttribute(NoteOffice + "spt", 75),
        new XAttribute(NoteOffice + "preferrelative", "t"), new XAttribute("path", "m@4@5l@4@11@9@11@9@5xe"),
        new XAttribute("filled", "f"), new XAttribute("stroked", "f"),
        new XElement(NoteVml + "stroke", new XAttribute("joinstyle", "miter")),
        new XElement(NoteVml + "formulas",
            new[] { "if lineDrawn pixelLineWidth 0", "sum @0 1 0", "sum 0 0 @1", "prod @2 1 2",
                "prod @3 21600 pixelWidth", "prod @3 21600 pixelHeight", "sum @0 0 1", "prod @6 1 2",
                "prod @7 21600 pixelWidth", "sum @8 21600 0", "prod @7 21600 pixelHeight", "sum @10 21600 0" }
            .Select(value => new XElement(NoteVml + "f", new XAttribute("eqn", value)))),
        new XElement(NoteVml + "path", new XAttribute(NoteOffice + "extrusionok", "f"), new XAttribute("gradientshapeok", "t"),
            new XAttribute(NoteOffice + "connecttype", "rect")),
        new XElement(NoteOffice + "lock", new XAttribute(NoteVml + "ext", "edit"), new XAttribute("aspectratio", "t")));

    private static IEnumerable<XAttribute> WriteVmlCrop(ImageCrop crop)
    {
        yield return Fraction("cropleft", crop.Left);
        yield return Fraction("croptop", crop.Top);
        yield return Fraction("cropright", crop.Right);
        yield return Fraction("cropbottom", crop.Bottom);
        static XAttribute Fraction(string key, double value) => new(key, value.ToString("R", CultureInfo.InvariantCulture));
    }
}
