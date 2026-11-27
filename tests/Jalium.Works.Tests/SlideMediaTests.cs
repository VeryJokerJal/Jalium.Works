using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideMediaTests
{
    private static readonly XNamespace PowerPoint = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace OfficeMedia = "http://schemas.microsoft.com/office/powerpoint/2010/main";

    [Theory]
    [InlineData(Engine.DocumentFormat.Pptx)]
    [InlineData(Engine.DocumentFormat.Works)]
    public async Task EditableEmbeddedAndLinkedMediaRoundTripWithCoverAndSettings(Engine.DocumentFormat format)
    {
        await using var session = PowerPointSdk.Create();
        Guid slide = PowerPointSdk.GetDocument(session).Slides[0].Id;
        var sound = Wave();
        var cover = Poster();
        var audio = new SlideMedia(SlideMediaKind.Audio, "Wave", sound.Id, TrimStartMilliseconds: 50.5,
            TrimEndMilliseconds: 75, Volume: .42, Loop: true);
        var linked = new SlideMedia(SlideMediaKind.Video, "Linked video", LinkedSource: "https://example.invalid/source.mp4", ShowCaptions: true);
        var embeddedItem = Item(audio, cover);
        var linkedItem = Item(linked);
        var duplicate = Item(audio with { Name = "Repeated wave" });
        PowerPointSdk.SetMediaObject(session, slide, embeddedItem, sound, cover);
        PowerPointSdk.SetMediaObject(session, slide, linkedItem);
        PowerPointSdk.SetMediaObject(session, slide, duplicate);
        PowerPointSdk.SetAnimations(session, slide, [new SlideAnimation(Guid.NewGuid(), linkedItem.Id, SlideAnimationKind.FadeIn,
            SlideAnimationTrigger.OnClick, 400)]);

        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, format);
        copy.Position = 0;
        if (format == Engine.DocumentFormat.Pptx)
        {
            using (var native = Pptx.Open(copy, false))
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(issue => issue.Description));
            copy.Position = 0;
            using var zip = new ZipArchive(copy, ZipArchiveMode.Read, leaveOpen: true);
            Assert.Single(zip.Entries, entry => entry.FullName.EndsWith(".wav", StringComparison.Ordinal));
            using var slideXml = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
            var document = XDocument.Load(slideXml);
            Assert.Equal(3, document.Descendants(OfficeMedia + "media").Count());
            Assert.Equal("50.5", (string?)document.Descendants(OfficeMedia + "trim").First().Attribute("st"));
            Assert.Equal("42000", (string?)document.Descendants(PowerPoint + "cMediaNode").First().Attribute("vol"));
        }

        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions("media" + DocumentStore.Extension(format)));
        Assert.Empty(reopened.Compatibility);
        Assert.Equal(new[] { embeddedItem, linkedItem, duplicate }, PowerPointSdk.GetMedia(reopened, slide));
        var deck = PowerPointSdk.GetDocument(reopened);
        Assert.Equal(sound.Bytes.ToArray(), Assert.Single(deck.MediaAssets).Value.Bytes.ToArray());
        Assert.Equal(cover.Bytes.ToArray(), Assert.Single(deck.Assets).Value.Bytes.ToArray());
        Assert.Single(deck.Slides[0].Animations);
    }

    [Fact]
    public async Task MissingNativePartRetainsEditablePosterAndCanBeRestored()
    {
        await using var session = PowerPointSdk.Create();
        Guid slide = PowerPointSdk.GetDocument(session).Slides[0].Id;
        var sound = Wave();
        var cover = Poster();
        var item = Item(new(SlideMediaKind.Audio, "Broken media", sound.Id, Volume: .25), cover);
        PowerPointSdk.SetMediaObject(session, slide, item, sound, cover);
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, Engine.DocumentFormat.Pptx);
        copy.Position = 0;
        using (var zip = new ZipArchive(copy, ZipArchiveMode.Update, leaveOpen: true))
            Assert.Single(zip.Entries, entry => entry.FullName.EndsWith(".wav", StringComparison.Ordinal)).Delete();
        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new WorksOpenOptions("broken.pptx"));
        Assert.Contains(reopened.Compatibility, item => item.Code == "PPT-MEDIA-SOURCE");
        var missing = Assert.Single(PowerPointSdk.GetMedia(reopened, slide));
        Assert.Null(missing.Media!.EmbeddedAssetId);
        Assert.Equal(.25, missing.Media.Volume);
        Assert.Equal(cover.Id, missing.AssetId);
        PowerPointSdk.SetMediaObject(reopened, slide, item, sound);
        Assert.Single(PowerPointSdk.GetDocument(reopened).MediaAssets);
        Assert.True(reopened.Undo());
        Assert.Empty(PowerPointSdk.GetDocument(reopened).MediaAssets);
        Assert.True(reopened.Redo());
        Assert.Single(PowerPointSdk.GetDocument(reopened).MediaAssets);
    }

    [Fact]
    public async Task ProtocolAndAssetValidationAreAtomicAndLastReferenceDropsAssets()
    {
        await using var session = PowerPointSdk.Create();
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        var sound = Wave();
        Assert.Throws<NotSupportedException>(() => SlideMediaAsset.Read(sound.Bytes.AsSpan(), "fake.mp4"));
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetMediaObject(session, slide.Id,
            Item(new(SlideMediaKind.Audio, "Missing", Guid.NewGuid()))));
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetMediaObject(session, slide.Id,
            Item(new(SlideMediaKind.Audio, "Invalid protocol", LinkedSource: "data:audio/wav;base64,aA=="))));
        Assert.Equal(0, session.GetSnapshot().Revision);
        PowerPointSdk.SetMediaObject(session, slide.Id, Item(new(SlideMediaKind.Audio, "Tone", sound.Id)), sound);
        var state = session.GetSnapshot();
        session.ApplyCommands(new(session.DocumentId, state.Revision, Guid.NewGuid(), "media.test", [new SetSlides([slide])]));
        Assert.Empty(PowerPointSdk.GetDocument(session).MediaAssets);
        Assert.True(session.Undo());
        Assert.Single(PowerPointSdk.GetDocument(session).MediaAssets);
    }

    [Fact]
    public void ReducedMotionDisplaysEndFrameAtCueAndPreservesRecordedDelay()
    {
        var item = Item(new(SlideMediaKind.Audio, "Tone"));
        var slide = DocumentFactory.CreateSlide() with { Objects = [item],
            Animations = [new SlideAnimation(Guid.NewGuid(), item.Id, SlideAnimationKind.FadeIn,
                SlideAnimationTrigger.WithPrevious, 1000, DelayMilliseconds: 200)] };
        var timeline = new SlideShowTimeline([slide], 0);
        Assert.Equal(0, timeline.Frame(199, reduceMotion: true).Opacities[item.Id]);
        Assert.Equal(.1, timeline.Frame(300).Opacities[item.Id], precision: 4);
        var reduced = timeline.Frame(300, reduceMotion: true);
        Assert.Equal(1, reduced.Opacities[item.Id]);
        Assert.Equal(1200, reduced.CompletionTime);
        Assert.False(reduced.IsInterpolating);
    }

    private static SlideObject Item(SlideMedia media, RasterAsset? cover = null) =>
        new(Guid.NewGuid(), SlideObjectKind.Media, new(50, 90, 260, 140), AssetId: cover?.Id, AlternateText: media.Name) { Media = media };

    private static RasterAsset Poster() => RasterAsset.Read(Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5ioAAAAASUVORK5CYII="));

    private static SlideMediaAsset Wave() => SlideMediaAsset.Read(Convert.FromHexString(
        "524946462800000057415645666D74201000000001000100401F0000803E000002001000646174610400000000000100"), "tone.wav");
}
