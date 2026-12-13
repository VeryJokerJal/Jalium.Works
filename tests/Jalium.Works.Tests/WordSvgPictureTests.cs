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

public sealed class WordSvgPictureTests
{
    private const string Graphic = """
        <svg xmlns="http://www.w3.org/2000/svg" width="120" height="72" viewBox="0 0 120 72">
          <rect x="0" y="0" width="120" height="72" fill="#ff0000"/>
          <rect x="60" y="0" width="60" height="72" fill="#00ff00"/>
        </svg>
        """;
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace DrawingSvg = "http://schemas.microsoft.com/office/drawing/2016/SVG/main";
    private static readonly XNamespace Relationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRelationship = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private static readonly XNamespace Link = "http://www.w3.org/1999/xlink";
    private static readonly XNamespace Fo = "urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0";

    [Theory]
    [InlineData(Format.Docx)]
    [InlineData(Format.Odt)]
    [InlineData(Format.Works)]
    public async Task KeepsTheOriginalSvgAndNativePictureProperties(Format format)
    {
        await using var word = WordSdk.Create();
        var source = SvgImageAsset.Read(Encoding.UTF8.GetBytes(Graphic));
        var paragraph = Body(word).Paragraphs[0];
        WordSdk.InsertSvgPicture(word, new(paragraph.Id, 0), source, 140, 84, "Process diagram");
        var initial = Picture(Body(word));
        Assert.NotEqual(Guid.Empty, initial.AssetId);
        var modified = initial with { Crop = new(.125, .25, .125, 0), Rotation = 27, Opacity = .5 };
        word.GetEditorSession().Execute(new SetParagraphPicture(paragraph.Id, modified));
        using var written = new MemoryStream();
        await DocumentStore.WriteCopyAsync(word.GetEditorSession(), written, format);

        if (format == Format.Docx)
        {
            var xml = Xml(written, "word/document.xml");
            Assert.Equal("50000", (string?)xml.Descendants(Drawing + "alphaModFix").Single().Attribute("amt"));
            var imageRef = Assert.Single(xml.Descendants(DrawingSvg + "svgBlip"));
            string id = imageRef.Attribute(Relationship + "embed")!.Value;
            var relationships = Xml(written, "word/_rels/document.xml.rels").Descendants(PackageRelationship + "Relationship");
            var vector = Assert.Single(relationships, item => (string?)item.Attribute("Id") == id);
            Assert.Equal(source.Bytes.ToArray(), ReadEntry(written, "word/" + vector.Attribute("Target")!.Value));
            written.Position = 0;
            using var package = WordprocessingDocument.Open(written, isEditable: false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package));
        }
        else if (format == Format.Odt)
        {
            var xml = Xml(written, "content.xml");
            Assert.Equal("50%", xml.Descendants().Attributes(Draw + "image-opacity").Single().Value);
            Assert.Equal("rect(13.5pt, 11.25pt, 0pt, 11.25pt)", xml.Descendants().Attributes(Fo + "clip").Single().Value);
            var alternatives = xml.Descendants(Draw + "image").ToArray();
            Assert.Equal(2, alternatives.Length);
            Assert.Equal("image/svg+xml", alternatives[0].Attribute(Draw + "mime-type")!.Value);
            Assert.Equal(source.Bytes.ToArray(), ReadEntry(written, alternatives[0].Attribute(Link + "href")!.Value));
            Assert.EndsWith(".png", alternatives[1].Attribute(Link + "href")!.Value);
        }

