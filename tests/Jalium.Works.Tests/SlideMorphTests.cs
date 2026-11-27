using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideMorphTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace P14 = "http://schemas.microsoft.com/office/powerpoint/2010/main";
    private static readonly XNamespace P159 = "http://schemas.microsoft.com/office/powerpoint/2015/09/main";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    [Theory]
    [InlineData(SlideMorphDetail.Objects, "byObject")]
    [InlineData(SlideMorphDetail.Words, "byWord")]
    [InlineData(SlideMorphDetail.Characters, "byChar")]
    public async Task NativeMorphRetainsItsFallbackDetailTimingAndExplicitName(SlideMorphDetail detail, string nativeOption)
    {
        var outgoing = Page(Shape(SlideObjectKind.Rectangle, 10));
        var incoming = Page(Shape(SlideObjectKind.Ellipse, 190));
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [outgoing, incoming]));
        PowerPointSdk.SetMorphKey(session, outgoing.Id, outgoing.Objects[0].Id, "Diagram");
        PowerPointSdk.SetMorphKey(session, incoming.Id, incoming.Objects[0].Id, "Diagram");
        var transition = new SlideTransition(SlideTransitionKind.Morph, 1475, AdvanceOnClick: false, AdvanceAfterMilliseconds: 2500, MorphDetail: detail);
        PowerPointSdk.SetTransition(session, incoming.Id, transition);
        foreach (var format in new[] { Engine.DocumentFormat.Pptx, Engine.DocumentFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            if (format == Engine.DocumentFormat.Pptx)
            {
                using (var native = Pptx.Open(stream, false))
                {
                    Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(issue => issue.Description));
                    Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2010).Validate(native).Select(issue => issue.Description));
                }
                stream.Position = 0;
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var part = archive.GetEntry("ppt/slides/slide2.xml")!.Open();
                var slide = XDocument.Load(part);
                var alternative = slide.Root!.Element(Mc + "AlternateContent")!;
                var choice = alternative.Element(Mc + "Choice")!.Element(P + "transition")!;
                Assert.Equal(nativeOption, (string?)choice.Element(P159 + "morph")!.Attribute("option"));
                Assert.Equal("1475", (string?)choice.Attribute(P14 + "dur"));
                Assert.NotNull(alternative.Element(Mc + "Fallback")!.Element(P + "transition")!.Element(P + "fade"));
                Assert.Contains(slide.Descendants(P + "cNvPr"), property => (string?)property.Attribute("name") == "!!Diagram");
            }
            stream.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(stream, new WorksOpenOptions("morph" + DocumentStore.Extension(format)));
            var loaded = PowerPointSdk.GetDocument(reopened);
            Assert.Equal(transition, loaded.Slides[1].Transition);
            if (format == Engine.DocumentFormat.Pptx && detail != SlideMorphDetail.Objects)
                Assert.Contains(reopened.Compatibility, notice => notice.Code == "PPT-MORPH-DETAIL" && notice.Impact == CompatibilityImpact.Information);
            else Assert.Empty(reopened.Compatibility);
            Assert.Equal("Diagram", loaded.Slides[1].Objects[0].MorphKey);
            Assert.Equal(SlideMorphTreatment.Interpolate, Assert.Single(PowerPointSdk.CreateMorphPlan(reopened, outgoing.Id, incoming.Id).Analysis.Pairs).Treatment);
        }
        Assert.True(session.Undo());
        Assert.Null(PowerPointSdk.GetDocument(session).Slides[1].Transition);
    }

    [Fact]
    public void DuplicateKeysMatchSameKindsInPaintOrderAndNeverMixWithAutomaticMatches()
    {
        var a = Shape(SlideObjectKind.Rectangle, 20, "dup");
        var b = Shape(SlideObjectKind.Rectangle, 80, "dup");
        var c = Shape(SlideObjectKind.Ellipse, 150, "dup");
        var privateSource = Shape(SlideObjectKind.Rectangle, 250, "explicit only");
        var autoSource = Shape(SlideObjectKind.Text, 10) with { Text = "Score" };
        var d = Shape(SlideObjectKind.Ellipse, 220, "dup");
        var e = Shape(SlideObjectKind.Rectangle, 330, "dup");
        var f = Shape(SlideObjectKind.Rectangle, 90, "dup");
        var unrelated = Shape(SlideObjectKind.Rectangle, 260);
        var autoTarget = Shape(SlideObjectKind.Text, 55) with { Text = "Score" };
        var plan = new SlideMorphPlan(Page(a, b, c, privateSource, autoSource), Page(d, e, f, unrelated, autoTarget));
        Assert.Equal("dup", Assert.Single(plan.Analysis.RepeatedKeys));
        Assert.Equal(1, plan.Analysis.Leaving);
        Assert.Equal(1, plan.Analysis.Entering);
        Assert.Equal([(c.Id, d.Id), (a.Id, e.Id), (b.Id, f.Id), (autoSource.Id, autoTarget.Id)],
            plan.Analysis.Pairs.Select(pair => (pair.OutgoingId, pair.IncomingId)));
        Assert.Equal(plan.Evaluate(.5).Layers.ToArray(), plan.Evaluate(.5).Layers.ToArray());
    }

    [Fact]
    public void IntermediateFrameInterpolatesShapeCornerRotationPaintAndOpacityWithExactEndpoints()
    {
        var source = Shape(SlideObjectKind.Rectangle, 15, "shape") with { Rotation = 350, Fill = "#204060" };
        var target = Shape(SlideObjectKind.Ellipse, 115, "shape") with { Rotation = 10, Fill = "#6080A0", Bounds = new(115, 120, 100, 80) };
        var before = Page(source) with { Background = "#000000" };
        var after = Page(target) with { Background = "#FFFFFF" };
        var plan = new SlideMorphPlan(before, after);
        Assert.Equal(source, Assert.Single(plan.Evaluate(0).Layers).Object);
        Assert.Equal(target, Assert.Single(plan.Evaluate(1).Layers).Object);
        Assert.Equal(target, Assert.Single(plan.Evaluate(.5, reduceMotion: true).Layers).Object);
        var frame = plan.Frame(.5, ImmutableDictionary<Guid, double>.Empty.Add(source.Id, .8),
            ImmutableDictionary<Guid, double>.Empty.Add(target.Id, .2));
        var interpolated = Assert.Single(frame.Layers);
        Assert.Equal("#808080", frame.Background);
        Assert.Equal("#406080", interpolated.Object.Fill);
        Assert.Equal(new LogicalBounds(65, 70, 75, 55), interpolated.Object.Bounds);
        Assert.Equal(0, interpolated.Object.Rotation % 360);
        Assert.Equal(.5, interpolated.CornerFraction);
        Assert.Equal(.5, interpolated.Opacity);
    }

    [Fact]
    public void ChangedPicturesFadeTogetherWhileDifferentKindsFadeAtTheirOriginalLocations()
    {
        var image1 = Shape(SlideObjectKind.Image, 8, "picture") with { AssetId = Guid.NewGuid() };
        var image2 = Shape(SlideObjectKind.Image, 48, "picture") with { AssetId = Guid.NewGuid() };
        var line = Shape(SlideObjectKind.Line, 76, "different");
        var text = Shape(SlideObjectKind.Text, 120, "different");
        var shared = Guid.NewGuid();
        var cropOld = Shape(SlideObjectKind.Image, 20, "same") with { AssetId = shared, Crop = new(.2, .1, .4, .2) };
        var cropNew = Shape(SlideObjectKind.Image, 80, "same") with { AssetId = shared, Crop = new(.4, .1, .1, .4) };
        var plan = new SlideMorphPlan(Page(image1, line, cropOld), Page(image2, text, cropNew));
        var layers = plan.Evaluate(.5).Layers;
        Assert.Equal(SlideMorphTreatment.InterpolateWithFade, plan.Analysis.Pairs.Single(pair => pair.Key == "picture").Treatment);
        Assert.Equal(SlideMorphTreatment.Fade, plan.Analysis.Pairs.Single(pair => pair.Key == "different").Treatment);
        Assert.Equal(28, layers.Single(layer => layer.Object.Id == image1.Id).Object.Bounds.X);
        Assert.Equal(28, layers.Single(layer => layer.Object.Id == image2.Id).Object.Bounds.X);
        Assert.Equal(76, layers.Single(layer => layer.Object.Id == line.Id).Object.Bounds.X);
        Assert.Equal(120, layers.Single(layer => layer.Object.Id == text.Id).Object.Bounds.X);
        Assert.Equal(.5, layers.Single(layer => layer.Object.Id == line.Id).Opacity);
        var crop = layers.Single(layer => layer.Object.Id == cropNew.Id).Object.Crop!;
        Assert.Equal(.3, crop.Left, 8);
        Assert.Equal(.25, crop.Right, 8);
    }

    [Fact]
    public void MorphUsesTheDestinationTimingAndSkipsHiddenSlides()
    {
        var first = Page(Shape(SlideObjectKind.Rectangle, 20));
        var hidden = Page() with { Hidden = true };
        var last = Page(Shape(SlideObjectKind.Rectangle, 40)) with { Transition = new(SlideTransitionKind.Morph, 900) };
        var timeline = new SlideShowTimeline([first, hidden, last], 0);
        Assert.True(timeline.Click(500));
        Assert.Equal(0, timeline.Outgoing);
        Assert.Equal(2, timeline.Navigation.Current);
        Assert.Equal(.5, timeline.Progress(950));
        Assert.False(timeline.IsAnimating(1400));
    }

    private static Slide Page(params SlideObject[] items) => new(Guid.NewGuid(), "#FFFFFF", [.. items]);

    private static SlideObject Shape(SlideObjectKind kind, double x, string? key = null) =>
        new(Guid.NewGuid(), kind, new(x, 20, 50, 30), Fill: "#204060") { MorphKey = key };
}
