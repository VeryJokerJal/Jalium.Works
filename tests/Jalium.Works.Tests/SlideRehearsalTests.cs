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

public sealed class SlideRehearsalTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string TakeNamespace = "https://works.jalium.app/office/presentation/rehearsal/1";

    [Fact]
    public async Task OnePageRerecordPreservesOtherPageTimesAssetsAndNativeContent()
    {
        var first = Animated();
        var second = DocumentFactory.CreateSlide() with { Notes = "Unrecorded source notes" };
        var third = DocumentFactory.CreateSlide() with { Transition = new(AdvanceAfterMilliseconds: 6050) };
        var image = RasterAsset.Read(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aC1cAAAAASUVORK5CYII="));
        second = second with { Objects = [new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(10, 20, 36, 36), AssetId: image.Id)] };
        var deck = new PresentationDocument(Guid.NewGuid(), [first, second, third])
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(image.Id, image)
        };
        await using var session = PowerPointSdk.FromDocument(deck);
        var initial = new SlideRehearsal(1500, [500]);
        var secondTake = new SlideRehearsal(2700, []);
        PowerPointSdk.SetRehearsal(session, [new(first.Id, initial), new(second.Id, secondTake)]);
        var recorded = PowerPointSdk.GetDocument(session);
        var replacement = new SlideRehearsal(2100, [820]);
        var result = PowerPointSdk.SetRehearsal(session, [new(first.Id, replacement)]);
        Assert.Equal(2, result.Revision);
        var changed = PowerPointSdk.GetDocument(session);
        Assert.Same(recorded.Slides[1], changed.Slides[1]);
        Assert.Same(recorded.Slides[2], changed.Slides[2]);
        Assert.Same(recorded.Assets, changed.Assets);
        Assert.Equal(first.Transition!.Kind, changed.Slides[0].Transition!.Kind);
        Assert.Equal(980u, changed.Slides[0].Transition!.AdvanceAfterMilliseconds);
        Assert.True(session.Undo());
        Assert.Equal(1500u, PowerPointSdk.GetRehearsal(session)[0].Take!.DurationMilliseconds);
        Assert.True(session.Redo());
        Assert.Equal(2100u, PowerPointSdk.GetRehearsal(session)[0].Take!.DurationMilliseconds);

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
                using (var zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true))
                {
                    var settings = Read(zip, "ppt/presProps.xml");
                    Assert.Equal("1", settings.Element(P + "showPr")?.Attribute("useTimings")?.Value);
                    var xml = Read(zip, "ppt/slides/slide1.xml");
                    Assert.All(xml.Descendants(P + "transition"), item => Assert.Equal("980", item.Attribute("advTm")?.Value));
                    Assert.Single(xml.Descendants(P + "ext"), item => (string?)item.Attribute("uri") == TakeNamespace);
                }
                payload.Position = 0;
            }
            await using var reopened = await PowerPointSdk.OpenAsync(payload,
                new("rehearsal" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var verified = PowerPointSdk.GetDocument(reopened);
            Assert.Equal("Unrecorded source notes", verified.Slides[1].Notes);
            Assert.Equal(secondTake.DurationMilliseconds, verified.Slides[1].Rehearsal?.DurationMilliseconds);
            Assert.Equal(6050u, verified.Slides[2].Transition!.AdvanceAfterMilliseconds);
            Assert.Null(verified.Slides[2].Rehearsal);
            Assert.Equal(replacement.AnimationClicks, verified.Slides[0].Rehearsal!.AnimationClicks.AsEnumerable());
            Assert.Equal(replacement.DurationMilliseconds, verified.Slides[0].Rehearsal!.DurationMilliseconds);
            Assert.True(image.Bytes.AsSpan().SequenceEqual(verified.Assets[image.Id].Bytes.AsSpan()));
        }
    }

    [Fact]
    public void CaptureRequiresCompletedAnimationAndReplayUsesExactCueBeforeNativeAdvance()
    {
        var first = Animated();
        var second = DocumentFactory.CreateSlide() with { Transition = new(SlideTransitionKind.Fade, 300, AdvanceAfterMilliseconds: 100) };
        var recording = new SlideShowTimeline([first, second], 0, rehearsing: true);
        Assert.Null(recording.AdvanceAt);
        Assert.Throws<InvalidDataException>(() => recording.CaptureRehearsal(100));
        Assert.True(recording.TryAnimationStep(460));
        Assert.Throws<InvalidDataException>(() => recording.CaptureRehearsal(710));
        var take = recording.CaptureRehearsal(1600);
        Assert.Equal(1600u, take.DurationMilliseconds);
        Assert.Equal([460u], take.AnimationClicks.AsEnumerable());
        Assert.Equal(840u, take.AdvanceDelay(first.Animations));
        Assert.True(recording.Visit(1, 1600));
        Assert.Null(recording.AdvanceAt);
        Assert.Equal(500u, recording.CaptureRehearsal(2400).DurationMilliseconds);

        first = first with { Rehearsal = take, Transition = first.Transition! with { AdvanceAfterMilliseconds = take.AdvanceDelay(first.Animations) } };
        var playback = new SlideShowTimeline([first, second], 0);
        var objectId = first.Objects.Single().Id;
        Assert.Equal(460L, playback.NextFrameAt(playback.Frame(0)));
        Assert.False(playback.Advance(459));
        Assert.Equal(0, playback.Frame(459).Opacities[objectId]);
        Assert.False(playback.Advance(635));
        Assert.InRange(playback.Frame(635).Opacities[objectId], .4, .6);
        Assert.Equal(1600L, playback.AdvanceAt);
        Assert.False(playback.Advance(1599));
        Assert.True(playback.Advance(1600));
        Assert.Equal(1, playback.Navigation.Current);
    }

    [Fact]
    public async Task ExternalAdvanceEditRetainsNativeValueAndInvalidatesOnlyItsRehearsal()
    {
        var first = Animated();
        var second = DocumentFactory.CreateSlide();
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first, second]));
        PowerPointSdk.SetRehearsal(session, [new(first.Id, new(1300, [490])), new(second.Id, new(600, []))]);
        using var payload = new MemoryStream();
        await session.SaveCopyAsync(payload, Engine.DocumentFormat.Pptx);
        payload.Position = 0;
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Update, leaveOpen: true))
        {
            const string path = "ppt/slides/slide1.xml";
            var slide = Read(zip, path);
            foreach (var transition in slide.Descendants(P + "transition")) transition.SetAttributeValue("advTm", 920);
            zip.GetEntry(path)!.Delete();
            using var update = zip.CreateEntry(path).Open();
            slide.Save(update);
        }
        payload.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(payload, new("external-edit.pptx"));
        Assert.Contains(reopened.Compatibility, notice => notice.Code == "PPT-REHEARSAL");
        var changed = PowerPointSdk.GetDocument(reopened);
        Assert.Equal(920u, changed.Slides[0].Transition!.AdvanceAfterMilliseconds);
        Assert.Null(changed.Slides[0].Rehearsal);
        Assert.Equal(600u, changed.Slides[1].Rehearsal?.DurationMilliseconds);
    }

    [Fact]
    public async Task DuplicateKeepsRecordedPositionsAndRemapsItsAnimationTargets()
    {
        var unrecorded = Animated();
        var take = new SlideRehearsal(1900, [700]);
        var first = unrecorded with
        {
            Hidden = true, Rehearsal = take, ReadingOrder = [unrecorded.Objects.Single().Id],
            Transition = unrecorded.Transition! with { AdvanceAfterMilliseconds = take.AdvanceDelay(unrecorded.Animations) }
        };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first]));
        PowerPointSdk.DuplicateSlide(session, first.Id, Guid.NewGuid());
        var copy = PowerPointSdk.GetDocument(session).Slides[1];
        Assert.True(copy.Hidden);
        Assert.NotEqual(first.Id, copy.Id);
        Assert.NotEqual(first.Objects[0].Id, copy.Objects[0].Id);
        Assert.NotEqual(first.Animations[0].Id, copy.Animations[0].Id);
        Assert.Equal(copy.Objects[0].Id, copy.Animations[0].ObjectId);
        Assert.Equal(copy.Objects[0].Id, copy.ReadingOrder.Single());
        Assert.Equal(take, copy.Rehearsal);
        PowerPointSdk.SetRehearsal(session, [new(copy.Id, new(1200, [700]))]);
        Assert.Equal(1900u, PowerPointSdk.GetRehearsal(session)[0].Take?.DurationMilliseconds);
        Assert.Equal(1200u, PowerPointSdk.GetRehearsal(session)[1].Take?.DurationMilliseconds);
    }

    [Fact]
    public async Task ConflictingOrIncompleteRecordingLeavesRevisionAndOtherSlidesUnchanged()
    {
        var first = Animated();
        var second = DocumentFactory.CreateSlide();
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [first, second]));
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetRehearsal(session,
            [new(second.Id, new(550, [])), new(first.Id, new(550, []))]));
        Assert.Equal(0, session.GetSnapshot().Revision);
        PowerPointSdk.SetRehearsal(session, [new(first.Id, new(1500, [500])), new(second.Id, new(900, []))]);
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetRehearsal(session, [new(second.Id, new(1200, []))], 0));
        Assert.Equal(1, session.GetSnapshot().Revision);

        PowerPointSdk.SetAnimations(session, first.Id, []);
        var after = PowerPointSdk.GetDocument(session);
        Assert.Null(after.Slides[0].Rehearsal);
        Assert.Equal(700u, after.Slides[0].Transition!.AdvanceAfterMilliseconds);
        Assert.Equal(900u, after.Slides[1].Rehearsal?.DurationMilliseconds);
    }

    private static Slide Animated()
    {
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(100, 100, 150, 100), Fill: "#285840");
        return DocumentFactory.CreateSlide() with
        {
            Objects = [item],
            Transition = new(SlideTransitionKind.Fade, 360, AdvanceOnClick: true, AdvanceAfterMilliseconds: 1000),
            Animations = [new SlideAnimation(Guid.NewGuid(), item.Id, SlideAnimationKind.FadeIn, SlideAnimationTrigger.OnClick,
                DurationMilliseconds: 250, DelayMilliseconds: 50)]
        };
    }

    private static XElement Read(ZipArchive zip, string path)
    {
        using var read = zip.GetEntry(path)!.Open();
        return XElement.Load(read);
    }
}
