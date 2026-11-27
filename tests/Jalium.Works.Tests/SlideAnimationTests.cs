using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideAnimationTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";

    [Fact]
    public async Task NativePptxAndJworkRetainTimedEffectsAndReorderedObjectTargets()
    {
        var first = Shape("Image metrics");
        var second = Shape("Release checklist");
        var slide = Page(first, second);
        var sequence = new[]
        {
            Effect(first, SlideAnimationKind.FadeIn, SlideAnimationTrigger.OnClick, 825, delay: 115, repeats: 2, reverse: true),
            Effect(second, SlideAnimationKind.Appear, SlideAnimationTrigger.WithPrevious, 1, delay: 90),
            Effect(second, SlideAnimationKind.FadeOut, SlideAnimationTrigger.AfterPrevious, 250, delay: 65),
            Effect(first, SlideAnimationKind.Disappear, SlideAnimationTrigger.OnClick, 1)
        };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        PowerPointSdk.SetAnimations(session, slide.Id, [.. sequence]);
        var edited = PowerPointSdk.GetDocument(session).Slides[0];
        Apply(session, edited with { Objects = [second, first] });
        foreach (var (format, name) in new[] { (Engine.DocumentFormat.Pptx, "timed.pptx"), (Engine.DocumentFormat.Works, "timed.jwork") })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            if (format == Engine.DocumentFormat.Pptx)
            {
                using (var native = Pptx.Open(stream, false)) Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2010).Validate(native));
                stream.Position = 0;
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
                {
                    var timing = Read(zip).Element(P + "timing")!;
                    Assert.Contains(timing.Descendants(P + "cTn"), item => (string?)item.Attribute("nodeType") == "mainSeq");
                    Assert.Equal(["clickEffect", "withEffect", "afterEffect", "clickEffect"], timing.Descendants(P + "cTn")
                        .Where(item => item.Attribute("presetID") is not null).Select(item => (string?)item.Attribute("nodeType")));
                    var fades = timing.Descendants(P + "animEffect").ToArray();
                    Assert.Equal("3", (string?)fades[0].Descendants(P + "spTgt").Single().Attribute("spid"));
                    Assert.Equal("2", (string?)fades[1].Descendants(P + "spTgt").Single().Attribute("spid"));
                    Assert.Equal("2000", (string?)fades[0].Descendants(P + "cTn").Single().Attribute("repeatCount"));
                    Assert.Equal("1", (string?)fades[0].Descendants(P + "cTn").Single().Attribute("autoRev"));
                }
                stream.Position = 0;
            }
            await using var loaded = await PowerPointSdk.OpenAsync(stream, new(name));
            Assert.Empty(loaded.Compatibility);
            Assert.Equal(sequence, PowerPointSdk.GetAnimations(loaded, slide.Id));
            Assert.Equal(new[] { second, first }, PowerPointSdk.GetDocument(loaded).Slides[0].Objects, new ShapeModelComparer());
        }
    }

    [Fact]
    public async Task UnsupportedAnimationGroupReportsLossAndLeavesIndependentGroupAvailable()
    {
        var item = Shape("Fade backwards");
        var slide = Page(item);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        PowerPointSdk.SetAnimations(session, slide.Id, [
            Effect(item, SlideAnimationKind.FadeIn, SlideAnimationTrigger.OnClick, 400),
            Effect(item, SlideAnimationKind.FadeOut, SlideAnimationTrigger.OnClick, 700)
        ]);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, Engine.DocumentFormat.Pptx);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            const string path = "ppt/slides/slide1.xml";
            var xml = Read(zip);
            xml.Descendants(P + "animEffect").First().SetAttributeValue("filter", "wipe(left)");
            zip.GetEntry(path)!.Delete();
            using var output = zip.CreateEntry(path).Open();
            xml.Save(output);
        }
        byte[] bytes = stream.ToArray();
        stream.Position = 0;
        await using var loaded = await PowerPointSdk.OpenAsync(stream, new("mixed.pptx"));
        Assert.Contains(loaded.Compatibility, notice => notice.Code == "PPT-ANIMATION");
        Assert.Equal(SlideAnimationKind.FadeOut, Assert.Single(PowerPointSdk.GetAnimations(loaded, slide.Id)).Kind);
        using var copy = new MemoryStream();
        await loaded.SaveCopyAsync(copy, Engine.DocumentFormat.Pptx);
        Assert.Equal(bytes, copy.ToArray());
    }

    [Fact]
    public async Task AbsoluteEvaluationIsDeterministicWithDelayRepeatReverseAndManualClicks()
    {
        var title = Shape("Symmetric animation");
        var slide = Page(title);
        var animation = Effect(title, SlideAnimationKind.FadeIn, SlideAnimationTrigger.OnClick, 800, delay: 100, repeats: 2, reverse: true);
        var deck = new PresentationDocument(Guid.NewGuid(), [slide]);
        await using var session = PowerPointSdk.FromDocument(deck);
        PowerPointSdk.SetAnimations(session, slide.Id, [animation]);
        SlideAnimationFrame Frame(long time) => PowerPointSdk.EvaluateAnimations(session, slide.Id, time, [220]);
        Assert.Equal(0, Frame(219).Opacities[title.Id]);
        Assert.Equal(1, Frame(219).RemainingClicks);
        Assert.Equal(320, Frame(220).NextChangeAt);
        Assert.Equal(.5, Frame(720).Opacities[title.Id]);
        Assert.Equal(1, Frame(1120).Opacities[title.Id]);
        Assert.Equal(.5, Frame(1520).Opacities[title.Id]);
        Assert.Equal(0, Frame(1920).Opacities[title.Id]);
        Assert.Equal(.5, Frame(2320).Opacities[title.Id]);
        Assert.Equal(3520, Frame(3520).CompletionTime);
        Assert.Equal(0, Frame(3520).Opacities[title.Id]);
        Assert.Equal(.5, Frame(720).Opacities[title.Id]); // Seeking backward does not depend on intervening frames.
        Assert.Same(title, PowerPointSdk.GetDocument(session).Slides[0].Objects[0]);
        Assert.Equal(0, PowerPointSdk.EvaluateAnimations(session, slide.Id, 9000).Opacities[title.Id]);
    }

    [Fact]
    public void LiveSlideClockWaitsForAnimationAndRestartsPriorCuesOnReplay()
    {
        var first = Shape("A");
        var second = Shape("B");
        var third = Shape("C");
        var slide = Page(first, second, third) with
        {
            Transition = new(AdvanceOnClick: false, AdvanceAfterMilliseconds: 100),
            Animations = [
                Effect(first, SlideAnimationKind.FadeIn, SlideAnimationTrigger.WithPrevious, 300),
                Effect(second, SlideAnimationKind.Appear, SlideAnimationTrigger.OnClick, 1),
                Effect(third, SlideAnimationKind.FadeOut, SlideAnimationTrigger.AfterPrevious, 200, delay: 9)
            ]
        };
        var timeline = new SlideShowTimeline([slide, Page()], 0);
        Assert.Null(timeline.AdvanceAt);
        Assert.True(timeline.TryAnimationStep(100));
        Assert.Equal(1, timeline.Frame(299).RemainingClicks);
        Assert.False(timeline.Click(300));
        Assert.True(timeline.TryAnimationStep(301));
        Assert.Equal(1, timeline.Frame(301).Opacities[second.Id]);
        Assert.Equal(1, timeline.Frame(310).Opacities[third.Id]);
        Assert.Equal(.5, timeline.Frame(411).Opacities[third.Id]);
        Assert.Equal(611, timeline.AdvanceAt);
        Assert.False(timeline.Advance(610));
        timeline.Replay(650);
        Assert.Null(timeline.AdvanceAt);
        Assert.Equal(0, timeline.Frame(650).Opacities[second.Id]);
        Assert.Equal(1, timeline.Frame(650).Opacities[third.Id]);
        Assert.True(timeline.TryAnimationStep(950));
        Assert.True(timeline.Advance(1260));
        Assert.Equal(1, timeline.Navigation.Current);
        Assert.Equal(0, timeline.OutgoingOpacity[third.Id]);
    }

    [Fact]
    public async Task RemovingObjectsRemovesOnlyTheirAnimationsAndUndoRestoresThem()
    {
        var first = Shape("First");
        var second = Shape("Second");
        var slide = Page(first, second) with
        {
            Animations = [
                Effect(first, SlideAnimationKind.FadeIn, SlideAnimationTrigger.OnClick, 220),
                Effect(second, SlideAnimationKind.Appear, SlideAnimationTrigger.AfterPrevious, 1)
            ]
        };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        var invalid = slide.Animations[0] with { ObjectId = Guid.NewGuid() };
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetAnimations(session, slide.Id, [invalid]));
        Apply(session, slide with { Objects = [second] });
        Assert.Equal(second.Id, Assert.Single(PowerPointSdk.GetAnimations(session, slide.Id)).ObjectId);
        Assert.True(session.Undo());
        Assert.Equal(slide.Animations, PowerPointSdk.GetAnimations(session, slide.Id));
    }

    private static Slide Page(params SlideObject[] items) => new(Guid.NewGuid(), "#FFFFFF", [.. items]);
    private static SlideObject Shape(string label) => new(Guid.NewGuid(), SlideObjectKind.Text, new(6, 20, 110, 55), label);
    private static SlideAnimation Effect(SlideObject item, SlideAnimationKind kind, SlideAnimationTrigger trigger,
        uint duration, uint delay = 0, uint repeats = 1, bool reverse = false) =>
        new(Guid.NewGuid(), item.Id, kind, trigger, duration, delay, repeats, reverse);
    private static void Apply(WorksSession session, Slide slide) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision,
        Guid.NewGuid(), "animation-test", [new SetSlides([slide])]));

    private static XElement Read(ZipArchive zip)
    {
        using var stream = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
        return XElement.Load(stream);
    }

    private sealed class ShapeModelComparer : IEqualityComparer<SlideObject>
    {
        public bool Equals(SlideObject? left, SlideObject? right) => left?.Id == right?.Id && left?.Text == right?.Text && left?.Bounds == right?.Bounds;
        public int GetHashCode(SlideObject item) => item.Id.GetHashCode();
    }
}
