using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideTransitionTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace P14 = "http://schemas.microsoft.com/office/powerpoint/2010/main";
    private static readonly XNamespace MC = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    [Fact]
    public async Task SupportedTransitionsRoundTripThroughNativePowerPointAndJwork()
    {
        SlideTransition?[] settings = [
            new(AdvanceOnClick: false, AdvanceAfterMilliseconds: 0),
            new(SlideTransitionKind.Fade, 1234, AdvanceOnClick: false, AdvanceAfterMilliseconds: 4200),
            new(SlideTransitionKind.FadeThroughBlack, 650),
            new(SlideTransitionKind.Push, 950, SlideTransitionDirection.Right),
            new(SlideTransitionKind.Wipe, 400, SlideTransitionDirection.Up, AdvanceAfterMilliseconds: SlideTransition.MaximumAdvanceMilliseconds),
            null
        ];
        var document = new PresentationDocument(Guid.NewGuid(), settings.Select(value => Slide(value)).ToImmutableArray());
        var session = DocumentSession.FromDocument(document);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string native = Path.Combine(folder.FullName, "transitions.pptx");
            string work = Path.Combine(folder.FullName, "transitions.jwork");
            await DocumentStore.SaveAsync(session, native);
            await DocumentStore.SaveAsync(session, work);
            using (var pptx = Pptx.Open(native, false))
            {
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2007).Validate(pptx));
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2010).Validate(pptx));
            }
            using (var zip = ZipFile.OpenRead(native))
            {
                var fade = Effect(Read(zip, 2));
                Assert.Equal("0", (string?)fade.Attribute("advClick"));
                Assert.Equal("4200", (string?)fade.Attribute("advTm"));
                Assert.Equal("1234", (string?)fade.Attribute(P14 + "dur"));
                Assert.NotNull(fade.Element(P + "fade"));
                Assert.Equal("1", (string?)Effect(Read(zip, 3)).Element(P + "fade")!.Attribute("thruBlk"));
                Assert.Equal("r", (string?)Effect(Read(zip, 4)).Element(P + "push")!.Attribute("dir"));
                Assert.Equal("u", (string?)Effect(Read(zip, 5)).Element(P + "wipe")!.Attribute("dir"));
                Assert.Empty(Read(zip, 6).Descendants(P + "transition"));
            }
            foreach (string path in new[] { native, work })
            {
                var loaded = await DocumentStore.OpenAsync(path);
                Assert.Empty(loaded.Notices);
                Assert.Equal(settings, Assert.IsType<PresentationDocument>(loaded.Snapshot.Document).Slides.Select(slide => slide.Transition));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnsupportedAlternateEffectKeepsItsTimingAndUsesItsNativeFallback()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(folder.FullName, "fallback.pptx");
            string copy = Path.Combine(folder.FullName, "original-copy.pptx");
            string work = Path.Combine(folder.FullName, "fallback.jwork");
            var authored = Slide(new(SlideTransitionKind.Fade, 750));
            await DocumentStore.SaveAsync(DocumentSession.FromDocument(new PresentationDocument(Guid.NewGuid(), [authored])), path);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                var xml = Read(zip, 1);
                xml.Element(MC + "AlternateContent")!.ReplaceWith(new XElement(MC + "AlternateContent",
                    new XAttribute(XNamespace.Xmlns + "p14", P14),
                    new XElement(MC + "Choice", new XAttribute("Requires", "p14"),
                        new XElement(P + "transition", new XAttribute("advClick", 0), new XAttribute("advTm", 333),
                            new XAttribute(P14 + "dur", "1.5s"), new XElement(P14 + "ripple"))),
                    new XElement(MC + "Fallback",
                        new XElement(P + "transition", new XAttribute("spd", "med"), new XElement(P + "fade")))));
                zip.GetEntry(Part(1))!.Delete();
                await using var output = zip.CreateEntry(Part(1)).Open();
                xml.Save(output);
            }
            var loaded = await DocumentStore.OpenAsync(path);
            Assert.Contains(loaded.Notices, notice => notice.Code == "PPT-TRANSITION");
            var expected = new SlideTransition(SlideTransitionKind.Fade, 1500, AdvanceOnClick: false, AdvanceAfterMilliseconds: 333);
            Assert.Equal(expected, Assert.IsType<PresentationDocument>(loaded.Snapshot.Document).Slides.Single().Transition);
            await DocumentStore.SaveAsync(loaded, copy);
            Assert.Equal(await File.ReadAllBytesAsync(path), await File.ReadAllBytesAsync(copy));
            await DocumentStore.SaveAsync(loaded, work, new(AllowLoss: true));
            var reopened = await DocumentStore.OpenAsync(work);
            Assert.Equal(expected, Assert.IsType<PresentationDocument>(reopened.Snapshot.Document).Slides.Single().Transition);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void SparseAndFrequentUpdatesShareDeadlinesAndSkipHiddenSlides()
    {
        var first = Slide(new(SlideTransitionKind.Fade, 300, AdvanceOnClick: false, AdvanceAfterMilliseconds: 100));
        var hidden = Slide(new(AdvanceAfterMilliseconds: 0)) with { Hidden = true };
        var other = Slide(new(SlideTransitionKind.Wipe, 200, SlideTransitionDirection.Up, AdvanceAfterMilliseconds: 50));
        var last = Slide(new(SlideTransitionKind.Push, 100, AdvanceAfterMilliseconds: 0));
        var dense = new SlideShowTimeline([first, hidden, other, last], 0);
        var sparse = new SlideShowTimeline([first, hidden, other, last], 0);

        Assert.False(dense.IsAnimating(0));
        Assert.Equal(100, dense.AdvanceAt);
        Assert.False(dense.Click(10));
        Assert.False(dense.Advance(99));
        Assert.True(dense.Advance(100));
        Assert.Equal(2, dense.Navigation.Current);
        Assert.Equal(0, dense.Outgoing);
        Assert.Equal(.5, dense.Progress(200));
        Assert.False(dense.Click(200));
        Assert.Equal(350, dense.AdvanceAt);
        Assert.False(dense.Advance(349));
        Assert.True(dense.Advance(350));
        Assert.True(sparse.Advance(371));
        Assert.Equal(dense.Navigation.Current, sparse.Navigation.Current);
        Assert.Equal(dense.Outgoing, sparse.Outgoing);
        Assert.Equal(dense.Progress(371), sparse.Progress(371));
        Assert.Equal(.21, sparse.Progress(371));
        Assert.Null(sparse.AdvanceAt);
        Assert.False(sparse.Advance(1000));
        Assert.False(sparse.IsAnimating(450));
    }

    [Fact]
    public void ManualNavigationAndExplicitActionsRestartDeadlines()
    {
        var first = Slide(new(AdvanceOnClick: false));
        var hidden = Slide(new(SlideTransitionKind.Fade, 500, AdvanceOnClick: false, AdvanceAfterMilliseconds: 100)) with { Hidden = true };
        var last = Slide();
        var timeline = new SlideShowTimeline([first, hidden, last], 0);

        Assert.False(timeline.Click(10));
        Assert.True(timeline.Follow(new(SlideActionKind.Slide, hidden.Id), 20));
        Assert.Equal(620, timeline.AdvanceAt);
        Assert.True(timeline.Back(40));
        Assert.Null(timeline.AdvanceAt);
        Assert.True(timeline.Visit(timeline.Navigation.Next, 60));
        Assert.Equal(2, timeline.Navigation.Current);
        Assert.Null(timeline.AdvanceAt);
    }

    [Fact]
    public void ImmediateAutomaticSlidesTerminateAtTheLastVisibleSlide()
    {
        var timed = Slide(new(AdvanceAfterMilliseconds: 0));
        var hidden = Slide(new(AdvanceAfterMilliseconds: 0)) with { Hidden = true };
        var last = Slide(new(AdvanceAfterMilliseconds: 0));
        var timeline = new SlideShowTimeline([Slide(), timed, hidden, last], 0);
        Assert.True(timeline.Click(240));
        Assert.Equal(240, timeline.AdvanceAt);
        Assert.True(timeline.Advance(240));
        Assert.Equal(3, timeline.Navigation.Current);
        Assert.Null(timeline.AdvanceAt);
        Assert.False(timeline.Advance(240));
        Assert.True(timeline.Back(320));
        Assert.Equal(1, timeline.Navigation.Current);
    }

    private static Slide Slide(SlideTransition? transition = null) => DocumentFactory.CreateSlide() with { Transition = transition };
    private static XElement Effect(XElement slide) => slide.Descendants(P + "transition").First();
    private static string Part(int number) => $"ppt/slides/slide{number}.xml";
    private static XElement Read(ZipArchive zip, int number)
    {
        using var input = zip.GetEntry(Part(number))!.Open();
        return XElement.Load(input);
    }
}
