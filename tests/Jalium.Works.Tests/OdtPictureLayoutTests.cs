using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using SkiaSharp;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class OdtPictureLayoutTests
{
    private const string Ns = "urn:oasis:names:tc:opendocument:xmlns:";
    private static readonly XNamespace Office = Ns + "office:1.0", Text = Ns + "text:1.0", Style = Ns + "style:1.0",
        Draw = Ns + "drawing:1.0", Svg = Ns + "svg-compatible:1.0", Fo = Ns + "xsl-fo-compatible:1.0";
    private static readonly PageSetup Paper = new(320, 300, 36, 36, 36, 36);
    private const string Words = "ALPHA BRAVO CHARLIE DELTA ECHO FOXTROT GOLF HOTEL INDIA JULIET KILO LIMA MIKE NOVEMBER OSCAR PAPA";

    [Theory]
    [InlineData(TextPictureWrap.Square, TextPictureWrapSide.Both, "parallel", null)]
    [InlineData(TextPictureWrap.Square, TextPictureWrapSide.Left, "left", null)]
    [InlineData(TextPictureWrap.Square, TextPictureWrapSide.Right, "right", null)]
    [InlineData(TextPictureWrap.Square, TextPictureWrapSide.Largest, "biggest", null)]
    [InlineData(TextPictureWrap.TopAndBottom, TextPictureWrapSide.Both, "none", null)]
    [InlineData(TextPictureWrap.InFrontOfText, TextPictureWrapSide.Both, "run-through", "foreground")]
    [InlineData(TextPictureWrap.BehindText, TextPictureWrapSide.Both, "run-through", "background")]
    public async Task StyledOdtFrameRoundTripsNativeWrapAndGraphicProperties(
        TextPictureWrap wrap, TextPictureWrapSide side, string nativeWrap, string? layer)
    {
        var anchor = new TextPictureAnchor(TextPictureHorizontalReference.ParagraphContent, TextPictureVerticalReference.Page,
            64, 48, Wrap: wrap, WrapSide: side, DistanceLeft: 3, DistanceTop: 6, DistanceRight: 9, DistanceBottom: 12,
            Locked: true, AllowOverlap: false, LayoutInCell: false, ZOrder: 7) { AnchorToCharacter = true };
        var crop = new ImageCrop(.125, .25, .25, .125);
        var (session, picture, asset) = TestDocument(anchor, crop, -24);

        using var stream = new MemoryStream();
        Assert.False(DocumentStore.PreviewSave(session, Format.Odt).RequiresConfirmation);
        await DocumentStore.WriteCopyAsync(session, stream, Format.Odt);
        var xml = Content(stream);
        var frame = xml.Descendants(Draw + "frame").Single();
        Assert.Equal("char", (string?)frame.Attribute(Text + "anchor-type"));
        Assert.Equal("7", (string?)frame.Attribute(Draw + "z-index"));
        var style = xml.Descendants(Style + "graphic-properties").Single();
        Assert.NotNull(style.Parent!.Attribute(Style + "parent-style-name"));
        Assert.Equal("paragraph-content", (string?)style.Attribute(Style + "horizontal-rel"));
        Assert.Equal(nativeWrap, (string?)style.Attribute(Style + "wrap"));
        Assert.Equal(layer, (string?)style.Attribute(Style + "run-through"));
        Assert.Equal("6pt", (string?)style.Attribute(Fo + "margin-top"));
        Assert.Equal("position", (string?)style.Attribute(Style + "protect"));
        Assert.StartsWith("rect(", (string?)style.Attribute(Fo + "clip"));
        Assert.Equal("64pt", (string?)frame.Attribute(Svg + "x"));
        Assert.Equal("48pt", (string?)frame.Attribute(Svg + "y"));
        Assert.Contains(" rotate(", (string?)frame.Attribute(Draw + "transform"));

        stream.Position = 0;
        var opened = await DocumentStore.OpenAsync(stream, "review.odt");
        Assert.DoesNotContain(opened.Notices, notice => notice.Code.StartsWith("ODT-PICTURE", StringComparison.Ordinal));
        var restored = GetPicture(opened);
        Assert.Equal(picture.Id, restored.Id);
        Assert.Equal(picture.AlternateText, restored.AlternateText);
        Assert.Equal(picture.Width, restored.Width);
        Assert.Equal(picture.Height, restored.Height);
        Assert.Equal(-24, restored.Rotation, 6);
        Assert.Equal(crop, restored.Crop);
        Assert.Equal(anchor, restored.Anchor! with { X = Math.Round(restored.Anchor!.X, 5), Y = Math.Round(restored.Anchor.Y, 5) });
        Assert.True(asset.Bytes.AsSpan().SequenceEqual(((TextDocument)opened.Snapshot.Document).Assets[asset.Id].Bytes.AsSpan()));
    }

    [Fact]
    public async Task EditedOdtUsesTheOwningParagraphForWrapAndRetainsTheImageWhenItMovesPages()
    {
        var (session, _, _) = TestDocument(new(TextPictureHorizontalReference.ParagraphContent,
            TextPictureVerticalReference.Paragraph, 43, 9, WrapSide: TextPictureWrapSide.Right, DistanceRight: 5));
        using var stream = new MemoryStream();
        await DocumentStore.WriteCopyAsync(session, stream, Format.Odt);
        stream.Position = 0;
        var opened = await DocumentStore.OpenAsync(stream, "review.odt");
        var document = (TextDocument)opened.Snapshot.Document;
        var paragraph = document.Paragraphs[0];
        var original = GetPicture(opened);
        Assert.False(DocumentStore.PreviewSave(opened, Format.Odt).RequiresConfirmation);
        Assert.Contains(DocumentStore.PreviewSave(opened, Format.Docx).Notices,
            notice => notice.Code == "EXPORT-DOCX-PICTURE-ANCHOR");
        opened.Execute(new SetParagraphPicture(paragraph.Id, original with
        {
            Anchor = original.Anchor! with { DistanceRight = 17 }
        }));
        Assert.True(opened.Undo());
        Assert.Equal(5, GetPicture(opened).Anchor!.DistanceRight);
        Assert.True(opened.Redo());

        var prefix = TextParagraph.Create("Review heading");
        opened.Execute(new ReplaceParagraphs([prefix, paragraph with
        {
            Runs = ((TextDocument)opened.Snapshot.Document).Paragraphs[0].Runs,
            Pagination = new(PageBreakBefore: true)
        }]) { UseSuppliedPictures = true });
        using var edited = new MemoryStream();
        await DocumentStore.WriteCopyAsync(opened, edited, Format.Odt);
        edited.Position = 0;
        var reopened = await DocumentStore.OpenAsync(edited, "saved.odt");
        Assert.Equal(original.Id, GetPicture(reopened).Id);
        Assert.Equal(17, GetPicture(reopened).Anchor!.DistanceRight);
        Assert.Equal(paragraph.Id, ((TextDocument)reopened.Snapshot.Document).Paragraphs[1].Id);
        var artifact = await DocumentOutput.RenderPdfAsync(reopened.Snapshot, "ODT after moving the owning paragraph");
        using var rendered = UglyToad.PdfPig.PdfDocument.Open(artifact.Bytes);
        Assert.Equal(2, rendered.NumberOfPages);
        Assert.Empty(rendered.GetPage(1).GetImages());
        var page = rendered.GetPage(2);
        var picture = Assert.Single(page.GetImages()).BoundingBox;
        Assert.InRange(picture.Left, 95.9, 96.1);
        var word = Assert.Single(page.GetWords(), word => word.Text == "ALPHA");
        Assert.True(word.BoundingBox.Left >= picture.Right + 16);
        using var png = new MemoryStream();
        await DocumentOutput.RenderPagePngAsync(reopened.Snapshot, png, new(PageNumber: 2, Dpi: 72));
        using var raster = SKBitmap.Decode(png.ToArray());
        Assert.Equal(new SKColor(182, 48, 72), raster.GetPixel(104, 54));
    }

    [Fact]
    public async Task GraphicStyleInheritanceAndExplicitAnchorStyleUseTheirNativePrecedence()
    {
        var (session, _, _) = TestDocument(new(TextPictureHorizontalReference.Character, TextPictureVerticalReference.Line,
            X: 21, Y: 5, DistanceRight: 8));
        using var stream = new MemoryStream();
        await DocumentStore.WriteCopyAsync(session, stream, Format.Odt);
        Modify(stream, xml =>
        {
            var definition = xml.Descendants(Style + "style").Single(style => (string?)style.Attribute(Style + "family") == "graphic");
            definition.Element(Style + "graphic-properties")!.SetAttributeValue(Text + "anchor-type", "char");
            var child = new XElement(Style + "style", new XAttribute(Style + "name", "InheritedPicture"),
                new XAttribute(Style + "family", "graphic"), new XAttribute(Style + "parent-style-name", (string)definition.Attribute(Style + "name")!),
                new XElement(Style + "graphic-properties", new XAttribute(Fo + "margin-right", "4mm")));
            xml.Root!.Element(Office + "automatic-styles")!.Add(child);
            var frame = xml.Descendants(Draw + "frame").Single();
            frame.SetAttributeValue(Text + "anchor-type", null);
            frame.SetAttributeValue(Draw + "style-name", "InheritedPicture");
        });
        var opened = await DocumentStore.OpenAsync(stream, "inherited.odt");
        var anchor = Assert.IsType<TextPictureAnchor>(GetPicture(opened).Anchor);
        Assert.Equal(TextPictureHorizontalReference.Character, anchor.Horizontal);
        Assert.Equal(TextPictureVerticalReference.Line, anchor.Vertical);
        Assert.Equal(21, anchor.X);
        Assert.Equal(5, anchor.Y);
        Assert.Equal(4 * 72 / 25.4, anchor.DistanceRight, 6);

        Modify(stream, xml => xml.Descendants(Draw + "frame").Single().SetAttributeValue(Text + "anchor-type", "as-char"));
        var inline = await DocumentStore.OpenAsync(stream, "as-char.odt");
        Assert.Null(GetPicture(inline).Anchor);
    }

    [Fact]
    public async Task UnsupportedContoursAndFixedPhysicalPagesGiveSeparateCompatibilityNotices()
    {
        var (session, _, _) = TestDocument(new());
        using var stream = new MemoryStream();
        await DocumentStore.WriteCopyAsync(session, stream, Format.Odt);
        Modify(stream, xml => xml.Descendants(Style + "graphic-properties").Single().SetAttributeValue(Style + "wrap-contour", true));
        var contour = await DocumentStore.OpenAsync(stream, "contour.odt");
        Assert.Contains(contour.Notices, notice => notice.Code == "ODT-PICTURE-POSITION");
        Assert.NotNull(GetPicture(contour).Anchor);
        Modify(stream, xml =>
        {
            var frame = xml.Descendants(Draw + "frame").Single();
            frame.SetAttributeValue(Text + "anchor-type", "page");
            frame.SetAttributeValue(Text + "anchor-page-number", 1);
        });
        var fixedPage = await DocumentStore.OpenAsync(stream, "physical-page.odt");
        Assert.Contains(fixedPage.Notices, notice => notice.Code == "ODT-PICTURE-ANCHOR");
        Assert.Null(GetPicture(fixedPage).Anchor);
    }

    private static (DocumentSession Session, TextPicture Picture, RasterAsset Asset) TestDocument(TextPictureAnchor anchor,
        ImageCrop? crop = null, double rotation = 0)
    {
        using var bitmap = new SKBitmap(96, 64, SKColorType.Rgba8888, SKAlphaType.Opaque);
        bitmap.Erase(new SKColor(182, 48, 72));
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var asset = RasterAsset.Read(png.ToArray());
        var picture = new TextPicture(Guid.NewGuid(), asset.Id, 72, 48, crop, rotation, "Revision image") { Anchor = anchor };
        var paragraph = new TextParagraph(Guid.NewGuid(), [TextRun.FromPicture(picture), new TextRun(Words)])
        {
            Layout = new(LeftIndent: 17)
        };
        var document = new TextDocument(Guid.NewGuid(), [paragraph], Paper)
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset)
        };
        return (DocumentSession.FromDocument(document), picture, asset);
    }

    private static TextPicture GetPicture(DocumentSession session) => ((TextDocument)session.Snapshot.Document).Paragraphs
        .SelectMany(paragraph => paragraph.Runs).Select(run => run.Picture).OfType<TextPicture>().Single();

    private static XDocument Content(MemoryStream stream)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        using var part = zip.GetEntry("content.xml")!.Open();
        return XDocument.Load(part);
    }

    private static void Modify(MemoryStream stream, Action<XDocument> change)
    {
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var part = zip.GetEntry("content.xml")!;
            XDocument xml;
            using (var source = part.Open()) xml = XDocument.Load(source);
            change(xml);
            part.Delete();
            using var target = zip.CreateEntry("content.xml").Open();
            xml.Save(target);
        }
        stream.Position = 0;
    }
}
