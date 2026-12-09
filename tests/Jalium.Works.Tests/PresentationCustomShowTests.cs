using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using NativeDeck = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationCustomShowTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Odp = "urn:oasis:names:tc:opendocument:xmlns:presentation:1.0";

    [Fact]
    public async Task NativeShowsRetainOrderRepeatedSlidesAndTheDefaultInThreeFormats()
    {
        var first = Page("Welcome");
        var hidden = Page("Internal", hidden: true);
        var last = Page("Results");
        var deck = new PresentationDocument(Guid.NewGuid(), [first, hidden, last]);
        var show = Route("Briefing", last, hidden, last, first);
        await using var session = PowerPointSdk.FromDocument(deck);
        PowerPointSdk.SetCustomShows(session, [show], show.Id);
        Guid[] visible = [last.Id, last.Id, first.Id];
        Assert.Equal(visible, PowerPointSdk.GetSlideShowOrder(session));

        foreach (var format in new[] { WorksFormat.Pptx, WorksFormat.Odp, WorksFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == WorksFormat.Pptx)
            {
                using var native = NativeDeck.Open(new MemoryStream(stream.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(native));
                var nativeShow = Assert.Single(Part(stream, "ppt/presentation.xml").Descendants(P + "custShow"));
                Assert.Equal(new[] { "rIdSlide3", "rIdSlide2", "rIdSlide3", "rIdSlide1" },
                    nativeShow.Descendants(P + "sld").Select(element => (string?)element.Attribute(R + "id")));
                Assert.Equal((string?)nativeShow.Attribute("id"),
                    (string?)Assert.Single(Part(stream, "ppt/presProps.xml").Descendants(P + "custShow")).Attribute("id"));
            }
            if (format == WorksFormat.Odp)
            {
                var settings = Assert.Single(Part(stream, "content.xml").Descendants(Odp + "settings"));
                Assert.Equal("Briefing", (string?)settings.Attribute(Odp + "show"));
                Assert.Equal("Slide 3,Slide 2,Slide 3,Slide 1",
                    (string?)Assert.Single(settings.Elements(Odp + "show")).Attribute(Odp + "pages"));
            }
            stream.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(stream, new WorksOpenOptions("briefing" + DocumentStore.Extension(format)));
            var read = PowerPointSdk.GetDocument(reopened);
            var actual = Assert.Single(read.CustomShows);
            Assert.Equal(show.Name, actual.Name);
            Assert.Equal(show.SlideIds.ToArray(), actual.SlideIds.ToArray());
            Assert.Equal(actual.Id, read.DefaultCustomShowId);
            if (format != WorksFormat.Odp) Assert.Equal(show.Id, actual.Id);
            Assert.Equal(visible, PowerPointSdk.GetSlideShowOrder(reopened));
        }
    }

    [Fact]
    public async Task RenamingNativeShowsKeepsLinksAndUnrelatedShowProperties()
    {
        var appendix = Page("Appendix");
        var show = Route("Extra", appendix);
        var click = Link(show, returns: true);
        var first = Page("Main") with { Objects = [Button(click)] };
        var deck = new PresentationDocument(Guid.NewGuid(), [first, appendix]) { CustomShows = [show], DefaultCustomShowId = show.Id };
        await using var source = PowerPointSdk.FromDocument(deck);
        using var data = new MemoryStream();
        await source.SaveCopyAsync(data, WorksFormat.Pptx);
        using (var zip = new ZipArchive(data, ZipArchiveMode.Update, leaveOpen: true))
        using (var properties = zip.GetEntry("ppt/presProps.xml")!.Open())
        {
            var xml = XElement.Load(properties);
            xml.Element(P + "showPr")!.SetAttributeValue("loop", "1");
            properties.Position = 0;
            properties.SetLength(0);
            xml.Save(properties);
        }
        data.Position = 0;
        await using var imported = await PowerPointSdk.OpenAsync(data, new WorksOpenOptions("show-original.pptx"));
        Assert.Equal(click, PowerPointSdk.GetDocument(imported).Slides[0].Objects[0].ClickAction);
        var renamed = show with { Name = "Questions", SlideIds = [appendix.Id, first.Id, appendix.Id] };
        var additional = Route("Main", first);
        PowerPointSdk.SetCustomShows(imported, [renamed, additional], additional.Id);
        using var result = new MemoryStream();
        Assert.False(imported.PreviewSave(WorksFormat.Pptx).RequiresConfirmation);
        await imported.SaveCopyAsync(result, WorksFormat.Pptx);
        using (var native = NativeDeck.Open(new MemoryStream(result.ToArray()), false))
            Assert.Empty(new OpenXmlValidator().Validate(native));
        Assert.Equal("1", (string?)Part(result, "ppt/presProps.xml").Element(P + "showPr")?.Attribute("loop"));
        Assert.Equal(Part(data, "ppt/slides/slide1.xml").ToString(), Part(result, "ppt/slides/slide1.xml").ToString());
        Assert.Equal("ppaction://customshow?id=0&return=true",
            (string?)Assert.Single(Part(result, "ppt/slides/slide1.xml").Descendants(A + "hlinkClick")).Attribute("action"));
        result.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(result, new WorksOpenOptions("show-patched.pptx"));
        var checkedDeck = PowerPointSdk.GetDocument(reopened);
        Assert.Equal(renamed.Name, checkedDeck.CustomShows[0].Name);
        Assert.Equal(renamed.Id, checkedDeck.CustomShows[0].Id);
        Assert.Equal(renamed.SlideIds.ToArray(), checkedDeck.CustomShows[0].SlideIds.ToArray());
        Assert.Equal(additional.Id, checkedDeck.DefaultCustomShowId);
        Assert.Equal(click, checkedDeck.Slides[0].Objects[0].ClickAction);

        PowerPointSdk.SetCustomShows(reopened, [additional], additional.Id);
        using var removed = new MemoryStream();
        Assert.False(reopened.PreviewSave(WorksFormat.Pptx).RequiresConfirmation);
        await reopened.SaveCopyAsync(removed, WorksFormat.Pptx);
        Assert.Equal("1", (string?)Part(removed, "ppt/presProps.xml").Element(P + "showPr")?.Attribute("loop"));
        Assert.Empty(Part(removed, "ppt/slides/slide1.xml").Descendants(A + "hlinkClick"));
        Assert.Null(PowerPointSdk.GetDocument(reopened).Slides[0].Objects[0].ClickAction);
    }

    [Fact]
    public async Task AddingADefaultShowToAnExistingFileCreatesTheNativeSettingsPart()
    {
        var slides = new[] { Page("One"), Page("Two") };
        using var original = new MemoryStream();
        await using (var source = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [.. slides])))
            await source.SaveCopyAsync(original, WorksFormat.Pptx);
        original.Position = 0;
        await using var imported = await PowerPointSdk.OpenAsync(original, new WorksOpenOptions("no-settings.pptx"));
        var show = Route("Reversed", slides[1], slides[0]);
        PowerPointSdk.SetCustomShows(imported, [show], show.Id);
        using var data = new MemoryStream();
        await imported.SaveCopyAsync(data, WorksFormat.Pptx);
        using (var native = NativeDeck.Open(new MemoryStream(data.ToArray()), false))
            Assert.Empty(new OpenXmlValidator().Validate(native));
        Assert.NotNull(Part(data, "ppt/presProps.xml").Descendants(P + "custShow").SingleOrDefault());
        data.Position = 0;
        await using var read = await PowerPointSdk.OpenAsync(data, new WorksOpenOptions("new-settings.pptx"));
        Assert.Equal(show.Id, PowerPointSdk.GetDocument(read).DefaultCustomShowId);
        Assert.Equal(show.SlideIds.ToArray(), PowerPointSdk.GetSlideShowOrder(read).ToArray());
    }

    [Fact]
    public void PlaybackTracksRepeatedOccurrencesAndRestoresTheCallingRoute()
    {
        var home = Page("Home");
        var outOfOrder = Page("Unlisted");
        var hidden = Page("Private", hidden: true);
        var appendix = Page("Appendix");
        var main = Route("Main", home, hidden, home, outOfOrder);
        var extra = Route("Extra", appendix);
        var plan = new SlideShowTimeline([home, outOfOrder, hidden, appendix], 0, shows: [main, extra], initialShow: main.Id);
        Assert.Equal(0, plan.Navigation.Current);
        Assert.Equal(0, plan.Navigation.VisibleSlot);
        Assert.True(plan.Next(100));
        Assert.Equal(0, plan.Navigation.Current);
        Assert.Equal(1, plan.Navigation.VisibleSlot);

        Assert.True(plan.Follow(Link(extra, returns: true), 200));
        Assert.Equal("Extra", plan.Navigation.CustomShowName);
        Assert.Equal(3, plan.Navigation.Current);
        Assert.True(plan.Next(300));
        Assert.Equal("Main", plan.Navigation.CustomShowName);
        Assert.Equal(1, plan.Navigation.VisibleSlot);

        Assert.True(plan.Follow(new(SlideActionKind.Slide, hidden.Id), 400));
        Assert.Equal(2, plan.Navigation.Current);
        Assert.True(plan.Follow(new(SlideActionKind.LastViewed), 500));
        Assert.Equal(1, plan.Navigation.VisibleSlot);
        Assert.True(plan.Next(600));
        Assert.Equal(1, plan.Navigation.Current);
        Assert.Equal(-1, plan.Navigation.Next);

        Assert.True(plan.Follow(Link(extra, returns: false), 700));
        Assert.False(plan.Next(800));
        Assert.True(plan.Back(900));
        Assert.Equal("Main", plan.Navigation.CustomShowName);
    }

    [Fact]
    public void DeletedSlidesPruneAllOccurrencesAndUndoRestoresTheShowAndLinks()
    {
        var second = Page("Second");
        var show = Route("Only second", second, second);
        var first = Page("First") with { Objects = [Button(Link(show, returns: true))] };
        var doc = new PresentationDocument(Guid.NewGuid(), [first, second]) { CustomShows = [show], DefaultCustomShowId = show.Id };
        var session = DocumentSession.FromDocument(doc);
        session.Execute(new SetSlides([second, first]), "test");
        Assert.Equal(show, Assert.Single(((PresentationDocument)session.Snapshot.Document).CustomShows));
        session.Execute(new SetSlides([first]), "test");
        var after = (PresentationDocument)session.Snapshot.Document;
        Assert.Empty(after.CustomShows);
        Assert.Null(after.DefaultCustomShowId);
        Assert.Null(after.Slides[0].Objects[0].ClickAction);
        Assert.True(session.Undo());
        var restored = (PresentationDocument)session.Snapshot.Document;
        Assert.Equal(show, Assert.Single(restored.CustomShows));
        Assert.Equal(show.Id, restored.DefaultCustomShowId);
        Assert.Equal(Link(show, true), restored.Slides.Single(slide => slide.Id == first.Id).Objects[0].ClickAction);
        Assert.Throws<InvalidDataException>(() => session.Execute(new SetPresentationCustomShows([show, show with { Id = Guid.NewGuid() }]), "test"));
    }

    private static Slide Page(string title, bool hidden = false) => new(Guid.NewGuid(), "#FFFFFF", [], Notes: title, Hidden: hidden);

    private static PresentationCustomShow Route(string name, params Slide[] slides) =>
        new(Guid.NewGuid(), name, [.. slides.Select(slide => slide.Id)]);

    private static SlideObject Button(SlideAction click) =>
        new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(40, 40, 150, 70), Text: "Appendix") { ClickAction = click };

    private static SlideAction Link(PresentationCustomShow show, bool returns) =>
        new(SlideActionKind.CustomShow) { TargetCustomShowId = show.Id, ReturnToCaller = returns };

    private static XElement Part(MemoryStream data, string name)
    {
        using var copy = new MemoryStream(data.ToArray());
        using var archive = new ZipArchive(copy, ZipArchiveMode.Read);
        using var file = archive.GetEntry(name)!.Open();
        return XElement.Load(file);
    }
}