        written.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(written, new("diagram" + DocumentStore.Extension(format)));
        var picture = Picture(Body(reopened));
        Assert.Equal(initial.Id, picture.Id);
        Assert.Equal(initial.AssetId, picture.AssetId);
        Assert.Equal(source.Bytes.ToArray(), picture.Svg!.Bytes.ToArray());
        Assert.Equal("Process diagram", picture.AlternateText);
        Assert.Equal(140, picture.Width);
        Assert.Equal(84, picture.Height);
        Assert.Equal(27, picture.Rotation, 5);
        Assert.Equal(modified.Crop, picture.Crop);
        Assert.Equal(.5, picture.Opacity);
    }

    [Fact]
    public async Task LimitedSvgNoticeLocatesTheImportedPicture()
    {
        await using var word = WordSdk.Create();
        var paragraph = Body(word).Paragraphs[0];
        const string limited = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 120 72"><style>.fill{fill:#343061}</style><rect class="fill" width="120" height="72"/></svg>""";
        WordSdk.InsertSvgPicture(word, new(paragraph.Id, 0), SvgImageAsset.Read(Encoding.UTF8.GetBytes(limited)),
            140, 84, "Process diagram");
        using var output = new MemoryStream();
        await word.SaveCopyAsync(output, Format.Docx);
        output.Position = 0;

        await using var reopened = await WordSdk.OpenAsync(output, new("review.docx"));
        var finding = Assert.Single(reopened.GetCompatibilityReport().Items, item => item.Notice.Code == "DOC-SVG-PREVIEW");
        var location = Assert.Single(finding.Locations);
        Assert.True(location.CanLocate);
        Assert.Equal(new(paragraph.Id, Picture(Body(reopened)).Id), location.Target);
        Assert.Contains("Process diagram", location.Label);
    }

    [Theory]
    [InlineData(Format.Docx)]
    [InlineData(Format.Odt)]
    public async Task ExternallyLinkedVectorIsReadOnRequestAndSurvivesSaving(Format format)
    {
        var folder = Directory.CreateTempSubdirectory("works-svg-link-");
        var documentPath = Path.Combine(folder.FullName, "Design" + DocumentStore.Extension(format));
        var svgPath = Path.Combine(folder.FullName, "plan #1.svg");
        try
        {
            await File.WriteAllTextAsync(svgPath, Graphic);
            await using (var draft = WordSdk.Create())
            {
                var paragraph = Body(draft).Paragraphs[0];
                WordSdk.InsertLinkedSvgPicture(draft, new(paragraph.Id, 0), "plan%20%231.svg", 144, 90);
                await DocumentStore.SaveFileAsync(draft.GetEditorSession(), documentPath);
            }
            await using var word = await WordSdk.OpenAsync(documentPath);
            var picture = Picture(Body(word));
            Assert.True(picture.IsSvgLink);
            Assert.Equal(Guid.Empty, picture.AssetId);
            Assert.Null(picture.Svg);
            var source = await WordSdk.ReadLinkedSvgPictureAsync(picture.LinkTarget!, documentPath);
            Guid paragraphId = Body(word).Paragraphs[0].Id;
            WordSdk.UpdateLinkedSvgPicture(word, paragraphId, picture.Id, source);
            Assert.True(word.Undo());
            Assert.Null(Picture(Body(word)).Svg);
            Assert.True(word.Redo());
            await DocumentStore.SaveFileAsync(word.GetEditorSession(), documentPath);

            File.Delete(svgPath);
            await using var saved = await WordSdk.OpenAsync(documentPath);
            var cached = Picture(Body(saved));
            Assert.True(cached.IsSvgLink);
            Assert.Equal("plan%20%231.svg", cached.LinkTarget);
            Assert.Equal(source.Bytes.ToArray(), cached.Svg!.Bytes.ToArray());
            Assert.NotEqual(Guid.Empty, cached.AssetId);
            WordSdk.EmbedLinkedPicture(saved, Body(saved).Paragraphs[0].Id, cached.Id);
            var embedded = Picture(Body(saved));
            Assert.Null(embedded.LinkTarget);
            Assert.False(embedded.IsSvgLink);
            Assert.Equal(source.Bytes.ToArray(), embedded.Svg!.Bytes.ToArray());
        }
        finally
        {
            File.Delete(documentPath);
            File.Delete(svgPath);
            folder.Delete();
        }
    }

    [Fact]
    public async Task SvgOnlyPictureUsesVectorPdfAndComposesOpacityOnceInPng()
    {
        var source = SvgImageAsset.Read(Encoding.UTF8.GetBytes(Graphic));
        var picture = new TextPicture(Guid.NewGuid(), Guid.Empty, 120, 72)
        {
            Svg = source, Opacity = .5,
            Anchor = new(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page,
                X: 40, Y: 50, Wrap: TextPictureWrap.InFrontOfText)
        };
        var paragraph = new TextParagraph(Guid.NewGuid(), [TextRun.FromPicture(picture), new("Vector report")]);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup(240, 180, 24, 24, 24, 24));
        var session = new DocumentSession(document);
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(session.Snapshot, png, new(PageNumber: 1, Dpi: 72));
        using var raster = SKBitmap.Decode(png.ToArray());
        var overlap = raster.GetPixel(128, 66);
        Assert.InRange(overlap.Red, (byte)125, (byte)129);
        Assert.Equal(255, overlap.Green);
        Assert.InRange(overlap.Blue, (byte)125, (byte)129);
        Assert.Equal(SKColors.White, raster.GetPixel(161, 66));

        var output = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Vector report");
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(output.Bytes);
        var page = pdf.GetPage(1);
        Assert.Empty(page.GetImages());
        Assert.Contains("Vector", page.GetWords().Select(word => word.Text));
    }

    [Fact]
    public async Task RasterPictureOpacityRoundTripsAndRendersWithoutChangingImageBytes()
    {
        using var bitmap = new SKBitmap(32, 16);
        bitmap.Erase(SKColors.Red);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var asset = RasterAsset.Read(encoded.ToArray());
        var inline = new TextPicture(Guid.NewGuid(), asset.Id, 100, 50)
        {
            Opacity = .25,
            Anchor = new(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page,
                X: 48, Y: 48, Wrap: TextPictureWrap.InFrontOfText)
        };
        var paragraph = new TextParagraph(Guid.NewGuid(), [TextRun.FromPicture(inline)]);
        var doc = new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup(240, 180, 24, 24, 24, 24))
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset)
        };
        var session = new DocumentSession(doc);
        using var written = new MemoryStream();
        await DocumentStore.WriteCopyAsync(session, written, Format.Docx);
        written.Position = 0;
        var reopened = await DocumentStore.OpenAsync(written, "dimmed.docx");
        var body = (TextDocument)reopened.Snapshot.Document;
        Assert.Equal(.25, Picture(body).Opacity);
        Assert.Equal(asset.Bytes.ToArray(), body.Assets[asset.Id].Bytes.ToArray());
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(reopened.Snapshot, png, new(PageNumber: 1, Dpi: 72));
        using var rendered = SKBitmap.Decode(png.ToArray());
        var color = rendered.GetPixel(72, 68);
        Assert.Equal(255, color.Red);
        Assert.InRange(color.Green, (byte)190, (byte)193);
        Assert.InRange(color.Blue, (byte)190, (byte)193);
    }

    private static TextDocument Body(WorksSession session) => (TextDocument)session.GetSnapshot().Document;
    private static TextPicture Picture(TextDocument doc) => Assert.Single(doc.Paragraphs
        .SelectMany(paragraph => paragraph.Runs).Select(run => run.Picture).OfType<TextPicture>());

    private static XDocument Xml(MemoryStream stream, string entry) => XDocument.Load(new MemoryStream(ReadEntry(stream, entry)));

    private static byte[] ReadEntry(MemoryStream stream, string entry)
    {
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        using var part = zip.GetEntry(entry)!.Open();
        using var bytes = new MemoryStream();
        part.CopyTo(bytes);
        return bytes.ToArray();
    }
}
