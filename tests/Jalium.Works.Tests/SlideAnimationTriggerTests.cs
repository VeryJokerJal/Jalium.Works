using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideAnimationTriggerTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";

    [Fact]
    public async Task NativePptxAndJworkPreserveIndependentTriggerGroupsAndRehearsalClicks()
    {
        var title = Shape("Summary");
        var reveal = Shape("Show details");
        var hide = Shape("Close details");
        var panel = Shape("Details");
        var badge = Shape("Confirmed");
        var slide = Page(title, reveal, hide, panel, badge) with
        {
            Animations = [
                Effect(title),
                Effect(panel, reveal) with { DelayMilliseconds = 55 },
                Effect(badge, reveal) with { Trigger = SlideAnimationTrigger.AfterPrevious, DelayMilliseconds = 85 },
                Effect(badge, reveal) with { Kind = SlideAnimationKind.FadeOut },
                Effect(panel, hide) with { Kind = SlideAnimationKind.FadeOut }
            ]
        };
        var recorded = new SlideRehearsal(3800, [100])
        {
            ObjectClicks = [new(reveal.Id, 750), new(hide.Id, 1850), new(reveal.Id, 2200)]
        };
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        PowerPointSdk.SetRehearsal(session, [new(slide.Id, recorded)]);
        foreach (var format in new[] { Engine.DocumentFormat.Pptx, Engine.DocumentFormat.Works })
        {
            using var payload = new MemoryStream();
            await session.SaveCopyAsync(payload, format);
            payload.Position = 0;
            if (format == Engine.DocumentFormat.Pptx)
            {
                using (var native = Pptx.Open(payload, false))
                    Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(native).Select(error => error.Description));
                payload.Position = 0;
                using var zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
                var xml = Read(zip);
                var sequences = xml.Descendants(P + "cTn").Where(node => (string?)node.Attribute("nodeType") == "interactiveSeq").ToArray();
                Assert.Equal(["3", "4"], sequences.Select(node =>
                    (string?)node.Element(P + "stCondLst")!.Descendants(P + "spTgt").Single().Attribute("spid")));
                Assert.All(sequences, node => Assert.Equal("all", (string?)node.Element(P + "endSync")?.Element(P + "rtn")?.Attribute("val")));
                Assert.Equal(["0", "indefinite"], sequences[0].Element(P + "childTnLst")!.Elements(P + "par").Select(group =>
                    (string?)group.Descendants(P + "cond").First().Attribute("delay")));
                Assert.Equal(["0", "1"], xml.Descendants(P + "bldP").Where(build => (string?)build.Attribute("spid") == "6")
                    .Select(build => (string?)build.Attribute("grpId")));
            }
            payload.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(payload, new("trigger" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            Assert.Equal<SlideAnimation>(slide.Animations, PowerPointSdk.GetAnimations(reopened, slide.Id));
            Assert.True(recorded.SameTiming(PowerPointSdk.GetRehearsal(reopened).Single().Take));
            Assert.Equal(1200u, PowerPointSdk.GetDocument(reopened).Slides[0].Transition!.AdvanceAfterMilliseconds);
        }
    }

    [Fact]
    public async Task AbsoluteEvaluationUsesIndependentClicksAndKeepsPriorStateThroughDelayedRestarts()
    {
        var button = Shape("Open");
        var close = Shape("Close");
        var panel = Shape("Overview");
        var pointer = Shape("Emphasis");
        var extra = Shape("Confirmed");
        var title = Shape("Agenda");
        var slide = Page(button, close, panel, pointer, extra, title) with
        {
            Animations = [
                Effect(panel, button) with { DelayMilliseconds = 100 },
                Effect(title),
                Effect(pointer, button) with { Kind = SlideAnimationKind.Spin, Trigger = SlideAnimationTrigger.WithPrevious,
                    RotationDegrees = 90, DurationMilliseconds = 600 },
                Effect(extra, button) with { Kind = SlideAnimationKind.Appear, DurationMilliseconds = 1 },
                Effect(panel, close) with { Kind = SlideAnimationKind.FadeOut, DurationMilliseconds = 300 }
            ]
        };
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        SlideAnimationFrame At(long time) => PowerPointSdk.EvaluateAnimationsWithTriggers(session, slide.Id, time,
            [new(button.Id, 100), new(close.Id, 900), new(button.Id, 1000), new(button.Id, 1400)], [1600]);

        Assert.Equal(0, At(50).Opacities[panel.Id]);
        var opening = At(400);
        Assert.Equal(.5, opening.Opacities[panel.Id]);
        Assert.Equal(30, opening.Transforms[pointer.Id].RotationDegrees, 8);
        Assert.Equal(1, opening.RemainingClicks);
        Assert.Equal(0, opening.Opacities[title.Id]);
        var second = At(1100);
        Assert.Equal(1, second.Opacities[extra.Id]);
        Assert.Equal(1d / 3, second.Opacities[panel.Id], 8);
        var delayed = At(1450);
        Assert.Equal(0, delayed.Opacities[panel.Id]);
        Assert.Equal(1500, delayed.NextChangeAt);
        Assert.Equal(.5, At(1700).Opacities[panel.Id]);
        Assert.Equal(.5, At(400).Opacities[panel.Id]);
        Assert.Equal(2100, At(2600).CompletionTime);
        Assert.Same(panel, PowerPointSdk.GetDocument(session).Slides[0].Objects[2]);
        Assert.Throws<ArgumentException>(() => PowerPointSdk.EvaluateAnimationsWithTriggers(session, slide.Id, 0,
            [new(button.Id, 100), new(button.Id, 101)]));
        Assert.Throws<ArgumentException>(() => PowerPointSdk.EvaluateAnimationsWithTriggers(session, slide.Id, 0,
            [new(panel.Id, 100)]));
    }

    [Fact]
    public void LiveShowRecordsTriggerClicksAndReplaysThemBeforeAutomaticAdvance()
    {
        var button = Shape("Expand");
        var card = Shape("Quarterly totals");
        var next = Page(Shape("Next slide"));
        var first = Page(button, card) with { Animations = [Effect(card, button)] };
        var recording = new SlideShowTimeline([first, next], 0, rehearsing: true);
        Assert.True(recording.HasObjectAnimationTrigger(button.Id));
        Assert.False(recording.TryObjectAnimation(card.Id, 500));
        Assert.True(recording.TryObjectAnimation(button.Id, 500));
        Assert.False(recording.TryObjectAnimation(button.Id, 550));
        Assert.Throws<InvalidDataException>(() => recording.CaptureRehearsal(799));
        Assert.Equal(.5, recording.Frame(700).Opacities[card.Id]);
        var take = recording.CaptureRehearsal(1300);
        Assert.Empty(take.AnimationClicks);
        Assert.Equal(new SlideAnimationObjectClick(button.Id, 500), Assert.Single(take.ObjectClicks));
        Assert.Equal(400u, take.AdvanceDelay(first.Animations));
        recording.Replay(1400);
        Assert.Equal(0, recording.Frame(1450).Opacities[card.Id]);
        Assert.True(recording.TryObjectAnimation(button.Id, 1550));

        first = first with { Rehearsal = take, Transition = new(AdvanceAfterMilliseconds: take.AdvanceDelay(first.Animations)) };
        var playback = new SlideShowTimeline([first, next], 0);
        Assert.Null(playback.AdvanceAt);
        Assert.Equal(500L, playback.NextFrameAt(playback.Frame(0)));
        Assert.False(playback.Advance(499));
        Assert.Equal(0, playback.Frame(499).Opacities[card.Id]);
        Assert.False(playback.Advance(700));
        Assert.Equal(.5, playback.Frame(700).Opacities[card.Id]);
        Assert.Equal(1300L, playback.AdvanceAt);
        Assert.True(playback.Advance(1300));
        Assert.Equal(1, playback.Navigation.Current);
        Assert.Equal(1, playback.OutgoingOpacity[card.Id]);
        Assert.True(playback.Back(1500));
        Assert.Equal(0, playback.Frame(1500).Opacities[card.Id]);
    }

    [Fact]
    public async Task RemovingATriggerEliminatesItsSequenceAndUndoRestoresIt()
    {
        var origin = Shape("Open");
        var title = Shape("Title");
        var body = Shape("Body");
        var other = Shape("Secondary trigger");
        var slide = Page(origin, title, body, other) with
        {
            Animations = [Effect(title), Effect(body, origin), Effect(title, other)]
        };
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        var invalid = Effect(title, origin) with { TriggerObjectId = Guid.NewGuid() };
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetAnimations(session, slide.Id, [invalid]));
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "delete-trigger",
            [new SetSlides([slide with { Objects = slide.Objects.RemoveAt(0) }])]));
        Assert.Equal<SlideAnimation>([slide.Animations[0], slide.Animations[2]], PowerPointSdk.GetAnimations(session, slide.Id));
        Assert.True(session.Undo());
        Assert.Equal<SlideAnimation>(slide.Animations, PowerPointSdk.GetAnimations(session, slide.Id));
    }

    [Fact]
    public async Task DuplicatingASlideRetargetsItsTriggersAndRecordedClicksToCopiedObjects()
    {
        var button = Shape("More information");
        var panel = Shape("Background");
        var slide = Page(button, panel) with { Animations = [Effect(panel, button)] };
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [slide]));
        var take = new SlideRehearsal(900, []) { ObjectClicks = [new(button.Id, 250)] };
        PowerPointSdk.SetRehearsal(session, [new(slide.Id, take)]);
        var copyId = Guid.NewGuid();
        PowerPointSdk.DuplicateSlide(session, slide.Id, copyId);
        var result = PowerPointSdk.GetDocument(session).Slides;
        var copy = result[1];
        Assert.NotEqual(button.Id, copy.Objects[0].Id);
        Assert.Equal(copy.Objects[0].Id, Assert.Single(copy.Animations).TriggerObjectId);
        Assert.Equal(copy.Objects[1].Id, copy.Animations[0].ObjectId);
        Assert.Equal(new SlideAnimationObjectClick(copy.Objects[0].Id, 250), Assert.Single(copy.Rehearsal!.ObjectClicks));
        Assert.Equal(take.ObjectClicks, result[0].Rehearsal!.ObjectClicks.AsEnumerable());
        var frame = PowerPointSdk.EvaluateAnimationsWithTriggers(session, copyId, 450, copy.Rehearsal.ObjectClicks);
        Assert.Equal(.5, frame.Opacities[copy.Objects[1].Id]);
    }

    [Fact]
    public async Task UnsupportedTriggerEventLeavesTheMainSequenceEditableAndReportsSourceShape()
    {
        var button = Shape("Open");
        var target = Shape("Intro");
        var page = Page(button, target) with { Animations = [Effect(target), Effect(target, button)] };
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [page]));
        using var payload = new MemoryStream();
        await session.SaveCopyAsync(payload, Engine.DocumentFormat.Pptx);
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Update, leaveOpen: true))
        {
            var xml = Read(zip);
            var trigger = xml.Descendants(P + "cond").Where(node => (string?)node.Attribute("evt") == "onClick").First();
            trigger.SetAttributeValue("evt", "onMouseOver");
            zip.GetEntry("ppt/slides/slide1.xml")!.Delete();
            using var output = zip.CreateEntry("ppt/slides/slide1.xml").Open();
            xml.Save(output);
        }
        payload.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(payload, new("unsupported-trigger.pptx"));
        var notice = Assert.Single(reopened.Compatibility, issue => issue.Code == "PPT-ANIMATION");
        Assert.Contains("对象 2", notice.Message);
        var location = reopened.GetCompatibilityReport().Items.Single(item => item.Notice == notice)
            .Locations.Single(item => item.Target.ObjectId == target.Id);
        Assert.True(location.CanLocate);
        Assert.Equal(page.Id, location.Target.ContainerId);
        Assert.Contains("时间线", location.Target.Segment);
        Assert.Equal(page.Animations[0], Assert.Single(PowerPointSdk.GetAnimations(reopened, page.Id)));
    }

    [Fact]
    public void HitTestingPrioritizesTheClosestVisibleAnimationTriggerInAGroup()
    {
        var child = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(20, 20, 50, 35), "Toggle");
        var group = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, new(10, 10, 200, 120))
        {
            Group = new("Trigger group", new(0, 0, 200, 120), [child])
        };
        var slide = Page(group);
        var hit = SlideActionHitTest.Find(slide, 45, 40, 2, isAnimationTrigger: id => id == group.Id);
        Assert.Equal(group.Id, hit?.AnimationTrigger);
        hit = SlideActionHitTest.Find(slide, 45, 40, 2, isAnimationTrigger: _ => true);
        Assert.Equal(child.Id, hit?.AnimationTrigger);
        Assert.Null(SlideActionHitTest.Find(slide, 45, 40, 2, id => id != child.Id, isAnimationTrigger: _ => true));
    }

    private static Slide Page(params SlideObject[] objects) => new(Guid.NewGuid(), "#FFFFFF", [.. objects]);

    private static SlideObject Shape(string text) =>
        new(Guid.NewGuid(), SlideObjectKind.Text, new(32, 42, 186, 54), text);

    private static SlideAnimation Effect(SlideObject target, SlideObject? trigger = null) =>
        new(Guid.NewGuid(), target.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.OnClick, 400)
        {
            TriggerObjectId = trigger?.Id
        };

    private static XElement Read(ZipArchive archive)
    {
        using var data = archive.GetEntry("ppt/slides/slide1.xml")!.Open();
        return XElement.Load(data);
    }
}
