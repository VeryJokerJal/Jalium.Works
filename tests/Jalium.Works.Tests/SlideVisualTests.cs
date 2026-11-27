using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;
using Deck = Jalium.Works.Engine.PresentationDocument;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideVisualTests
{
    private const string Svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 50"><g transform="translate(5, 5)" fill="#17627D"><rect x="0" y="0" width="70" height="35" rx="4"/><path d="M70 10 C75 1 90 16 91 30 A5 5 0 0 1 85 35Z" fill="#E04C36"/></g></svg>""";

    [Fact]
    public async Task SvgReopensAsNativeArtworkAndFixedOutputContainsPaths()
    {
        var slide = DocumentFactory.CreateSlide();
        await using var session = PowerPointSdk.FromDocument(new Deck(Guid.NewGuid(), [slide], 200, 120));
        var svg = SlideVisualAsset.ReadSvg(Encoding.UTF8.GetBytes(Svg));
        var distinctivePoster = Poster(new SKColor(250, 180, 11));
        PowerPointSdk.InsertVisual(session, slide.Id, svg, distinctivePoster, new LogicalBounds(10, 15, 160, 80), "SVG launch badge");
        Assert.True(session.Undo());
        Assert.Empty(PowerPointSdk.GetDocument(session).VisualAssets);
        Assert.True(session.Redo());
        foreach (var format in new[] { Engine.DocumentFormat.Pptx, Engine.DocumentFormat.Works })
        {
            using var saved = new MemoryStream();
            await session.SaveCopyAsync(saved, format);
            if (format == Engine.DocumentFormat.Pptx)
            {
                ValidatePptx(saved, FileFormatVersions.Office2019);
                ValidatePptx(saved, FileFormatVersions.Office2007);
                saved.Position = 0;
                using var zip = new ZipArchive(saved, ZipArchiveMode.Read, leaveOpen: true);
                Assert.Single(zip.Entries, item => item.FullName.EndsWith(".svg", StringComparison.Ordinal));
                Assert.Single(zip.Entries, item => item.FullName.EndsWith(".png", StringComparison.Ordinal));
                using var part = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
                XNamespace svgDrawing = "http://schemas.microsoft.com/office/drawing/2016/SVG/main";
                Assert.Single(XDocument.Load(part).Descendants(svgDrawing + "svgBlip"));
            }
            saved.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(saved, new WorksOpenOptions("vector" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var item = Assert.Single(PowerPointSdk.GetVisuals(reopened, slide.Id));
            Assert.Equal(SlideVisualDisplay.Vector, PowerPointSdk.GetVisualDisplay(reopened, slide.Id, item.Id));
            Assert.Equal(svg.Bytes.ToArray(), PowerPointSdk.GetDocument(reopened).VisualAssets[item.Visual!.AssetId].Bytes.ToArray());
            var layout = await reopened.LayoutAsync();
            Assert.DoesNotContain("/Subtype /Image", Encoding.ASCII.GetString(layout.FixedPagePdf.AsSpan()));
            using var png = new MemoryStream();
            await reopened.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72));
            using var image = SKBitmap.Decode(png.ToArray());
            var ink = image.GetPixel(55, 46);
            Assert.Equal(new SKColor(0x17, 0x62, 0x7D), ink);
        }
    }

    [Fact]
    public async Task ModelRoundTripsOriginalGlbAndNativeCameraWhileShowingPoster()
    {
        var slide = DocumentFactory.CreateSlide();
        await using var session = PowerPointSdk.FromDocument(new Deck(Guid.NewGuid(), [slide], 180, 120));
        var model = SlideVisualAsset.ReadGlb(Glb("""{"asset":{"version":"2.0"},"scenes":[{}],"scene":0}"""));
        PowerPointSdk.InsertVisual(session, slide.Id, model, Poster(new SKColor(110, 58, 153)), new LogicalBounds(12, 15, 80, 80));
        using var pptx = new MemoryStream();
        await session.SaveCopyAsync(pptx, Engine.DocumentFormat.Pptx);
        ValidatePptx(pptx, FileFormatVersions.Office2019);
        ValidatePptx(pptx, FileFormatVersions.Office2007);
        pptx.Position = 0;
        await using var native = await PowerPointSdk.OpenAsync(pptx, new WorksOpenOptions("model.pptx"));
        Assert.Contains(native.Compatibility, notice => notice.Code == "PPT-MODEL3D-POSTER");
        using var works = new MemoryStream();
        await native.SaveCopyAsync(works, Engine.DocumentFormat.Works, allowLoss: true);
        works.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(works, new WorksOpenOptions("model.jwork"));
        var item = Assert.Single(PowerPointSdk.GetVisuals(reopened, slide.Id));
        Assert.Equal(SlideVisualDisplay.Poster, PowerPointSdk.GetVisualDisplay(reopened, slide.Id, item.Id));
        Assert.Contains("lookAt", item.Visual!.ModelMarkup);
        Assert.Equal(model.Bytes.ToArray(), PowerPointSdk.GetDocument(reopened).VisualAssets[item.Visual.AssetId].Bytes.ToArray());
        using var png = new MemoryStream();
        await reopened.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72));
        using var image = SKBitmap.Decode(png.ToArray());
        Assert.Equal(new SKColor(110, 58, 153), image.GetPixel(45, 45));
    }

    [Fact]
    public async Task UnsupportedPassiveStylesKeepTheOriginalAndUseTheProvidedPreview()
    {
        var shape = SlideVisualAsset.ReadSvg("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 20 20"><style>.style{fill:#369}</style><rect class="style" width="20" height="20"/></svg>"""u8);
        var slide = DocumentFactory.CreateSlide();
        await using var session = PowerPointSdk.FromDocument(new Deck(Guid.NewGuid(), [slide]));
        var poster = Poster(new SKColor(70, 105, 186));
        PowerPointSdk.InsertVisual(session, slide.Id, shape, poster);
        var item = Assert.Single(PowerPointSdk.GetVisuals(session, slide.Id));
        Assert.Equal(SlideVisualDisplay.Poster, PowerPointSdk.GetVisualDisplay(session, slide.Id, item.Id));
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, Engine.DocumentFormat.Pptx);
        saved.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(saved, new WorksOpenOptions("styles.pptx"));
        Assert.Contains(reopened.Compatibility, notice => notice.Code == "PPT-SVG-PREVIEW");
        Assert.Equal(poster.Id, Assert.Single(PowerPointSdk.GetVisuals(reopened, slide.Id)).AssetId);
        Assert.Equal(shape.Bytes.ToArray(), PowerPointSdk.GetDocument(reopened).VisualAssets[shape.Id].Bytes.ToArray());
    }

    [Theory]
    [InlineData("<script/>")]
    [InlineData("<image href='https://example.test/file.svg'/>")]
    [InlineData("<rect style='fill:url(https://example.test/input)'/>")]
    [InlineData("<rect onload='example()'/>")]
    [InlineData("<path d='M 1e900 0 L1 1'/>")]
    [InlineData("<foreignObject/>")]
    [InlineData("<style>@import 'https://example.test/style';</style>")]
    public void ActiveOrUnboundedSvgIsRejected(string element) => Assert.Throws<InvalidDataException>(() =>
        SlideVisualAsset.ReadSvg(Encoding.UTF8.GetBytes($"<svg xmlns='http://www.w3.org/2000/svg'>{element}</svg>")));

    [Fact]
    public void ModelCannotRetainExternalDependencies() => Assert.Throws<InvalidDataException>(() =>
        SlideVisualAsset.ReadGlb(Glb("""{"asset":{"version":"2.0"},"buffers":[{"uri":"https://example.test/geometry.bin","byteLength":8}]}""")));

    private static void ValidatePptx(Stream stream, FileFormatVersions version)
    {
        stream.Position = 0;
        using var native = Pptx.Open(stream, false, new OpenSettings
        {
            MarkupCompatibilityProcessSettings = new(MarkupCompatibilityProcessMode.ProcessAllParts, version)
        });
        Assert.Empty(new OpenXmlValidator(version).Validate(native).Select(issue => issue.Description));
    }

    private static RasterAsset Poster(SKColor color)
    {
        using var bitmap = new SKBitmap(32, 32);
        bitmap.Erase(color);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return RasterAsset.Read(png.AsSpan());
    }

    private static byte[] Glb(string json)
    {
        var body = Encoding.UTF8.GetBytes(json.PadRight((json.Length + 3) / 4 * 4));
        var file = new byte[20 + body.Length];
        "glTF"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(8), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(12), body.Length);
        "JSON"u8.CopyTo(file.AsSpan(16));
        body.CopyTo(file, 20);
        return file;
    }
}
