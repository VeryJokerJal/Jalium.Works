using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class SlideShapeEffectTests : IDisposable
{
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("works-slide-effects-");
    private const string SlidePart = "ppt/slides/slide1.xml";
    private string PathName => Path.Combine(_folder.FullName, "shape.pptx");

    public void Dispose() => _folder.Delete(true);

    private static SlideObject Shape(SlideShapeEffects? effects = null) =>
        new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(48, 34, 96, 52), Fill: "#2F6BB3") { Effects = effects };

    private static PresentationDocument Deck(SlideObject item) =>
        new(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#FFFFFF", [item])], 210, 176);

    private static SlideShapeEffects All() =>
        SlideShapeEffects.Create(new("#061F31", .5, 8, 6, 45), new("#7662D9", .4, 13), new(8, .42, .5), 3, new(5));

    [Fact]
    public async Task NativeDrawingMlAndUndoRetainEveryParameter()
    {
        var item = Shape();
        var deck = Deck(item);
        var effects = All();
        var expected = SlideEffectKind.Glow | SlideEffectKind.Shadow | SlideEffectKind.Reflection |
            SlideEffectKind.Depth | SlideEffectKind.SoftEdge;
        Assert.Equal(new SlideEffectCapabilities(expected, expected, SlideEffectKind.None, false), effects.Capabilities(item));
        Assert.Equal(new SlideEffectCapabilities(expected, SlideEffectKind.None, expected, false),
            effects.Capabilities(item with { Fill = null }));
        await using var session = PowerPointSdk.FromDocument(deck);
        var revision = session.GetSnapshot().Revision;
        Assert.True(PowerPointSdk.SetShapeEffects(session, deck.Slides[0].Id, item.Id, effects, revision).Changed);
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetShapeEffects(session, deck.Slides[0].Id, item.Id, null, revision));
        Assert.True(session.Undo());
        Assert.Null(PowerPointSdk.GetDocument(session).Slides.Single().Objects.Single().Effects);
        Assert.True(session.Redo());
        Assert.Equal(effects, PowerPointSdk.GetDocument(session).Slides.Single().Objects.Single().Effects);
        await session.SaveAsync(PathName);
        using (var native = global::DocumentFormat.OpenXml.Packaging.PresentationDocument.Open(PathName, false))
        {
            var validator = new global::DocumentFormat.OpenXml.Validation.OpenXmlValidator(
                global::DocumentFormat.OpenXml.FileFormatVersions.Office2021);
            Assert.Empty(validator.Validate(native).Select(error => error.Description));
        }
        var properties = Read().Descendants(P + "spPr").Single();
        var list = properties.Element(A + "effectLst")!;
        Assert.Equal(["glow", "outerShdw", "reflection", "softEdge"], list.Elements().Select(element => element.Name.LocalName));
        var shadow = list.Element(A + "outerShdw")!;
        Assert.Equal("101600", (string?)shadow.Attribute("blurRad"));
        Assert.Equal("2700000", (string?)shadow.Attribute("dir"));
        Assert.Equal("50000", (string?)shadow.Descendants(A + "alpha").Single().Attribute("val"));
        Assert.Equal("63500", (string?)properties.Element(A + "sp3d")!.Attribute("extrusionH"));
        Assert.Equal("obliqueTopLeft", (string?)properties.Descendants(A + "camera").Single().Attribute("prst"));
        Assert.Empty(properties.Descendants(A + "blip"));
        await using var opened = await PowerPointSdk.OpenAsync(PathName);
        var received = PowerPointSdk.GetDocument(opened).Slides[0].Objects[0];
        Assert.Equal(effects, received.Effects);
        Assert.Contains(opened.GetCompatibilityReport().Items, x => x.Notice.Code == "PPT-EFFECT-PREVIEW");
        Assert.DoesNotContain(opened.GetCompatibilityReport().Items, x => x.Notice.Code == "PPT-SHAPE");
    }

    [Fact]
    public async Task EditingLocalEffectsDoesNotRewriteAdjacentExtensionsOrTurnShapesIntoPictures()
    {
        await using (var source = PowerPointSdk.FromDocument(Deck(Shape()))) await source.SaveAsync(PathName);
        var original = Read();
        XNamespace vendor = "urn:test:preserve";
        original.Descendants(P + "spPr").Single().Add(new XElement(A + "extLst",
            new XElement(A + "ext", new XAttribute("uri", "urn:test"), new XElement(vendor + "name", "keep"))));
        Write(original);
        await using var session = await PowerPointSdk.OpenAsync(PathName);
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        foreach (var effects in new[] { All(), SlideShapeEffects.Create(glow: new("#A101FC", .72, 12)), null })
        {
            Assert.True(PowerPointSdk.SetShapeEffects(session, slide.Id, slide.Objects[0].Id, effects).Changed);
            var plan = session.PreviewSave(PathName);
            Assert.Contains(plan.Notices, x => x.Code == "PPT-PACKAGE-PRESERVED");
            Assert.False(plan.RequiresConfirmation);
            Assert.True((await session.SaveAsync(PathName)).SourceCommitted);
            var props = Read().Descendants(P + "spPr").Single();
            Assert.Equal("keep", props.Descendants(vendor + "name").Single().Value);
            Assert.Equal(A + "extLst", props.Elements().Last().Name);
            Assert.Equal(effects, SlideShapeEffects.Read(props));
            Assert.Single(props.Elements(A + "prstGeom"));
        }
    }

    [Fact]
    public async Task OriginalInnerShadowAndCustomCameraSurviveOtherEditsAndRebuild()
    {
        await using (var source = PowerPointSdk.FromDocument(Deck(Shape(All())))) await source.SaveAsync(PathName);
        var original = Read();
        var properties = original.Descendants(P + "spPr").Single();
        properties.Descendants(A + "camera").Single().SetAttributeValue("prst", "perspectiveRelaxed");
        properties.Descendants(A + "outerShdw").Single().AddBeforeSelf(
            new XElement(A + "innerShdw", new XAttribute("blurRad", 55200), new XElement(A + "schemeClr", new XAttribute("val", "accent3"))));
        Write(original);

        await using var session = await PowerPointSdk.OpenAsync(PathName);
        var deck = PowerPointSdk.GetDocument(session);
        var slide = deck.Slides[0];
        var shape = slide.Objects.Single();
        var effects = shape.Effects!;
        var support = effects.Capabilities(shape);
        Assert.Equal(SlideEffectKind.Depth | SlideEffectKind.Scene | SlideEffectKind.InnerShadow, support.PreservedOnly);
        Assert.Contains(session.GetCompatibilityReport().Items, x => x.Notice.Code == "PPT-EFFECT-PRESERVED");
        Assert.Throws<InvalidOperationException>(() => PowerPointSdk.SetShapeEffects(session, slide.Id, shape.Id, null));
        var moved = shape with { Bounds = shape.Bounds with { X = 42 } };
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test.move",
            [new SetSlides([slide with { Objects = [moved] }])]));
        await session.SaveAsync(PathName);
        Assert.Equal(effects, SlideShapeEffects.Read(Read().Descendants(P + "spPr").Single()));
        await using var copy = PowerPointSdk.FromDocument(Deck(moved));
        string fresh = Path.Combine(_folder.FullName, "fresh.pptx");
        await copy.SaveAsync(fresh);
        await using var opened = await PowerPointSdk.OpenAsync(fresh);
        Assert.Equal(effects, PowerPointSdk.GetDocument(opened).Slides[0].Objects[0].Effects);
        Assert.True(PowerPointSdk.SetShapeEffects(session, slide.Id, shape.Id, null, replacePreservedEffects: true).Changed);
        Assert.True(session.Undo());
        Assert.Equal(effects, PowerPointSdk.GetDocument(session).Slides[0].Objects[0].Effects);
    }

    [Fact]
    public void EffectParsingIsBoundedAndCannotInjectShapeContent()
    {
        Assert.Throws<ArgumentException>(() => SlideShapeEffects.Create());
        Assert.Throws<ArgumentOutOfRangeException>(() => SlideShapeEffects.Create(softEdge: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => SlideShapeEffects.Create(shadow: new(Direction: 360)));
        Assert.Throws<ArgumentOutOfRangeException>(() => SlideShapeEffects.Create(glow: new(Radius: 5000)));
        Assert.Throws<ArgumentException>(() => SlideShapeEffects.Create(depth: new(Color: "red")));
        Assert.Throws<InvalidDataException>(() => new SlideShapeEffects("<!DOCTYPE effects><effects/>"));
        Assert.Throws<InvalidDataException>(() => new SlideShapeEffects($"<effects xmlns:a='{A}'><a:spPr/></effects>"));
        Assert.Throws<InvalidDataException>(() => new SlideShapeEffects(new string('x', 65537)));
        var foreign = new XElement(P + "spPr", new XElement(A + "effectLst",
            new XElement(A + "fillOverlay", new XElement(A + "blip", new XAttribute(XNamespace.Get("urn:r") + "embed", "rId1")))));
        var limited = SlideShapeEffects.Read(foreign)!;
        Assert.True(limited.RequiresSourcePackage);
        Assert.Throws<InvalidDataException>(() => limited.Elements().ToArray());
        var huge = new XElement(P + "spPr", new XElement(A + "effectDag", Enumerable.Range(0, 513).Select(_ => new XElement(A + "cont"))));
        Assert.True(SlideShapeEffects.Read(huge)!.RequiresSourcePackage);
    }

    [Theory]
    [InlineData(72)]
    [InlineData(144)]
    public async Task VectorPngAndPdfUseTheSameSilhouetteWithoutFlattening(double dpi)
    {
        var deck = Deck(Shape(SlideShapeEffects.Create(new("#000000", .5, 4, 14, 0), new("#00AA44", .9, 10),
            new(8, .65, .8), 6)));
        await using var session = PowerPointSdk.FromDocument(deck);
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(Dpi: dpi, Background: PngBackground.Transparent));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        var factor = (int)(dpi / 72);
        byte Channel(int x, int y, int channel = 3) => raster.Pixels[((raster.Width * y + x) * factor) * 4 + channel];
        Assert.Equal(0, Channel(5, 5));
        Assert.Equal(255, Channel(85, 56));
        Assert.Equal(47, Channel(85, 56, 0));
        Assert.True(Channel(44, 56, 1) > Channel(44, 56, 0));
        Assert.InRange(Channel(155, 56), 90, 165);
        Assert.True(Channel(96, 100) > Channel(96, 126));
        Assert.Equal(0, Channel(96, 150));

        using var pdf = new MemoryStream();
        await session.ExportWithEnvironmentAsync(pdf, "Effects", FixedPageSettings.Capture());
        using var reader = PdfReader.Open(pdf.ToArray());
        Assert.Empty(reader.GetPage(1).GetImages());
        Assert.True(reader.GetPage(1).Paths.Count > 10);
    }

    private static SlideShapeEffects Preserved() =>
        new($"<effects xmlns:a='{A}'><a:effectLst><a:innerShdw blurRad='50800'><a:srgbClr val='6B3572'/></a:innerShdw></a:effectLst></effects>");

    [Fact]
    public async Task ApprovedAppearanceIsReversibleVersionedAndSeparateFromOriginalDrawingMl()
    {
        var native = Preserved();
        var preview = SlideShapeEffects.Create(glow: new("#A61660", .91, 13));
        await using (var source = PowerPointSdk.FromDocument(Deck(Shape(native)))) await source.SaveAsync(PathName);
        var original = Read();
        XNamespace other = "urn:test:neighbor";
        original.Descendants(P + "spPr").Single().Add(new XElement(A + "extLst",
            new XElement(A + "ext", new XAttribute("uri", "urn:metadata"), new XElement(other + "note", "keep"))));
        Write(original);

        await using var session = await PowerPointSdk.OpenAsync(PathName);
        var slide = PowerPointSdk.GetDocument(session).Slides.Single();
        var shape = slide.Objects.Single();
        var issue = Assert.Single(session.GetCompatibilityReport().Items.Where(x => x.Notice.Code == "PPT-EFFECT-PRESERVED"));
        Assert.Equal(new CompatibilityTarget(slide.Id, shape.Id), Assert.Single(issue.Notice.Targets));
        Assert.Contains("内阴影", issue.Notice.Message);
        var revision = session.GetSnapshot().Revision;
        Assert.True(PowerPointSdk.SetStaticEffectPreview(session, slide.Id, shape.Id, preview, revision).Changed);
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetStaticEffectPreview(session, slide.Id, shape.Id, null, revision));
        var updated = PowerPointSdk.GetDocument(session).Slides[0].Objects[0];
        var selected = updated.Effects!;
        Assert.Equal(native.DrawingXml, selected.DrawingXml);
        Assert.Equal(preview, selected.ApprovedPreview);
        Assert.Equal(SlideEffectKind.Glow, selected.Capabilities(updated).ApprovedAppearance);
        Assert.Equal(SlideEffectKind.InnerShadow, selected.Capabilities(updated).PreservedOnly);
        Assert.Throws<InvalidOperationException>(() => PowerPointSdk.SetShapeEffects(session, slide.Id, shape.Id, null));
        Assert.True(session.Undo());
        Assert.Equal(native, PowerPointSdk.GetDocument(session).Slides[0].Objects[0].Effects);
        Assert.True(session.Redo());
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(Dpi: 72, Background: PngBackground.Transparent));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        var pixel = (raster.Width * 56 + 44) * 4;
        Assert.True(raster.Pixels[pixel] > raster.Pixels[pixel + 1] && raster.Pixels[pixel + 3] > 0);

        Assert.Contains(session.PreviewSave(PathName).Notices, x => x.Code == "PPT-PACKAGE-PRESERVED");
        await session.SaveAsync(PathName);
        var root = Read();
        var props = root.Descendants(P + "spPr").Single();
        Assert.Single(props.Descendants(A + "innerShdw"));
        Assert.Empty(props.Descendants(A + "glow"));
        Assert.Single(props.Elements(A + "extLst"));
        Assert.Equal("keep", props.Descendants(other + "note").Single().Value);
        Assert.Equal(selected, SlideShapeEffects.Read(props));
        using (var package = global::DocumentFormat.OpenXml.Packaging.PresentationDocument.Open(PathName, false))
        {
            var validator = new global::DocumentFormat.OpenXml.Validation.OpenXmlValidator(
                global::DocumentFormat.OpenXml.FileFormatVersions.Office2021);
            Assert.Empty(validator.Validate(package).Select(error => error.Description));
        }

        await using var rebuilt = PowerPointSdk.FromDocument(Deck(updated));
        foreach (var format in new[] { Engine.DocumentFormat.Works, Engine.DocumentFormat.Pptx })
        {
            using var bytes = new MemoryStream();
            await rebuilt.SaveCopyAsync(bytes, format);
            bytes.Position = 0;
            await using var roundTrip = await PowerPointSdk.OpenAsync(bytes, new("file" + DocumentStore.Extension(format)));
            Assert.Equal(selected, PowerPointSdk.GetDocument(roundTrip).Slides[0].Objects[0].Effects);
        }

        var odp = session.PreviewSave(Path.ChangeExtension(PathName, ".odp"));
        Assert.Contains(odp.Notices, n => n.Code == "EXPORT-ODP-EFFECTS" && n.Impact == CompatibilityImpact.PotentialLoss &&
            n.Targets.Contains(new CompatibilityTarget(slide.Id, shape.Id)));
        await using var reopened = await PowerPointSdk.OpenAsync(PathName);
        var restored = PowerPointSdk.GetDocument(reopened).Slides.Single();
        Assert.Equal(selected, restored.Objects.Single().Effects);
        Assert.True(PowerPointSdk.SetStaticEffectPreview(reopened, restored.Id, restored.Objects[0].Id, null,
            reopened.GetSnapshot().Revision).Changed);
        await reopened.SaveAsync(PathName);
        Assert.Equal(native, SlideShapeEffects.Read(Read().Descendants(P + "spPr").Single()));
        Assert.Single(Read().Descendants(P + "spPr").Single().Element(A + "extLst")!.Elements(A + "ext"));
        Assert.Equal("keep", Read().Descendants(other + "note").Single().Value);
        props.Descendants(A + "innerShdw").Single().SetAttributeValue("blurRad", "65535");
        Write(root);
        await using var externallyEdited = await PowerPointSdk.OpenAsync(PathName);
        var changed = PowerPointSdk.GetDocument(externallyEdited).Slides[0].Objects[0].Effects!;
        Assert.Null(changed.ApprovedPreview);
        Assert.Contains("65535", changed.DrawingXml);
    }

    [Fact]
    public void ChangingAnotherTogglePreservesShadowAlignmentAndIdentityTransforms()
    {
        var original = new SlideShapeEffects($"<effects xmlns:a='{A}'><a:effectLst>" +
            "<a:outerShdw algn='tr' dist='190500' sx='100000' sy='100000' kx='0' ky='0' rotWithShape='false'>" +
            "<a:srgbClr val='AAA2AB'/></a:outerShdw></a:effectLst></effects>");
        var combined = SlideShapeEffects.Create(original.Shadow, new SlideGlow()).KeepNativeSettingsFrom(original);
        Assert.True(XNode.DeepEquals(original.Elements().Single().Element(A + "outerShdw"),
            combined.Elements().Single().Element(A + "outerShdw")));
        var scaled = SlideShapeEffects.Create(combined.Shadow! with { Distance = 8 }).KeepNativeSettingsFrom(combined);
        Assert.Equal(8, scaled.Shadow!.Distance);
        Assert.Equal("tr", (string?)scaled.Elements().Single().Element(A + "outerShdw")!.Attribute("algn"));
        Assert.Throws<InvalidOperationException>(() => scaled.KeepNativeSettingsFrom(Preserved()));
    }

    [Fact]
    public async Task APreviewCannotHideUnsupportedMarkupInsideAnotherPreview()
    {
        var kept = Preserved();
        Assert.Throws<InvalidDataException>(() => kept.WithApprovedPreview(kept));
        Assert.Throws<InvalidDataException>(() => All().WithApprovedPreview(All()));
        var approved = kept.WithApprovedPreview(All());
        Assert.Throws<ArgumentException>(() => kept.WithApprovedPreview(approved));
        var props = new XElement(P + "spPr", approved.Elements());
        var field = props.Descendants(XName.Get("effectPreview", "urn:jalium:works:slide-effects:1")).Single();
        field.Value = "<!DOCTYPE effects><effects/>";
        Assert.Equal(kept, SlideShapeEffects.Read(props));
        var shape = Shape(All());
        var deck = Deck(shape);
        await using var session = PowerPointSdk.FromDocument(deck);
        Assert.Throws<InvalidOperationException>(() => PowerPointSdk.SetStaticEffectPreview(session,
            deck.Slides[0].Id, shape.Id, All(), session.GetSnapshot().Revision));
        var extras = new XElement(P + "spPr", new XElement(A + "effectLst", new XElement(A + "blip")));
        var protectedShape = Shape(SlideShapeEffects.Read(extras));
        await using var protectedSession = PowerPointSdk.FromDocument(Deck(protectedShape));
        Assert.Throws<WorksSdkException>(() => protectedSession.PreviewSave(PathName));
        Assert.True(protectedSession.PreviewSave(Path.ChangeExtension(PathName, ".jwork")).RequiresConfirmation);
    }

    [Theory]
    [InlineData(81)]
    [InlineData(120)]
    public async Task ReflectionFadesMonotonicallyAtFractionalScale(int dpi)
    {
        await using var session = PowerPointSdk.FromDocument(Deck(Shape(
            SlideShapeEffects.Create(reflection: new(8, .76, .8)))));
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(Dpi: dpi, Background: PngBackground.Transparent));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        var alpha = Enumerable.Range((int)Math.Ceiling(95d * dpi / 72), 43 * dpi / 72)
            .Select(y => raster.Pixels[(raster.Width * y + 96 * dpi / 72) * 4 + 3]).ToArray();
        Assert.True(alpha[0] > 130);
        Assert.Equal(0, alpha[^1]);
        Assert.True(alpha.Zip(alpha.Skip(1)).All(pair => pair.First >= pair.Second));
    }

    private XElement Read()
    {
        using var zip = ZipFile.OpenRead(PathName);
        using var part = zip.GetEntry(SlidePart)!.Open();
        return XElement.Load(part);
    }

    private void Write(XElement content)
    {
        using var zip = ZipFile.Open(PathName, ZipArchiveMode.Update);
        zip.GetEntry(SlidePart)!.Delete();
        using var part = zip.CreateEntry(SlidePart).Open();
        content.Save(part);
    }
}
