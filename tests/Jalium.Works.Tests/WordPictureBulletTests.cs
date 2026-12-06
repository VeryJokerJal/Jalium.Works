using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordPictureBulletTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace V = "urn:schemas-microsoft-com:vml";
    private static readonly XNamespace O = "urn:schemas-microsoft-com:office:office";
    private static readonly XNamespace WP = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly byte[] Pixel = [109, 62, 228, 255];

    [Theory]
    [InlineData(null)]
    [InlineData("Purple list marker")]
    public async Task PictureLevelHasNativeRelationshipsAndSurvivesDocumentRoundTrips(string? alternateText)
    {
        var initial = Document();
        var asset = Image();
        await using var session = WordSdk.FromDocument(initial);
        var ids = initial.Paragraphs.Skip(1).Select(paragraph => paragraph.Id).ToArray();
        WordSdk.ApplyPictureBullets(session, ids, asset, alternateText);
        var typed = WordSdk.GetDocument(session);
        var bullet = TextNumbering.Resolve(typed)[ids[0]].PictureBullet!;
        Assert.Equal(asset.Id, bullet.AssetId);
        Assert.Null(typed.Paragraphs[0].Numbering);
        Assert.Equal(bullet, TextNumbering.Resolve(typed)[ids[1]].PictureBullet);
        Assert.Same(asset, typed.Assets[asset.Id]);
        Assert.True(session.Undo());
        Assert.Empty(WordSdk.GetDocument(session).Assets);
        Assert.True(session.Redo());

        foreach (var format in new[] { Format.Docx, Format.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == Format.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                var numbering = package.MainDocumentPart!.NumberingDefinitionsPart!;
                Assert.Empty(new OpenXmlValidator().Validate(numbering));
                using var part = numbering.GetStream();
                var xml = XDocument.Load(part);
                var native = Assert.Single(xml.Descendants(W + "numPicBullet"));
                Assert.Equal((string?)native.Attribute(W + "numPicBulletId"),
                    (string?)Assert.Single(xml.Descendants(W + "lvlPicBulletId")).Attribute(W + "val"));
                Assert.Equal("_x0000_t75", (string?)Assert.Single(native.Descendants(V + "shapetype")).Attribute("id"));
                var picture = Assert.Single(native.Descendants(V + "imagedata"));
                Assert.Equal(alternateText ?? "", (string?)picture.Attribute(O + "title"));
                var relation = (string)picture.Attribute(R + "id")!;
                Assert.IsType<ImagePart>(numbering.GetPartById(relation));
                Assert.Empty(package.MainDocumentPart.ImageParts);
            }
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("picture-list" + DocumentStore.Extension(format)));
            var saved = WordSdk.GetDocument(reopened);
            Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code == "DOC-NUMBERING");
            Assert.Equal(bullet, TextNumbering.Resolve(saved)[ids[0]].PictureBullet);
            Assert.Equal(asset.Bytes.ToArray(), Assert.Single(saved.Assets.Values).Bytes.ToArray());
            Assert.Equal(initial.Paragraphs.Select(paragraph => paragraph.Text), saved.Paragraphs.Select(paragraph => paragraph.Text));

            var list = saved.Paragraphs[1].Numbering!;
            WordSdk.SetListLevelPicture(reopened, list.ListId, list.Level, bullet with { Width = 12, Height = 8 });
            Assert.Equal(12, TextNumbering.Resolve(WordSdk.GetDocument(reopened))[ids[0]].PictureBullet!.Width);
        }
    }

    [Fact]
    public async Task PictureBulletRendersInFixedPagesAndRemainsInTheResourceTableAfterBodyEdits()
    {
        var initial = Document();
        var id = initial.Paragraphs[1].Id;
        var asset = Image();
        await using var session = WordSdk.FromDocument(initial);
        WordSdk.ApplyPictureBullets(session, [id], asset);
        var snapshot = session.GetSnapshot();
        var document = (TextDocument)snapshot.Document;
        var edit = new ReplaceParagraphs(document.Paragraphs.SetItem(0, document.Paragraphs[0] with { Runs = [new TextRun("Edited")] }));
        session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "picture-bullet-test", [edit]));
        Assert.Contains(asset.Id, WordSdk.GetDocument(session).Assets.Keys);

        using var output = new MemoryStream();
        await session.RenderPagePngAsync(output, new PngPageOptions(PageNumber: 1, Dpi: 144));
        var image = RasterAssetDecoder.Decode(RasterAsset.Read(output.ToArray()));
        int matches = 0;
        for (int pos = 0; pos < image.Pixels.Length; pos += 4)
            if (image.Pixels.AsSpan(pos, 4).SequenceEqual(Pixel)) matches++;
        Assert.True(matches >= 20, "The source color should appear as an actual image in the rendered page.");

        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Picture list");
        Assert.Contains("/Subtype /Image", Encoding.Latin1.GetString(pdf.Bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DrawingMarkupCanReferenceTheSameNumberingImage()
    {
        var initial = Document();
        var id = initial.Paragraphs[1].Id;
        await using var source = WordSdk.FromDocument(initial);
        WordSdk.ApplyPictureBullets(source, [id], Image());
        using var stream = new MemoryStream();
        await source.SaveCopyAsync(stream, Format.Docx);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry("word/numbering.xml")!;
            XDocument xml;
            using (var part = entry.Open()) xml = XDocument.Load(part);
            entry.Delete();
            var shape = Assert.Single(xml.Descendants(W + "numPicBullet"));
            var relationship = (string)Assert.Single(shape.Descendants(V + "imagedata")).Attribute(R + "id")!;
            shape.ReplaceNodes(new XElement(W + "drawing", new XElement(WP + "inline",
                new XElement(WP + "extent", new XAttribute("cx", 127000), new XAttribute("cy", 101600)),
                new XElement(WP + "docPr", new XAttribute("id", 1), new XAttribute("name", "Bullet"), new XAttribute("descr", "Drawing marker")),
                new XElement(A + "graphic", new XElement(A + "graphicData",
                    new XElement(A + "blip", new XAttribute(R + "embed", relationship)))))));
            using var updated = zip.CreateEntry("word/numbering.xml").Open();
            xml.Save(updated);
        }
        stream.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("drawing-bullet.docx"));
        var bullet = TextNumbering.Resolve(WordSdk.GetDocument(reopened))[id].PictureBullet!;
        Assert.Equal(new TextPictureBullet(Image().Id, 10, 8, "Drawing marker"), bullet);
    }

    [Theory]
    [InlineData(Format.Rtf)]
    [InlineData(Format.Odt)]
    public async Task EditableFormatsRetainTheListImage(Format format)
    {
        var initial = Document();
        var id = initial.Paragraphs[1].Id;
        var asset = Image();
        await using var source = WordSdk.FromDocument(initial);
        WordSdk.ApplyPictureBullets(source, [id], asset);
        using var stream = new MemoryStream();
        await source.SaveCopyAsync(stream, format);
        stream.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("picture" + DocumentStore.Extension(format)));
        var document = WordSdk.GetDocument(reopened);
        Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code is "RTF-LIST-PICTURE" or "ODT-LIST-MARKER");
        Assert.Equal(TextNumbering.Resolve(WordSdk.GetDocument(source))[id].PictureBullet,
            TextNumbering.Resolve(document)[id].PictureBullet);
        Assert.Equal(asset.Bytes.ToArray(), Assert.Single(document.Assets.Values).Bytes.ToArray());
    }

    private static TextDocument Document() =>
        new(Guid.NewGuid(), [Paragraph("Intro"), Paragraph("Picture list line one"), Paragraph("Picture list line two")],
            new PageSetup(380, 290, 32, 32, 32, 32));

    private static TextParagraph Paragraph(string text) => new(Guid.NewGuid(), [new TextRun(text)]);

    private static RasterAsset Image() =>
        RasterAsset.Read(PngPageWriter.EncodeRgba(8, 6, Enumerable.Range(0, 48).SelectMany(_ => Pixel).ToArray()));
}
