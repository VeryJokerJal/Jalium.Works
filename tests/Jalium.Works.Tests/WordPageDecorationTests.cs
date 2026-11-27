using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;

namespace Jalium.Works.Tests;

public sealed class WordPageDecorationTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace V = "urn:schemas-microsoft-com:vml";

    [Fact]
    public async Task NativeDecorationsRetainVariantWatermarksAndTextHeaderInheritance()
    {
        var one = TextParagraph.Create("First section");
        var two = TextParagraph.Create("Second section");
        var asset = MakeImage(new SKColor(255, 53, 0));
        var fixture = new TextDocument(Guid.NewGuid(), [one, two], new(288, 360, 36, 40, 36, 38))
        {
            HeaderFooter = new(Header: new("Inherited footer-safe header {PAGE}"), FirstHeader: new("First page header")),
            SectionBreaks = [new(one.Id)]
        };
        await using var session = WordSdk.FromDocument(fixture);
        WordSdk.SetPageBackgroundColor(session, "#F5EBDC");
        var first = new TextPageDecorations(new("#172A39", 2, 17, TextPageBorderStyle.Double, TextPageBorderPages.First),
            Regular: new("REGULAR", Color: "#304959", Font: "Arial", Width: 220, Height: 60, Opacity: .25),
            First: new("FIRST ONLY", Color: "#4C3821", Width: 216, Height: 60, Opacity: .25),
            Even: new(AssetId: asset.Id, Width: 144, Height: 64, Opacity: .4, Rotation: 0));
        WordSdk.SetPageDecorations(session, first, image: asset, differentFirstPage: true, differentEvenPages: true);
        var second = new TextPageDecorations(Regular: new("SECOND SECTION", Color: "#203947", Width: 140, Height: 34, Rotation: 0));
        WordSdk.SetPageDecorations(session, second, one.Id);

        using var native = new MemoryStream();
        await session.SaveCopyAsync(native, Jalium.Works.Engine.DocumentFormat.Docx);
        using (var package = WordprocessingDocument.Open(new MemoryStream(native.ToArray()), false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(package).Select(error => error.Description));
        using (var zip = new ZipArchive(native, ZipArchiveMode.Read, leaveOpen: true))
        {
            Assert.Equal("F5EBDC", Part("word/document.xml").Element(W + "background")?.Attribute(W + "color")?.Value);
            Assert.Equal("firstPage", Assert.Single(Part("word/document.xml").Descendants(W + "pgBorders")).Attribute(W + "display")?.Value);
            Assert.Equal("FIRST ONLY", Assert.Single(Part("word/header-first.xml").Descendants(V + "shape"))
                .Element(V + "textpath")?.Attribute("string")?.Value);
            Assert.Single(Part("word/header-even.xml").Descendants(), item => item.Name.LocalName == "alphaModFix");
            Assert.NotNull(zip.GetEntry("word/_rels/header-even.xml.rels"));

            XElement Part(string path) { using var source = zip.GetEntry(path)!.Open(); return XElement.Load(source); }
        }
        native.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(native, new WorksOpenOptions("decorated.docx"));
        Assert.Empty(reopened.Compatibility);
        var actual = WordSdk.GetDocument(reopened);
        Assert.Equal(first, actual.PageDecorations);
        Assert.Equal(second, actual.SectionBreaks[0].Decorations);
        Assert.Equal(fixture.HeaderFooter!.Header, actual.GetSectionLayouts()[1].HeaderFooter?.Header);
        Assert.Null(actual.SectionBreaks[0].HeaderFooter?.Header);
        Assert.Equal(asset.Bytes.ToArray(), actual.Assets[asset.Id].Bytes.ToArray());
    }

    [Fact]
    public async Task FixedPagesRespectSectionStartFirstEvenAndBackground()
    {
        var carry = TextParagraph.Create(string.Join('\n', Enumerable.Repeat("body", 14)));
        var after = TextParagraph.Create("new section");
        var red = MakeImage(SKColors.Red);
        var blue = MakeImage(SKColors.Blue);
        var document = new TextDocument(Guid.NewGuid(), [carry, after], new(240, 240, 30, 26, 30, 26))
        {
            HeaderFooter = new(DifferentFirstPage: true, DifferentEvenPages: true),
            PageBackgroundColor = "#F5EBDB",
            PageDecorations = new(new("#00AA00", 2, 13, Pages: TextPageBorderPages.First),
                Regular: new("ODD", Width: 80, Height: 30, Rotation: 0),
                First: new(AssetId: red.Id, Width: 42, Height: 28, Opacity: .8, Rotation: 0),
                Even: new(AssetId: blue.Id, Width: 42, Height: 28, Opacity: .8, Rotation: 0)),
            SectionBreaks = [new(carry.Id, TextSectionStart.OddPage, HeaderFooter: new(DifferentFirstPage: true),
                Decorations: new(First: new("OTHER", Color: "#277756", Width: 90, Height: 30, Opacity: .8, Rotation: 0)))],
            Assets = new[] { red, blue }.ToImmutableDictionary(asset => asset.Id)
        };
        await using var session = WordSdk.FromDocument(document);
        using var first = await Page(1);
        using var even = await Page(2);
        using var next = await Page(3);
        Assert.Equal(new SKColor(245, 235, 219), first.GetPixel(3, 3));
        Assert.True(first.GetPixel(120, 120).Red - first.GetPixel(120, 120).Blue > 140);
        Assert.True(even.GetPixel(120, 120).Blue - even.GetPixel(120, 120).Red > 140);
        Assert.Equal(new SKColor(0, 170, 0), first.GetPixel(120, 13));
        Assert.Equal(new SKColor(245, 235, 219), even.GetPixel(120, 13));
        Assert.Contains(next.Pixels, pixel => pixel.Green - pixel.Red > 24);
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Page decorations");
        Assert.Equal(3, pdf.PageCount);

        async Task<SKBitmap> Page(int number)
        {
            using var png = new MemoryStream();
            await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: number, Dpi: 72));
            png.Position = 0;
            return SKBitmap.Decode(png) ?? throw new InvalidDataException("PNG decode failed.");
        }
    }

    private static RasterAsset MakeImage(SKColor color)
    {
        using var bitmap = new SKBitmap(4, 4);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return RasterAsset.Read(data.AsSpan());
    }
}
