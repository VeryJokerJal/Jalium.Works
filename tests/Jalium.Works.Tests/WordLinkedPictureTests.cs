using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordLinkedPictureTests
{
    private const string RelativeSource = "art/project%20plan.png";
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Relationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRelationship = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private static readonly XNamespace Link = "http://www.w3.org/1999/xlink";
    private static readonly XNamespace Fo = "urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0";

    [Theory]
    [InlineData(Format.Docx)]
    [InlineData(Format.Odt)]
    [InlineData(Format.Works)]
    public async Task LinkedPictureRoundTripsWithItsPreviewAndLayout(Format format)
    {
        await using var session = WordSdk.Create();
        var original = PictureBytes(SKColors.Indigo);
        var paragraph = Body(session).Paragraphs[0];
        WordSdk.InsertLinkedPicture(session, new(paragraph.Id, 0), RelativeSource, 144, 72, original, "Project plan");
        var anchored = Picture(Body(session)) with
        {
            Crop = new(.125, .25, .125, 0),
            Rotation = 18,
            Anchor = new(X: 42, Y: 19, DistanceLeft: 6, DistanceRight: 9)
        };
        session.GetEditorSession().Execute(new SetParagraphPicture(paragraph.Id, anchored));

        using var written = new MemoryStream();
        await DocumentStore.WriteCopyAsync(session.GetEditorSession(), written, format);
        switch (format)
        {
            case Format.Docx:
                var blip = Xml(written, "word/document.xml").Descendants(Drawing + "blip").Single();
                Assert.NotNull(blip.Attribute(Relationship + "embed"));
                var id = blip.Attribute(Relationship + "link")!.Value;
                var edge = Assert.Single(Xml(written, "word/_rels/document.xml.rels").Descendants(PackageRelationship + "Relationship"),
                    item => (string?)item.Attribute("Id") == id);
                Assert.Equal("External", (string?)edge.Attribute("TargetMode"));
                Assert.Equal(RelativeSource, (string?)edge.Attribute("Target"));
                Assert.EndsWith("/image", (string?)edge.Attribute("Type"));
                written.Position = 0;
                using (var package = WordprocessingDocument.Open(written, isEditable: false))
                    Assert.Empty(new OpenXmlValidator().Validate(package));
                break;
            case Format.Odt:
                var images = Xml(written, "content.xml").Descendants(Draw + "image").ToArray();
                Assert.Equal(2, images.Length);
                Assert.Equal("../" + RelativeSource, (string?)images[0].Attribute(Link + "href"));
                Assert.StartsWith("Pictures/", (string?)images[1].Attribute(Link + "href"));
                break;
        }

        written.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(written, new("plan" + DocumentStore.Extension(format)));
        var restored = Picture(Body(reopened));
        Assert.Equal(anchored.Id, restored.Id);
        Assert.Equal(anchored.LinkTarget, restored.LinkTarget);
        Assert.Equal(anchored.Width, restored.Width);
        Assert.Equal(anchored.Height, restored.Height);
        Assert.Equal(anchored.Rotation, restored.Rotation, 5);
        Assert.Equal(anchored.Crop, restored.Crop);
        Assert.Equal(anchored.Anchor!.X, restored.Anchor!.X, 5);
        Assert.Equal(anchored.Anchor.Y, restored.Anchor.Y, 5);
        Assert.Equal(anchored.AlternateText, restored.AlternateText);
        Assert.Equal(original.Bytes.ToArray(), Body(reopened).Assets[original.Id].Bytes.ToArray());
    }

    [Theory]
    [InlineData(Format.Docx)]
    [InlineData(Format.Odt)]
    public async Task LocalLinkLoadsOnRequestAndSupportsUpdatesUndoAndEmbedding(Format format)
    {
        var folder = Directory.CreateTempSubdirectory("works-picture-link-");
        var documentPath = Path.Combine(folder.FullName, "Plan" + DocumentStore.Extension(format));
        var imagePath = Path.Combine(folder.FullName, "project #1%.png");
        try
        {
            var preview = PictureBytes(SKColors.Green);
            await File.WriteAllBytesAsync(imagePath, preview.Bytes.ToArray());
            await using (var created = WordSdk.Create())
            {
                var paragraph = Body(created).Paragraphs[0];
                WordSdk.InsertLinkedPicture(created, new(paragraph.Id, 0), "project%20%231%25.png", 120, 72,
                    alternateText: "Site plan");
                await DocumentStore.SaveFileAsync(created.GetEditorSession(), documentPath);
            }

            await using var session = await WordSdk.OpenAsync(documentPath);
            var picture = Picture(Body(session));
            var paragraphId = Body(session).Paragraphs[0].Id;
            Assert.Equal(Guid.Empty, picture.AssetId);
            Assert.Empty(Body(session).Assets);
            Assert.False(DocumentStore.PreviewSave(session.GetEditorSession(), documentPath).RequiresConfirmation);

            var read = await WordSdk.ReadLinkedPictureAsync(picture.LinkTarget!, documentPath);
            Assert.Equal(preview.Bytes.ToArray(), read.Bytes.ToArray());
            WordSdk.UpdateLinkedPicture(session, paragraphId, picture.Id, read);
            Assert.Equal(preview.Id, Picture(Body(session)).AssetId);

            var second = PictureBytes(SKColors.Orange);
            await File.WriteAllBytesAsync(imagePath, second.Bytes.ToArray());
            WordSdk.UpdateLinkedPicture(session, paragraphId, picture.Id,
                await WordSdk.ReadLinkedPictureAsync(picture.LinkTarget!, documentPath));
            Assert.Equal(second.Id, Picture(Body(session)).AssetId);
            Assert.True(session.Undo());
            Assert.Equal(preview.Id, Picture(Body(session)).AssetId);
            Assert.True(session.Redo());
            Assert.Equal(second.Id, Picture(Body(session)).AssetId);

            await DocumentStore.SaveFileAsync(session.GetEditorSession(), documentPath);
            await using (var saved = await WordSdk.OpenAsync(documentPath))
            {
                Assert.Equal(picture.LinkTarget, Picture(Body(saved)).LinkTarget);
                Assert.Equal(picture.Width, Picture(Body(saved)).Width);
                Assert.Equal(picture.AlternateText, Picture(Body(saved)).AlternateText);
                Assert.Equal(second.Bytes.ToArray(), Body(saved).Assets[second.Id].Bytes.ToArray());
            }

            File.Delete(imagePath);
            await Assert.ThrowsAsync<FileNotFoundException>(() => WordSdk.ReadLinkedPictureAsync(picture.LinkTarget!, documentPath));
            Assert.Equal(second.Id, Picture(Body(session)).AssetId);
            WordSdk.EmbedLinkedPicture(session, paragraphId, picture.Id);
            Assert.Null(Picture(Body(session)).LinkTarget);
            Assert.Equal(second.Id, Picture(Body(session)).AssetId);
            Assert.True(session.Undo());
            Assert.Equal(picture.LinkTarget, Picture(Body(session)).LinkTarget);
        }
        finally
        {
            File.Delete(imagePath);
            File.Delete(documentPath);
            folder.Delete();
        }
    }

    [Fact]
    public async Task OdtsAbsoluteCropSurvivesWithoutPreviewAndResolvesWhenRefreshed()
    {
        using var written = new MemoryStream();
        await using var session = WordSdk.Create();
        var paragraph = Body(session).Paragraphs[0];
        var physical = new TextPictureSourceCrop(3, 2, 1, 4);
        var link = new TextPicture(Guid.NewGuid(), Guid.Empty, 120, 80) { LinkTarget = RelativeSource, SourceCrop = physical };
        session.GetEditorSession().Execute(new SetParagraphPicture(paragraph.Id, link, 0));
        await DocumentStore.WriteCopyAsync(session.GetEditorSession(), written, Format.Odt);
        Assert.Contains(Xml(written, "content.xml").Descendants().Attributes(Fo + "clip"),
            clip => clip.Value == "rect(2pt, 1pt, 4pt, 3pt)");

        written.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(written, new("clip.odt"));
        var missing = Picture(Body(reopened));
        Assert.Equal(physical, missing.SourceCrop);
        Assert.Null(missing.Crop);
        Assert.False(DocumentStore.PreviewSave(reopened.GetEditorSession(), Format.Odt).RequiresConfirmation);
        Assert.True(DocumentStore.PreviewSave(reopened.GetEditorSession(), Format.Docx).RequiresConfirmation);

        var asset = PictureBytes(SKColors.SteelBlue);
        WordSdk.UpdateLinkedPicture(reopened, Body(reopened).Paragraphs[0].Id, missing.Id, asset);
        var ready = Picture(Body(reopened));
        Assert.Null(ready.SourceCrop);
        Assert.Equal(new ImageCrop(3d / 48, 2d / 24, 1d / 48, 4d / 24), ready.Crop);
        Assert.Equal(missing.Width, ready.Width);
    }

    [Fact]
    public async Task MissingSourceRendersItsFrameAndExportsSafeRichTextFallback()
    {
        var picture = new TextPicture(Guid.NewGuid(), Guid.Empty, 90, 50, AlternateText: "Plan image")
        {
            LinkTarget = "https://example.test/plan.png",
            Anchor = new(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page,
                X: 48, Y: 40, Wrap: TextPictureWrap.InFrontOfText)
        };
        var paragraph = new TextParagraph(Guid.NewGuid(), [TextRun.FromPicture(picture), new("Searchable report")]);
        var session = new DocumentSession(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup(240, 180, 24, 24, 24, 24)));
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(session.Snapshot, png, new(PageNumber: 1, Dpi: 72));
        using var raster = SKBitmap.Decode(png.ToArray());
        Assert.Equal(new SKColor(243, 246, 244), raster.GetPixel(58, 50));
        Assert.Equal(SKColors.White, raster.GetPixel(139, 50));

        var artifact = await DocumentOutput.RenderPdfAsync(session.Snapshot, "Linked picture");
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(artifact.Bytes);
        Assert.Contains("Searchable", pdf.GetPage(1).GetWords().Select(word => word.Text));
        Assert.Empty(pdf.GetPage(1).GetImages());

        using var rtf = new MemoryStream();
        Assert.True(DocumentStore.PreviewSave(session, Format.Rtf).RequiresConfirmation);
        await DocumentStore.WriteCopyAsync(session, rtf, Format.Rtf, allowLoss: true);
        rtf.Position = 0;
        var fallback = await DocumentStore.OpenAsync(rtf, "fallback.rtf");
        Assert.Contains("Plan image", ((TextDocument)fallback.Snapshot.Document).Paragraphs[0].Text);
    }

    private static TextDocument Body(WorksSession session) => (TextDocument)session.GetSnapshot().Document;
    private static TextPicture Picture(TextDocument body) => Assert.Single(body.Paragraphs.SelectMany(item => item.Runs)
        .Select(item => item.Picture).OfType<TextPicture>());

    private static RasterAsset PictureBytes(SKColor color)
    {
        using var bitmap = new SKBitmap(64, 32);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return RasterAsset.Read(data.ToArray());
    }

    private static XDocument Xml(MemoryStream stream, string entry)
    {
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        using var part = archive.GetEntry(entry)!.Open();
        return XDocument.Load(part);
    }
}
