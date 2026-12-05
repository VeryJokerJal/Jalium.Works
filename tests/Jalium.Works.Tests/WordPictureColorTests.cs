using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordPictureColorTests
{
    private static readonly PictureColorAdjustments Adjustments = new(.125, -.2, Grayscale: true);
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";

    [Theory]
    [InlineData(Format.Docx)]
    [InlineData(Format.Odt)]
    [InlineData(Format.Works)]
    public async Task KeepsEditableColorsAndUnmodifiedLinkedPreviewWhenResized(Format format)
    {
        await using var word = WordSdk.Create();
        var asset = CreateRaster();
        Guid paragraph = Body(word).Paragraphs[0].Id;
        WordSdk.InsertLinkedPicture(word, new(paragraph, 0), "diagram%20source.png", 80, 60, asset, "Red proof");
        var initial = Picture(word);
        WordSdk.SetPictureColor(word, paragraph, initial.Id, Adjustments);
        Assert.True(word.Undo());
        Assert.Null(Picture(word).ColorAdjustments);
        Assert.True(word.Redo());
        Assert.Equal(Adjustments, Picture(word).ColorAdjustments);
        var crop = new ImageCrop(.125, 0, .125, .25);
        WordSdk.UpdateLinkedPicture(word, paragraph, initial.Id, asset);
        word.GetEditorSession().Execute(new SetParagraphPicture(paragraph, Picture(word) with { Width = 112, Crop = crop }));

        using var written = new MemoryStream();
        await DocumentStore.WriteCopyAsync(word.GetEditorSession(), written, format);
        if (format == Format.Docx)
        {
            var native = OpenXml(written, "word/document.xml");
            var luminance = Assert.Single(native.Descendants(Drawing + "lum"));
            Assert.Equal("12500", (string?)luminance.Attribute("bright"));
            Assert.Equal("-20000", (string?)luminance.Attribute("contrast"));
            Assert.Single(native.Descendants(Drawing + "grayscl"));
            written.Position = 0;
            using var package = WordprocessingDocument.Open(written, isEditable: false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package));
        }
        if (format == Format.Odt)
        {
            var native = OpenXml(written, "content.xml");
            Assert.Equal("12.5%", native.Descendants().Attributes(Draw + "luminance").Single().Value);
            Assert.Equal("-20%", native.Descendants().Attributes(Draw + "contrast").Single().Value);
            Assert.Equal("greyscale", native.Descendants().Attributes(Draw + "color-mode").Single().Value);
        }

        written.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(written, new("Picture" + DocumentStore.Extension(format)));
        var restored = Picture(reopened);
        Assert.Equal(Adjustments, restored.ColorAdjustments);
        Assert.Equal(112, restored.Width);
        Assert.Equal("diagram%20source.png", restored.LinkTarget);
        Assert.Equal("Red proof", restored.AlternateText);
        Assert.Equal(crop, restored.Crop);
        Assert.Equal(asset.Bytes.ToArray(), Body(reopened).Assets[restored.AssetId].Bytes.ToArray());

        WordSdk.SetPictureColor(reopened, Body(reopened).Paragraphs[0].Id, restored.Id, default);
        Assert.Null(Picture(reopened).ColorAdjustments);
        Assert.True(reopened.Undo());
        Assert.Equal(Adjustments, Picture(reopened).ColorAdjustments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportsTwoUsesOfOneSourceWithIndependentColors(bool vector)
    {
        var asset = vector ? null : CreateRaster();
        var svg = vector ? SvgImageAsset.Read(Encoding.UTF8.GetBytes("""
            <svg xmlns="http://www.w3.org/2000/svg" width="80" height="50">
              <rect width="80" height="50" fill="#ff0000"/>
            </svg>
            """)) : null;
        var original = new TextPicture(Guid.NewGuid(), asset?.Id ?? Guid.Empty, 80, 50)
        {
            Svg = svg,
            Anchor = new(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page, 38, 48,
                Wrap: TextPictureWrap.InFrontOfText)
        };
        var gray = original with
        {
            Id = Guid.NewGuid(),
            Anchor = original.Anchor with { X = 135 },
            ColorAdjustments = new(.2, Grayscale: true)
        };
        var paragraph = new TextParagraph(Guid.NewGuid(), [TextRun.FromPicture(original), TextRun.FromPicture(gray)]);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup(240, 180, 24, 24, 24, 24))
        {
            Assets = asset is null ? ImmutableDictionary<Guid, RasterAsset>.Empty :
                ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset)
        };
        var session = new DocumentSession(document);
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(session.Snapshot, png, new(PageNumber: 1, Dpi: 72));
        using var rendered = SKBitmap.Decode(png.ToArray());
        Assert.Equal(SKColors.Red, rendered.GetPixel(60, 65));
        Assert.Equal(new SKColor(105, 105, 105), rendered.GetPixel(160, 65));

        var output = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Picture color");
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(output.Bytes);
        var images = pdf.GetPage(1).GetImages().ToArray();
        if (vector)
        {
            Assert.Empty(images);
            return;
        }
        Assert.Equal(2, images.Length);
        var pixels = images.Select(image =>
        {
            Assert.True(image.TryGetPng(out var imageBytes));
            using var decoded = SKBitmap.Decode(imageBytes);
            return decoded.GetPixel(5, 5);
        }).ToArray();
        Assert.Contains(SKColors.Red, pixels);
        Assert.Contains(new SKColor(105, 105, 105), pixels);
    }

    [Fact]
    public async Task RejectsOutOfRangeAdjustmentsWithoutChangingDocument()
    {
        await using var word = WordSdk.Create();
        Guid paragraph = Body(word).Paragraphs[0].Id;
        WordSdk.InsertLinkedPicture(word, new(paragraph, 0), "diagram.png", 80, 60);
        var initial = Picture(word);
        long revision = word.GetSnapshot().Revision;
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WordSdk.SetPictureColor(word, paragraph, initial.Id, new(.5, double.NaN)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WordSdk.SetPictureColor(word, paragraph, initial.Id, new(1.01)));
        Assert.Equal(initial, Picture(word));
        Assert.Equal(revision, word.GetSnapshot().Revision);
    }

    private static RasterAsset CreateRaster()
    {
        using var bitmap = new SKBitmap(32, 24);
        bitmap.Erase(SKColors.Red);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return RasterAsset.Read(png.ToArray());
    }

    private static TextDocument Body(WorksSession word) => (TextDocument)word.GetSnapshot().Document;
    private static TextPicture Picture(WorksSession word) => Assert.Single(Body(word).Paragraphs
        .SelectMany(paragraph => paragraph.Runs).Select(run => run.Picture).OfType<TextPicture>());

    private static XDocument OpenXml(MemoryStream stream, string entry)
    {
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        using var part = zip.GetEntry(entry)!.Open();
        return XDocument.Load(part);
    }
}
