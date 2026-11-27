using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideLayoutTests
{
    [Theory]
    [InlineData(Engine.DocumentFormat.Pptx)]
    [InlineData(Engine.DocumentFormat.Works)]
    public async Task NativeGridGuideAndRulerPreferencesRoundTripAndRemainUndoable(Engine.DocumentFormat format)
    {
        var view = new SlideViewSettings(18.25, 12.5, ShowGrid: true, ShowRulers: true, ShowGuides: false,
            SnapToGrid: false, SnapToObjects: true, SnapToGuides: false)
        {
            Guides = [new(Guid.NewGuid(), SlideGuideOrientation.Vertical, 90.125), new(Guid.NewGuid(), SlideGuideOrientation.Horizontal, 40.5)]
        };
        await using var source = PowerPointSdk.Create();
        Assert.Equal(4, PowerPointSdk.GetViewSettings(source).GridWidth);
        Assert.Equal(1, PowerPointSdk.SetViewSettings(source, view).Revision);
        Assert.True(source.Undo());
        Assert.False(PowerPointSdk.GetViewSettings(source).ShowGrid);
        Assert.True(source.Redo());
        using var stream = new MemoryStream();
        await source.SaveCopyAsync(stream, format);
        stream.Position = 0;
        if (format == Engine.DocumentFormat.Pptx)
        {
            using (var pptx = Pptx.Open(stream, false))
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(pptx).Select(error => error.Description));
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            using var part = zip.GetEntry("ppt/viewProps.xml")!.Open();
            var xml = XDocument.Load(part);
            XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
            Assert.Equal("231775", (string?)xml.Descendants(p + "gridSpacing").Single().Attribute("cx"));
            Assert.Equal(["721", "324"], xml.Descendants(p + "guide").Select(item => (string?)item.Attribute("pos")));
        }
        stream.Position = 0;
        await using var result = await PowerPointSdk.OpenAsync(stream, new WorksOpenOptions("layout" + DocumentStore.Extension(format)));
        var restored = PowerPointSdk.GetViewSettings(result);
        Assert.Empty(result.Compatibility);
        Assert.Equal(view with { Guides = [] }, restored with { Guides = [] });
        Assert.Equal(view.Guides.ToArray(), restored.Guides.ToArray());
    }

    [Fact]
    public async Task NudgeAndMouseProposalUseTheSameDocumentCoordinatesForAMultiselection()
    {
        var a = Shape(10, 17, 20, 14);
        var b = Shape(54, 48, 24, 20);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [a, b]);
        var view = new SlideViewSettings(20, 12)
        {
            Guides = [new(Guid.NewGuid(), SlideGuideOrientation.Vertical, 23)]
        };
        var deck = new PresentationDocument(Guid.NewGuid(), [slide]) { ViewSettings = view };
        await using var keyboard = PowerPointSdk.FromDocument(deck);
        await using var mouse = PowerPointSdk.FromDocument(deck);
        PowerPointSdk.NudgeObjects(keyboard, slide.Id, [a.Id, b.Id], 1, 0);
        PowerPointSdk.MoveObjects(mouse, slide.Id, [a.Id, b.Id], 10, 0);
        var moved = PowerPointSdk.GetDocument(mouse).Slides[0].Objects;
        Assert.Equal(moved.ToArray(), PowerPointSdk.GetDocument(keyboard).Slides[0].Objects.ToArray());
        Assert.Equal((23d, 17d), (moved[0].Bounds.X, moved[0].Bounds.Y));
        Assert.Equal((67d, 48d), (moved[1].Bounds.X, moved[1].Bounds.Y));
        Assert.True(mouse.Undo());
        Assert.Equal(slide.Objects.ToArray(), PowerPointSdk.GetDocument(mouse).Slides[0].Objects.ToArray());
        Assert.True(mouse.Redo());
        Assert.Equal(moved.ToArray(), PowerPointSdk.GetDocument(mouse).Slides[0].Objects.ToArray());

        PowerPointSdk.NudgeObjects(mouse, slide.Id, [a.Id, b.Id], 1, 0, bypassSnapping: true);
        Assert.Equal(24, PowerPointSdk.GetDocument(mouse).Slides[0].Objects[0].Bounds.X);
        // A direction that moves off a guide still emits a nudge and never sticks to the same anchor.
        PowerPointSdk.NudgeObjects(keyboard, slide.Id, [a.Id, b.Id], 1, 0);
        Assert.Equal(40, PowerPointSdk.GetDocument(keyboard).Slides[0].Objects[0].Bounds.X);
    }

    [Fact]
    public async Task AlignAndDistributeUseRotatedOutlinesWithoutChangingShapeStylesOrLayerOrder()
    {
        var a = Shape(20, 30, 28, 10) with { Rotation = 90, Fill = "#BFD7CA" };
        var b = Shape(92, 80, 17, 36);
        var c = Shape(178, 65, 31, 22);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [a, b, c]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 300, 200));
        var distributed = PowerPointSdk.ArrangeObjects(session, slide.Id, [a.Id, b.Id, c.Id], SlideArrangeKind.DistributeHorizontally);
        Assert.Equal(1, distributed.Revision);
        var changed = PowerPointSdk.GetDocument(session).Slides[0].Objects;
        Assert.Equal([a.Id, b.Id, c.Id], changed.Select(item => item.Id));
        Assert.Equal(a, changed[0]);
        Assert.Equal(c, changed[2]);
        var left = SlideObjectLayout.Outline(changed[0]);
        var middle = SlideObjectLayout.Outline(changed[1]);
        var right = SlideObjectLayout.Outline(changed[2]);
        Assert.Equal(middle.X - left.X - left.Width, right.X - middle.X - middle.Width, precision: 8);
        PowerPointSdk.ArrangeObjects(session, slide.Id, [a.Id, b.Id, c.Id], SlideArrangeKind.Bottom, SlideAlignmentTarget.Slide);
        var aligned = PowerPointSdk.GetDocument(session).Slides[0].Objects;
        foreach (var item in aligned)
        {
            var outline = SlideObjectLayout.Outline(item);
            Assert.Equal(200, outline.Y + outline.Height, precision: 8);
        }
        Assert.True(session.Undo());
        Assert.Equal(changed.ToArray(), PowerPointSdk.GetDocument(session).Slides[0].Objects.ToArray());
        Assert.True(session.Undo());
        Assert.Equal(slide.Objects.ToArray(), PowerPointSdk.GetDocument(session).Slides[0].Objects.ToArray());
    }

    [Fact]
    public async Task InvalidGuideAndSelectionDoNotAdvanceRevision()
    {
        await using var session = PowerPointSdk.Create();
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetViewSettings(session, new SlideViewSettings(GridWidth: 0)));
        var items = new[] { new SlideGuide(Guid.NewGuid(), SlideGuideOrientation.Vertical, 10), new SlideGuide(Guid.NewGuid(), SlideGuideOrientation.Vertical, 10.01) };
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetViewSettings(session, new SlideViewSettings { Guides = [.. items] }));
        Assert.Throws<ArgumentException>(() => PowerPointSdk.MoveObjects(session, slide.Id, [Guid.NewGuid()], 10, 1));
        Assert.Equal(0, session.GetSnapshot().Revision);
    }

    private static SlideObject Shape(double x, double y, double width, double height) =>
        new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(x, y, width, height));
}
