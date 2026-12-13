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
    public async Task SvgWithoutPosterGeneratesTransparentPngWithFillRulesAndStrokes()
    {
        const string source = """
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 40 24">
              <path fill="#17627D" fill-rule="evenodd" d="M2 2H28V22H2z m4 4h8v8H6z"/>
              <path fill="#FF0000" fill-opacity=".5" d="M16 7 h6 v6 h-6z"/>
              <path fill="none" stroke="#397541" stroke-width="2" stroke-linecap="round" d="M34 4 a3 3 0 0 1 0 6 q-4 0-4 4 t4 4"/>
            </svg>
            """;
        var slide = DocumentFactory.CreateSlide();
        await using var session = PowerPointSdk.FromDocument(new Deck(Guid.NewGuid(), [slide], 160, 96));
        PowerPointSdk.InsertVisual(session, slide.Id, SlideVisualAsset.ReadSvg(Encoding.UTF8.GetBytes(source)));
        var item = Assert.Single(PowerPointSdk.GetVisuals(session, slide.Id));
        var asset = PowerPointSdk.GetDocument(session).Assets[item.AssetId!.Value];
        using var png = SKBitmap.Decode(asset.Bytes.ToArray());
        Assert.Equal(160, png.Width);
        Assert.Equal(96, png.Height);
        Assert.Equal(SKColors.Transparent.Alpha, png.GetPixel(36, 36).Alpha);
        Assert.Equal(new SKColor(0x17, 0x62, 0x7D), png.GetPixel(16, 16));
        Assert.Equal(new SKColor(0x8B, 0x31, 0x3E), png.GetPixel(76, 40));
        Assert.Equal(new SKColor(0x39, 0x75, 0x41), png.GetPixel(136, 16));

        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, Engine.DocumentFormat.Pptx);
        ValidatePptx(saved, FileFormatVersions.Office2007);
    }

    [Fact]
    public async Task SrgbImageSlideKeepsPngAlphaAndOriginalJpegBytes()
    {
        byte[] rgba = [255, 0, 0, 255, 0, 255, 0, 128, 0, 0, 255, 255, 255, 255, 0, 0];
        var asset = RasterAsset.Read(PngPageWriter.EncodeRgba(2, 2, rgba));
        using var bitmap = new SKBitmap(16, 12);
        bitmap.Erase(new SKColor(50, 70, 90));
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        var jpeg = RasterAsset.Read(encoded.AsSpan());
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(15, 20, 100, 65),
            Rotation: 5, AssetId: asset.Id, Crop: new(0, .1, .2, 0));
        var photo = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(125, 20, 60, 80), AssetId: jpeg.Id);
        var visible = new Slide(Guid.NewGuid(), "#EAFAF4", [shape, photo]);
        var hidden = new Slide(Guid.NewGuid(), null, [], Hidden: true);
        var deck = new Deck(Guid.NewGuid(), [visible, hidden], 200, 120) { Assets =
            System.Collections.Immutable.ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset).Add(jpeg.Id, jpeg) };
        var artifact = await DocumentOutput.RenderPdfWithEnvironmentAsync(new(3, deck), "Image slide");
        Assert.Equal(GraphicsSlidePdf.RendererVersion, artifact.Environment!.RendererVersion);
        Assert.Equal(3, artifact.Revision);
        Assert.Equal(1, artifact.PageCount);
        using var parsed = UglyToad.PdfPig.PdfDocument.Open(artifact.Bytes);
        var images = parsed.GetPage(1).GetImages().ToArray();
        Assert.Equal(2, images.Length);
        var image = Assert.Single(images, image => image.WidthInSamples == 2);
        Assert.Equal(2, image.HeightInSamples);
        Assert.Contains("/SMask", Encoding.ASCII.GetString(artifact.Bytes));
        var embedded = Assert.Single(images, image => image.WidthInSamples == 16);
        Assert.Equal(12, embedded.HeightInSamples);
        Assert.Equal(jpeg.Bytes.ToArray(), embedded.RawBytes.ToArray());
    }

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
            var output = await DocumentOutput.RenderPdfWithEnvironmentAsync(reopened.GetSnapshot(), "Vector launch badge");
            Assert.Equal(GraphicsSlidePdf.RendererVersion, output.Environment!.RendererVersion);
            Assert.Equal(1, output.PageCount);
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
        var review = native.GetCompatibilityReport().Items.Single(item => item.Notice.Code == "PPT-MODEL3D-POSTER");
        var location = Assert.Single(review.Locations);
        Assert.True(location.CanLocate);
        Assert.Equal(slide.Id, location.Target.ContainerId);
        Assert.Equal(PowerPointSdk.GetVisuals(native, slide.Id).Single().Id, location.Target.ObjectId);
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
    public async Task CompatibilityReviewConvertsOnlyTheSelectedModelAndProtectsTheSource()
    {
        var folder = Directory.CreateTempSubdirectory("works-visual-review-").FullName;
        string source = Path.Combine(folder, "layout.pptx");
        try
        {
            var slide = DocumentFactory.CreateSlide();
            var model = SlideVisualAsset.ReadGlb(Glb("""{"asset":{"version":"2.0"},"scenes":[{}],"scene":0}"""));
            var poster = Poster(new SKColor(70, 105, 186));
            await using var author = PowerPointSdk.FromDocument(new Deck(Guid.NewGuid(), [slide]));
            PowerPointSdk.InsertVisual(author, slide.Id, model, poster, new(40, 10, 280, 60), "展台模型");
            PowerPointSdk.InsertVisual(author, slide.Id, model, poster, new(20, 180, 280, 60), "家具模型");
            await author.SaveAsync(source);
            var originalBytes = await File.ReadAllBytesAsync(source);

            await using var native = await PowerPointSdk.OpenAsync(source);
            await using var other = await PowerPointSdk.OpenAsync(source);
            var objects = PowerPointSdk.GetVisuals(native, slide.Id);
            var target = objects[0];
            var review = native.GetCompatibilityReport();
            Assert.Equal(2, review.Items.Count(item => item.Notice.Code == "PPT-MODEL3D-POSTER"));
            Assert.Contains(review.Items, item => item.Locations.Any(location => location.CanLocate && location.Target.ObjectId == target.Id));

            var conversion = PowerPointSdk.PreviewPosterConversion(native, slide.Id, target.Id)!;
            Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() => PowerPointSdk.ConvertToPoster(other, conversion)).Diagnostic.Code);
            PowerPointSdk.ConvertToPoster(native, conversion);
            var changed = PowerPointSdk.GetDocument(native).Slides[0].Objects;
            Assert.Equal(target with { Visual = null }, changed[0]);
            Assert.Equal(objects[1], changed[1]);
            Assert.Equal(SavePreflightState.RequiresNewDestination, native.PreflightSave(source).State);
            await Assert.ThrowsAsync<WorksSdkException>(() => native.SaveAsync(source, new Engine.SaveOptions(AllowLoss: true, Overwrite: true)));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(source));
            Assert.True(native.Undo());
            Assert.Equal(objects.ToArray(), PowerPointSdk.GetVisuals(native, slide.Id).ToArray());

            Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() => PowerPointSdk.ConvertToPoster(native, conversion)).Diagnostic.Code);
            using var input = new MemoryStream(originalBytes);
            await using var reader = await PowerPointSdk.OpenAsync(input, new("layout.pptx", ReadOnly: true));
            Assert.Null(PowerPointSdk.PreviewPosterConversion(reader, slide.Id, target.Id));
        }
        finally { Directory.Delete(folder, recursive: true); }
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
