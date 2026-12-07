using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationPictureBulletTests
{
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace OdfText = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task InheritedAndLocalPicturesKeepTheirOwnPackagePartAndUndoHistory(WorksFormat format)
    {
        await using var session = PowerPointSdk.Create();
        var inherited = Picture(220, 35, 67);
        var layoutPicture = Picture(0, 127, 80);
        var inactive = Picture(30, 50, 140);
        var replacement = Picture(170, 80, 0);
        var design = PowerPointSdk.CreateDesign(session);
        var master = design.Masters[0] with { BodyStyle = new() { Paragraphs = StyleAt(0, inherited) } };
        var layout = design.Layouts[1];
        var body = layout.Placeholders.Single(item => item.Index == 1);
        layout = layout with { Placeholders = layout.Placeholders.Replace(body,
            body with { Formatting = body.Formatting with { Paragraphs = StyleAt(1, layoutPicture) } }) };
        design = design with { Masters = [master], Layouts = [layout], DefaultParagraphs = StyleAt(8, inactive) };
        PowerPointSdk.SetDesignWithPictures(session, design, [inherited, layoutPicture, inactive], layout.Id);
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(30, 60, 360, 170), PointSize: 32)
        {
            Design = new(1, "obj", SlideInheritedFormatting.All) { TextBody = new() }
        };
        var contents = new SlideRichText([
            SlideRichParagraph.FromPlainText("Inherits master") with { Placeholder = new(0) },
            SlideRichParagraph.FromPlainText("Inherits layout") with { Placeholder = new(1) },
            SlideRichParagraph.FromPlainText("Explicitly unmarked") with
            {
                Placeholder = new(0, new(Bullet: new(SlideBulletKind.None)))
            }
        ]);
        Apply(session, new SetSlides([slide with { Objects = [shape.WithRichText(contents)] }]));
        Assert.Equal(inherited.Id, PowerPointSdk.GetRichText(session, slide.Id, shape.Id).Paragraphs[0].PictureBullet?.AssetId);
        Assert.Equal(layoutPicture.Id, PowerPointSdk.GetRichText(session, slide.Id, shape.Id).Paragraphs[1].PictureBullet?.AssetId);
        Assert.Contains(inactive.Id, PowerPointSdk.GetDocument(session).Assets.Keys);

        contents = PowerPointSdk.GetRichText(session, slide.Id, shape.Id);
        contents = new(contents.Paragraphs.SetItem(0, contents.Paragraphs[0] with { PictureBullet = SlidePictureBullet.FromAsset(replacement) }));
        PowerPointSdk.SetRichTextWithPictures(session, slide.Id, shape.Id, contents, [replacement]);
        Assert.Equal(replacement.Id, PowerPointSdk.GetRichText(session, slide.Id, shape.Id).Paragraphs[0].Placeholder?.Local?.Bullet?.PictureBullet?.AssetId);
        Assert.True(session.Undo());
        Assert.DoesNotContain(replacement.Id, PowerPointSdk.GetDocument(session).Assets.Keys);
        Assert.True(session.Redo());

        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        stream.Position = 0;
        if (format == WorksFormat.Pptx)
        {
            using (var package = Pptx.Open(stream, false))
            {
                var errors = new OpenXmlValidator(FileFormatVersions.Office2021).Validate(package).Select(error => error.Description).ToArray();
                Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors));
            }
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            Assert.Empty(Part(zip, "ppt/presentation.xml").Descendants(Drawing + "buBlip"));
            VerifyRelationships(zip, "ppt/slides/slide1.xml", 1);
            VerifyRelationships(zip, "ppt/slideMasters/slideMaster1.xml", 4);
            VerifyRelationships(zip, "ppt/slideLayouts/slideLayout1.xml", 1);
        }
        stream.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(stream, new("picture-bullets" + DocumentStore.Extension(format)));
        var actual = PowerPointSdk.GetDocument(reopened);
        var paragraphs = Assert.Single(actual.Slides[0].Objects).RichText!.Paragraphs;
        Assert.Equal(new Guid?[] { replacement.Id, layoutPicture.Id, null }, paragraphs.Select(paragraph => paragraph.PictureBullet?.AssetId));
        Assert.Null(paragraphs[1].Placeholder?.Local?.Bullet);
        Assert.Equal(SlideBulletKind.None, paragraphs[2].Placeholder?.Local?.Bullet?.Kind);
        Assert.Equal(4, actual.Assets.Count);
        Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code == "PPT-TEXT-BOX");
    }

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Odp)]
    [InlineData(WorksFormat.Works)]
    public async Task ATableAndATextBoxShareOneEmbeddedImage(WorksFormat format)
    {
        var asset = Picture(226, 31, 71);
        var text = new SlideRichText([PictureParagraph("Searchable picture marker", asset)]);
        var table = new SlideTable([200], [new(60, [new SlideTableCell()])]);
        var tableShape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(20, 100, 200, 60)) { Table = table };
        var textShape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(20, 20, 300, 70), PointSize: 32);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [textShape, tableShape]);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide], 360, 220));
        PowerPointSdk.SetTableCellRichTextWithPictures(session, slide.Id, tableShape.Id, 0, 0, text, [asset]);
        PowerPointSdk.SetRichText(session, slide.Id, textShape.Id, text);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        stream.Position = 0;
        if (format != WorksFormat.Works)
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (format == WorksFormat.Pptx)
            {
                var markers = Part(zip, "ppt/slides/slide1.xml").Descendants(Drawing + "blip").ToArray();
                Assert.Equal(2, markers.Length);
                Assert.Single(markers.Select(marker => (string?)marker.Attribute(Relationships + "embed")).Distinct());
                Assert.Single(zip.Entries, entry => entry.FullName.StartsWith("ppt/media/", StringComparison.Ordinal));
            }
            else
            {
                Assert.NotEmpty(Part(zip, "content.xml").Descendants(OdfText + "list-level-style-image"));
                Assert.Single(zip.Entries, entry => entry.FullName.StartsWith("Pictures/", StringComparison.Ordinal));
            }
        }
        stream.Position = 0;
        await using var restored = await PowerPointSdk.OpenAsync(stream, new("table-picture" + DocumentStore.Extension(format)));
        var actual = PowerPointSdk.GetDocument(restored);
        Assert.Equal(asset.Id, Assert.Single(actual.Assets.Values).Id);
        var slideObjects = actual.Slides[0].Objects;
        var local = slideObjects.Single(item => item.Kind == SlideObjectKind.Text).RichText!.Paragraphs[0];
        var cell = slideObjects.Single(item => item.Kind == SlideObjectKind.Table).Table!.Rows[0].Cells[0].RichText!.Paragraphs[0];
        Assert.Equal(local.PictureBullet, cell.PictureBullet);
        Assert.Equal(SlidePictureBullet.FromAsset(asset), local.PictureBullet);
        Assert.Equal(SlidePictureBullet.Height(text.Paragraphs[0], 32), SlidePictureBullet.Height(local, 32), 2);
    }

    [Fact]
    public async Task ImagesShareTheTextBaselineAndRenderInPngAndSearchablePdf()
    {
        var asset = Picture(226, 31, 71);
        var paragraph = PictureParagraph("Searchable picture marker", asset);
        var rich = new SlideRichText([paragraph]);
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(25, 20, 310, 90), PointSize: 32).WithRichText(rich);
        var box = SlideTextBox.DefaultFor(shape.Kind);
        var layout = SlideRichTextLayout.Layout(shape, box, rich, (_, _) => new SlideTextMeasurement<string>("body", 120, 25, 36));
        var marker = layout.Lines[0];
        var body = layout.Lines[1];
        Assert.Equal(asset.Id, marker.PictureAssetId);
        Assert.Equal(22, marker.Measure.Height, 2);
        Assert.Equal(44, marker.Measure.Width, 2);
        Assert.Equal(marker.Top + marker.Measure.Height, body.Top + body.Measure.Ascent, 6);
        Assert.True(body.Left >= marker.Left + marker.Measure.Width);

        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [shape]);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide], 360, 160)
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset)
        });
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(session.GetSnapshot(), png, new(1, 72));
        var pixels = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        int red = 0;
        for (int y = 20; y < 65; y++)
            for (int x = 24; x < 72; x++)
            {
                int offset = (y * pixels.Width + x) * 4;
                if (pixels.Pixels[offset] > 180 && pixels.Pixels[offset + 1] < 70 && pixels.Pixels[offset + 2] < 130) red++;
            }
        Assert.InRange(red, 800, 1030);

        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Picture marker");
        Assert.Contains("/Subtype /Image", Encoding.Latin1.GetString(pdf.Bytes));
        var extracted = await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1);
        Assert.Equal("Searchable picture marker", string.Join(' ', extracted.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }

    private static SlideRichParagraph PictureParagraph(string value, RasterAsset asset) =>
        new([new(value, new(PointSize: 32, LatinFont: "Arial"))], LeftIndent: 60, FirstLineIndent: -60, Bullet: SlideBulletKind.Picture)
        {
            PictureBullet = SlidePictureBullet.FromAsset(asset), BulletAppearance = new(Size: new(Ratio: 1))
        };

    private static ImmutableDictionary<int, SlideParagraphFormatting> StyleAt(int level, RasterAsset asset) =>
        ImmutableDictionary<int, SlideParagraphFormatting>.Empty.Add(level,
            new(Bullet: new(SlideBulletKind.Picture) { PictureBullet = SlidePictureBullet.FromAsset(asset) }));

    private static RasterAsset Picture(byte r, byte g, byte b) =>
        RasterAsset.Read(PngPageWriter.EncodeRgba(16, 8, Enumerable.Range(0, 128).SelectMany(_ => new byte[] { r, g, b, 255 }).ToArray()));

    private static XDocument Part(ZipArchive zip, string path)
    {
        using var part = zip.GetEntry(path)!.Open();
        return XDocument.Load(part);
    }

    private static void VerifyRelationships(ZipArchive zip, string part, int count)
    {
        var images = Part(zip, part).Descendants(Drawing + "buBlip").Elements(Drawing + "blip").ToArray();
        Assert.Equal(count, images.Length);
        int slash = part.LastIndexOf('/');
        var rels = Part(zip, part[..(slash + 1)] + "_rels/" + part[(slash + 1)..] + ".rels");
        foreach (var image in images)
        {
            var local = (string?)image.Attribute(Relationships + "embed");
            var relationship = Assert.Single(rels.Descendants(PackageRelationships + "Relationship"), item => (string?)item.Attribute("Id") == local);
            Assert.EndsWith("/image", (string?)relationship.Attribute("Type"));
            string target = (string)relationship.Attribute("Target")!;
            Assert.NotNull(zip.GetEntry(new Uri(new Uri("https://package.local/" + part), target).AbsolutePath.TrimStart('/')));
        }
    }

    private static EditResult Apply(WorksSession session, DocumentEdit edit) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test", [edit]));
}
