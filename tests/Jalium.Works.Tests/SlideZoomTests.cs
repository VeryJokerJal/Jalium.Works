using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using NativeDeck = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlideZoomTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace MC = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private const string ZoomPrefix = "http://schemas.microsoft.com/office/powerpoint/2016/";

    [Fact]
    public async Task SlideSectionAndSummaryZoomsRoundTripThroughNativePptxAndJwork()
    {
        var (deck, chapter) = Deck();
        var (home, hidden, first) = (deck.Slides[0], deck.Slides[1], deck.Slides[2]);
        await using var session = PowerPointSdk.FromDocument(deck);
        SlideZoom direct = new(SlideZoomTargetKind.Slide, hidden.Id, false, 420, false);
        SlideZoom section = new(SlideZoomTargetKind.Section, chapter.Id);
        await PowerPointSdk.InsertZoomAsync(session, home.Id, direct);
        await PowerPointSdk.InsertZoomAsync(session, home.Id, section);
        await PowerPointSdk.InsertSummaryZoomAsync(session, home.Id, [chapter.Id, deck.Sections[0].Id]);
        var authored = PowerPointSdk.GetDocument(session);
        Assert.All(authored.Assets.Values, cover => Assert.Equal(RasterFormat.Png, cover.Format));

        foreach (var format in new[] { WorksFormat.Pptx, WorksFormat.Works, WorksFormat.Odp })
        {
            using var data = new MemoryStream();
            await session.SaveCopyAsync(data, format, allowLoss: format == WorksFormat.Odp);
            if (format == WorksFormat.Pptx)
            {
                using var office = NativeDeck.Open(new MemoryStream(data.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(office));
                var zooms = Part(data, "ppt/slides/slide1.xml").Descendants(MC + "Choice")
                    .Select(choice => Assert.Single(Assert.Single(choice.Elements(P + "graphicFrame")).Descendants(A + "graphicData").Single().Elements()))
                    .ToArray();
                Assert.Equal(new[] { "sldZm", "sectionZm", "summaryZm" }, zooms.Select(zoom => zoom.Name.LocalName));
                var directZoom = Assert.Single(zooms[0].Elements());
                Assert.Equal(ZoomPrefix + "slidezoom", directZoom.Name.NamespaceName);
                Assert.Equal("257", (string?)directZoom.Attribute("sldId"));
                var properties = Assert.Single(directZoom.Elements());
                Assert.Equal("0", (string?)properties.Attribute("returnToParent"));
                Assert.Equal("420", (string?)properties.Attribute("transitionDur"));
                Assert.Equal("0", (string?)properties.Attribute("showBg"));
                Assert.Equal(2, zooms[2].Elements(XName.Get("summaryZmObj", ZoomPrefix + "summaryzoom")).Count());
                Assert.Equal(4, Part(data, "ppt/slides/slide1.xml").Descendants(MC + "Fallback")
                    .SelectMany(fallback => fallback.Descendants(A + "hlinkClick")).Count());
            }
            if (format == WorksFormat.Odp)
                Assert.Contains(session.PreviewSave(format).Notices, notice => notice.Code == "EXPORT-ODP-ZOOM");

            data.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(data, new WorksOpenOptions("zoom" + DocumentStore.Extension(format)));
            var read = PowerPointSdk.GetDocument(reopened);
            var objects = read.Slides[0].Objects;
            Assert.Equal(3, objects.Length);
            Assert.Equal(first.Id, read.Slides[2].Id);
            if (format == WorksFormat.Odp)
            {
                Assert.Equal(SlideActionKind.Slide, objects[0].ClickAction?.Kind);
                Assert.Equal(first.Id, objects[1].ClickAction?.TargetSlideId);
                continue;
            }
            Assert.Equal(direct, objects[0].ClickAction?.Zoom);
            Assert.Equal(section, objects[1].ClickAction?.Zoom);
            Assert.True(objects[2].IsZoomSummary);
            Assert.Equal(new[] { chapter.Id, deck.Sections[0].Id },
                objects[2].Group!.Children.Select(card => card.ClickAction!.Zoom!.TargetId));
            Assert.Equal(authored.Slides[0].Objects.Select(item => item.Id), objects.Select(item => item.Id));
        }
    }

    [Fact]
    public async Task ZoomEditsKeepAssetsAndDeleteTargetsWithoutLeavingBrokenActions()
    {
        var (deck, chapter) = Deck();
        var home = deck.Slides[0];
        await using var session = PowerPointSdk.FromDocument(deck);
        SlideZoom slideZoom = new(SlideZoomTargetKind.Slide, deck.Slides[1].Id);
        await PowerPointSdk.InsertZoomAsync(session, home.Id, slideZoom);
        var before = PowerPointSdk.GetDocument(session);
        var card = Assert.Single(before.Slides[0].Objects);
        var ownCover = before.Assets[card.AssetId!.Value];
        var vector = SlideVisualAsset.ReadSvg("""
            <svg xmlns="http://www.w3.org/2000/svg" width="32" height="32">
              <rect x="2" y="2" width="28" height="28" fill="#336699"/>
            </svg>
            """u8);
        PowerPointSdk.ReplacePicture(session, home.Id, card.Id, vector);
        using (var data = new MemoryStream())
        {
            await session.SaveCopyAsync(data, WorksFormat.Pptx);
            data.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(data, new WorksOpenOptions("vector-cover.pptx"));
            var imported = Assert.Single(PowerPointSdk.GetDocument(reopened).Slides[0].Objects);
            Assert.Equal(vector.Id, imported.Visual?.AssetId);
            Assert.Equal(slideZoom with { CustomCover = true }, imported.ClickAction?.Zoom);
        }
        await PowerPointSdk.UpdateZoomAsync(session, home.Id, card.Id, slideZoom with { ReturnToParent = false }, cover: ownCover);
        var updated = PowerPointSdk.GetDocument(session).Slides[0].Objects[0];
        Assert.Null(updated.Visual);
        Assert.True(updated.ClickAction!.Zoom!.CustomCover);
        Assert.False(updated.ClickAction.Zoom.ReturnToParent);

        await PowerPointSdk.InsertSummaryZoomAsync(session, home.Id, [chapter.Id, deck.Sections[0].Id]);
        var latest = session.GetSnapshot();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PowerPointSdk.UpdateZoomAsync(session, home.Id, card.Id,
            slideZoom, refreshCover: true, cancellationToken: cancelled.Token));
        Assert.Equal(latest.Revision, session.GetSnapshot().Revision);

        session.ApplyCommands(new(deck.Id, latest.Revision, Guid.NewGuid(), "test", [new SetPresentationSections([])]));
        var withoutSections = PowerPointSdk.GetDocument(session);
        var summary = withoutSections.Slides[0].Objects[1];
        Assert.False(summary.IsZoomSummary);
        Assert.All(summary.Group!.Children, leaf =>
        {
            Assert.Null(leaf.ClickAction);
            Assert.True(withoutSections.Assets.ContainsKey(leaf.AssetId!.Value));
        });
        session.ApplyCommands(new(deck.Id, session.GetSnapshot().Revision, Guid.NewGuid(), "test",
            [new SetSlides(withoutSections.Slides.RemoveAt(1))]));
        Assert.Null(PowerPointSdk.GetDocument(session).Slides[0].Objects[0].ClickAction);
        Assert.True(session.Undo());
        Assert.True(PowerPointSdk.GetDocument(session).Slides[0].Objects[0].ClickAction!.Zoom!.CustomCover);
        Assert.True(session.Undo());
        Assert.True(PowerPointSdk.GetDocument(session).Slides[0].Objects[1].IsZoomSummary);
    }

    [Fact]
    public void SectionZoomRestoresTheExactCallingOccurrenceAndKeepsHistory()
    {
        var (deck, chapter) = Deck();
        var home = deck.Slides[0];
        var route = new PresentationCustomShow(Guid.NewGuid(), "Twice", [home.Id, home.Id, deck.Slides[^1].Id]);
        var nav = new SlideShowNavigation(deck.Slides, 0, [route], route.Id, deck.Sections);
        Assert.True(nav.Advance());
        Assert.Equal(1, nav.VisibleSlot);
        Assert.True(nav.Follow(Link(new(SlideZoomTargetKind.Section, chapter.Id))));
        Assert.Equal(2, nav.Current);
        Assert.True(nav.Advance());
        Assert.Equal(3, nav.Current);
        Assert.True(nav.Advance());
        Assert.Equal(0, nav.Current);
        Assert.Equal(1, nav.VisibleSlot);
        Assert.True(nav.Follow(new(SlideActionKind.LastViewed)));
        Assert.Equal(3, nav.Current);
        Assert.True(nav.Back());
        Assert.Equal(2, nav.Current);
        Assert.True(nav.Back());
        Assert.Equal(1, nav.VisibleSlot);
        Assert.True(nav.Follow(Link(new(SlideZoomTargetKind.Slide, deck.Slides[1].Id))));
        Assert.Equal(1, nav.Current);
        Assert.True(nav.Follow(new(SlideActionKind.EndShow)));
        Assert.Equal(1, nav.VisibleSlot);
    }

    [Fact]
    public void ReturningDuringZoomReusesTheCurrentThumbnailFrame()
    {
        var (deck, _) = Deck();
        var link = Link(new(SlideZoomTargetKind.Slide, deck.Slides[2].Id, true, 600));
        var origin = new SlideZoomOrigin(new(32, 55, 80, 50), 12, 600);
        var timeline = new SlideShowTimeline(deck.Slides, 0);
        Assert.True(timeline.Follow(link, 10, origin));
        var halfway = timeline.ZoomFrame(310)!.Value;
        Assert.Equal(.5, halfway.Amount);
        Assert.True(timeline.Back(310));
        var returning = timeline.ZoomFrame(310)!.Value;
        Assert.Equal(halfway.Amount, returning.Amount);
        Assert.Equal(origin, returning.Travel.Origin);
        Assert.True(returning.Travel.Returning);
        Assert.False(timeline.IsAnimating(610));
        Assert.True(timeline.Follow(link, 700, origin with { Duration = 0 }));
        Assert.False(timeline.IsAnimating(700));
        Assert.True(timeline.Next(701));
        Assert.Equal(0, timeline.Navigation.Current);
    }

    private static (PresentationDocument Deck, PresentationSection Chapter) Deck()
    {
        Slide home = new(Guid.NewGuid(), "#FFFFFF", []);
        Slide hidden = new(Guid.NewGuid(), "#405EA8", [], Hidden: true);
        Slide first = new(Guid.NewGuid(), "#D96A53", []);
        Slide last = new(Guid.NewGuid(), "#25837B", []);
        var chapter = new PresentationSection(Guid.NewGuid(), "Results", [hidden.Id, first.Id, last.Id]);
        return (new PresentationDocument(Guid.NewGuid(), [home, hidden, first, last])
        {
            Sections = [new(Guid.NewGuid(), "Overview", [home.Id]), chapter]
        }, chapter);
    }

    private static SlideAction Link(SlideZoom zoom) => new(SlideActionKind.Zoom) { Zoom = zoom };

    private static XElement Part(MemoryStream data, string name)
    {
        data.Position = 0;
        using var zip = new ZipArchive(data, ZipArchiveMode.Read, leaveOpen: true);
        using var stream = zip.GetEntry(name)!.Open();
        return XElement.Load(stream);
    }
}
