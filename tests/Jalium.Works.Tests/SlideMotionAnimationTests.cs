using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using NativeDeck = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlideMotionAnimationTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";

    [Fact]
    public async Task NativePptxAndJworkPreserveFlyEmphasisAndEditableBezierPathTiming()
    {
        var target = Shape();
        var slide = Page(target);
        var path = new SlideMotionPath(default,
            [new(new(.2, -.1), new(.06, -.1), new(.16, -.15)), new(new(.25, 0))], Closed: true);
        var effects = new SlideAnimation[]
        {
            Animate(target, SlideAnimationKind.FlyIn) with
                { Direction = SlideAnimationDirection.TopRight, Easing = new(.25, .5), RepeatCount = 2, AutoReverse = true },
            Animate(target, SlideAnimationKind.Spin) with { RotationDegrees = -90, RepeatCount = 3 },
            Animate(target, SlideAnimationKind.GrowShrink) with { Scale = new(1.25, .8), AutoReverse = true },
            Animate(target, SlideAnimationKind.MotionPath) with { Path = path, Easing = new(.5, .5) },
            Animate(target, SlideAnimationKind.FlyOut) with { Direction = SlideAnimationDirection.BottomLeft }
        };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        PowerPointSdk.SetAnimations(session, slide.Id, [.. effects]);

        foreach (var format in new[] { WorksFormat.Pptx, WorksFormat.Works })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format);
            if (format == WorksFormat.Pptx)
            {
                using var office = NativeDeck.Open(new MemoryStream(data.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2010).Validate(office));
                var timing = Part(data).Element(P + "timing")!;
                Assert.Equal(["entr:2", "emph:8", "emph:6", "path:0", "exit:2"], timing.Descendants(P + "cTn")
                    .Where(node => node.Attribute("presetID") is not null)
                    .Select(node => (string?)node.Attribute("presetClass") + ":" + (string?)node.Attribute("presetID")));
                Assert.Equal("M 0 0 C 0.06 -0.1 0.16 -0.15 0.2 -0.1 L 0.25 0 Z",
                    (string?)Assert.Single(timing.Descendants(P + "animMotion")).Attribute("path"));
                Assert.Equal("-5400000", (string?)Assert.Single(timing.Descendants(P + "animRot")).Attribute("by"));
                Assert.Equal(4, timing.Descendants(P + "anim").Count());
            }
            data.Position = 0;
            await using var restored = await PowerPointSdk.OpenAsync(data, new WorksOpenOptions("motion" + DocumentStore.Extension(format)));
            Assert.DoesNotContain(restored.Compatibility, notice => notice.Code == "PPT-ANIMATION");
            var actual = PowerPointSdk.GetAnimations(restored, slide.Id);
            Assert.Equal(effects.Select(effect => effect with { Path = null }), actual.Select(effect => effect with { Path = null }));
            Assert.Equal(path.Start, actual[3].Path?.Start);
            Assert.True(actual[3].Path?.Closed);
            Assert.Equal(path.Segments.ToArray(), actual[3].Path!.Segments.ToArray());
            var reopenedTarget = Assert.Single(PowerPointSdk.GetDocument(restored).Slides[0].Objects);
            Assert.Equal(target.Id, reopenedTarget.Id);
            Assert.Equal(target.Bounds, reopenedTarget.Bounds);
            Assert.Equal(target.Rotation, reopenedTarget.Rotation);
            Assert.Equal(target.Fill, reopenedTarget.Fill);
        }
    }

    [Fact]
    public async Task MotionEvaluationSeeksByDistanceAndComposesAppearanceWithoutEditingTheSlide()
    {
        var target = Shape();
        var slide = Page(target) with
        {
            Animations =
            [
                Animate(target, SlideAnimationKind.MotionPath, SlideAnimationTrigger.OnClick) with
                {
                    Path = new(default, [new(new(.25, 0)), new(new(.25, .5))]),
                    AutoReverse = true, RepeatCount = 2
                },
                Animate(target, SlideAnimationKind.Spin) with { RotationDegrees = -90 },
                Animate(target, SlideAnimationKind.GrowShrink) with { Scale = new(1.5, .5) }
            ]
        };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 800, 400));
        Assert.Empty(PowerPointSdk.EvaluateAnimations(session, slide.Id, 100).Transforms);

        SlideAnimationTransform Pose(long time) => PowerPointSdk.EvaluateAnimations(session, slide.Id, time, [100]).Transforms[target.Id];
        Assert.Equal(new SlideAnimationTransform(100, 0, 1.125, .875, -22.5), Pose(350));
        Assert.Equal(new SlideAnimationTransform(200, 100, 1.375, .625, -67.5), Pose(850));
        Assert.Equal(100, Pose(1350).OffsetY);
        Assert.Equal(100, Pose(2350).OffsetX);
        Assert.Equal(new SlideAnimationTransform(0, 0, 1.5, .5, -90), Pose(4100));
        Assert.Equal(new SlideAnimationTransform(100, 0, 1.125, .875, -22.5), Pose(350));
        Assert.Same(target, PowerPointSdk.GetDocument(session).Slides[0].Objects[0]);

        var timeline = new SlideShowTimeline([slide], 0, width: 800, height: 400);
        Assert.True(timeline.TryAnimationStep(100));
        Assert.Equal(new SlideAnimationTransform(0, 0, 1.5, .5, -90), timeline.Frame(350, reduceMotion: true).Transforms[target.Id]);
        Assert.False(timeline.Frame(350, reduceMotion: true).IsInterpolating);
        timeline.Replay(900);
        Assert.Empty(timeline.Frame(905).Transforms);
    }

    [Fact]
    public async Task FlyVisibilityFollowsPhaseAndLinksFollowTheDisplayedObject()
    {
        var target = Shape() with { ClickAction = new(SlideActionKind.First) };
        var slide = Page(target) with
        {
            Animations =
            [
                Animate(target, SlideAnimationKind.FlyIn, SlideAnimationTrigger.OnClick) with { Direction = SlideAnimationDirection.Left },
                Animate(target, SlideAnimationKind.FlyOut, SlideAnimationTrigger.AfterPrevious) with { Direction = SlideAnimationDirection.Bottom }
            ]
        };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 800, 400));
        SlideAnimationFrame Frame(long time) => PowerPointSdk.EvaluateAnimations(session, slide.Id, time, [100]);
        Assert.Equal(0, Frame(0).Opacities[target.Id]);
        var entering = Frame(600);
        Assert.Equal(-100, entering.Transforms[target.Id].OffsetX);
        Assert.Equal(1, entering.Opacities[target.Id]);
        Assert.Null(SlideActionHitTest.ObjectAt(slide, 150, 100, 2, transforms: entering.Transforms));
        var clicked = SlideActionHitTest.ObjectAt(slide, 50, 100, 2, transforms: entering.Transforms);
        Assert.Equal(target.ClickAction, clicked?.ClickAction);
        Assert.Equal(0, clicked?.Bounds.X);
        var leaving = Frame(1600);
        Assert.Equal(160, leaving.Transforms[target.Id].OffsetY);
        Assert.Equal(1, leaving.Opacities[target.Id]);
        Assert.Equal(0, Frame(2100).Opacities[target.Id]);

        var timeline = new SlideShowTimeline([slide, Page(Shape())], 0, width: 800, height: 400);
        Assert.True(timeline.TryAnimationStep(100));
        Assert.True(timeline.Next(1600));
        Assert.Equal(leaving.Transforms[target.Id], timeline.OutgoingTransforms[target.Id]);
    }

    [Fact]
    public void MorphStartsFromTheLastPathPositionAndKeepsOtherInterpolations()
    {
        var outgoing = Shape() with { MorphKey = "Moving" };
        var other = Shape() with { MorphKey = "Independent", Bounds = new(100, 270, 100, 40) };
        var next = outgoing with { Id = Guid.NewGuid(), Bounds = outgoing.Bounds with { X = 260 } };
        var nextOther = other with { Id = Guid.NewGuid(), Bounds = other.Bounds with { X = 340 } };
        var plan = new SlideMorphPlan(Page(outgoing, other), Page(next, nextOther));
        var positions = System.Collections.Immutable.ImmutableDictionary<Guid, SlideAnimationTransform>.Empty
            .Add(outgoing.Id, new(80, 0, 1, 1, 0));
        var frame = plan.Frame(.5, null, null, positions);
        Assert.Equal(220, frame.Layers.Single(layer => layer.Object.Id == next.Id).Object.Bounds.X);
        Assert.Equal(220, frame.Layers.Single(layer => layer.Object.Id == nextOther.Id).Object.Bounds.X);

        var scaled = plan.Frame(.5, null, null, positions.SetItem(outgoing.Id, new(80, 0, 2, 1, 0)));
        Assert.Equal(.5, scaled.Layers.Single(layer => layer.Object.Id == outgoing.Id).Opacity);
        Assert.Equal(220, scaled.Layers.Single(layer => layer.Object.Id == nextOther.Id).Object.Bounds.X);
    }

    [Fact]
    public async Task UnsupportedPathReportsItsTimingGroupWhileAnIndependentEffectRemainsAvailable()
    {
        var first = Shape();
        var second = Shape();
        var slide = Page(first, second) with
        {
            Animations =
            [
                Animate(first, SlideAnimationKind.MotionPath, SlideAnimationTrigger.OnClick) with { Path = SlideMotionPath.Line(.2, 0) },
                Animate(second, SlideAnimationKind.Spin, SlideAnimationTrigger.OnClick)
            ]
        };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        using var data = new MemoryStream();
        await session.SaveCopyAsync(data, WorksFormat.Pptx);
        using (var zip = new ZipArchive(data, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry("ppt/slides/slide1.xml")!;
            XElement xml;
            using (var stream = entry.Open()) xml = XElement.Load(stream);
            Assert.Single(xml.Descendants(P + "animMotion")).SetAttributeValue("origin", "parent");
            entry.Delete();
            using var output = zip.CreateEntry("ppt/slides/slide1.xml").Open();
            xml.Save(output);
        }
        data.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(data, new WorksOpenOptions("unknown-path.pptx"));
        var notice = Assert.Single(reopened.Compatibility, item => item.Code == "PPT-ANIMATION");
        Assert.Contains("第 1 组（对象 2）", notice.Message);
        Assert.Equal(SlideAnimationKind.Spin, Assert.Single(PowerPointSdk.GetAnimations(reopened, slide.Id)).Kind);
    }

    private static XElement Part(MemoryStream data)
    {
        data.Position = 0;
        using var zip = new ZipArchive(data, ZipArchiveMode.Read, leaveOpen: true);
        using var stream = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
        return XElement.Load(stream);
    }

    private static Slide Page(params SlideObject[] shapes) => new(Guid.NewGuid(), "#FFFFFF", [.. shapes]);
    private static SlideObject Shape() => new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(100, 80, 100, 40), Fill: "#386CAB");
    private static SlideAnimation Animate(SlideObject target, SlideAnimationKind effect, SlideAnimationTrigger trigger = SlideAnimationTrigger.WithPrevious)
        => new(Guid.NewGuid(), target.Id, effect, trigger, 1000);
}
