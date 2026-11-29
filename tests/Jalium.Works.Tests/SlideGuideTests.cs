using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlideGuideTests
{
    [Fact]
    public async Task PointerAndKeyboardUseTheSameObjectAnchorAndUndoEachChange()
    {
        var box = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(95, 42, 40, 20), Rotation: 90);
        var guide = new SlideGuide(Guid.NewGuid(), SlideGuideOrientation.Vertical, 100);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [box]);
        var view = new SlideViewSettings(10, 12, SnapToObjects: true) { Guides = [guide] };
        var deck = new PresentationDocument(Guid.NewGuid(), [slide]) { ViewSettings = view };
        await using var pointer = PowerPointSdk.FromDocument(deck);
        await using var keyboard = PowerPointSdk.FromDocument(deck);

        Assert.Equal(1, PowerPointSdk.PlaceGuide(pointer, slide.Id, guide with { Position = 110 }, expectedRevision: 0).Revision);
        Assert.Equal(1, PowerPointSdk.NudgeGuide(keyboard, slide.Id, guide.Id, 1, expectedRevision: 0).Revision);
        var snapped = guide with { Position = 105 };
        Assert.Equal(snapped, Assert.Single(PowerPointSdk.GetViewSettings(pointer).Guides));
        Assert.Equal(snapped, Assert.Single(PowerPointSdk.GetViewSettings(keyboard).Guides));
        Assert.True(keyboard.Undo());
        Assert.Equal(guide, Assert.Single(PowerPointSdk.GetViewSettings(keyboard).Guides));
        Assert.False(keyboard.Undo());
        Assert.True(keyboard.Redo());
        Assert.Equal(snapped, Assert.Single(PowerPointSdk.GetViewSettings(keyboard).Guides));
    }

    [Fact]
    public async Task OccupiedNativePositionRejectsDropAndAnExistingAnchorDoesNotTrapKeyboardNudge()
    {
        var anchor = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(22, 40, 50, 25));
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [anchor]);
        var guide = new SlideGuide(Guid.NewGuid(), SlideGuideOrientation.Vertical, 22);
        var view = new SlideViewSettings(SnapToGrid: false, SnapToObjects: true) { Guides = [guide] };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]) { ViewSettings = view });
        var incoming = new SlideGuide(Guid.NewGuid(), guide.Orientation, 22.04);
        var placement = new SlideGuideLayout(slide, view, incoming.Orientation, 960, incoming.Id, 6);

        Assert.Equal(new SlideGuidePosition(22, Occupied: true), placement.Resolve(incoming.Position, bypassSnapping: true));
        Assert.Throws<ArgumentException>(() => PowerPointSdk.PlaceGuide(session, slide.Id, incoming, bypassSnapping: true));
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.False(session.Undo());

        Assert.True(PowerPointSdk.NudgeGuide(session, slide.Id, guide.Id, 1).Changed);
        Assert.Equal(23, Assert.Single(PowerPointSdk.GetViewSettings(session).Guides).Position);
        Assert.True(PowerPointSdk.NudgeGuide(session, slide.Id, guide.Id, -1, largeStep: true, bypassSnapping: true).Changed);
        Assert.Equal(13, Assert.Single(PowerPointSdk.GetViewSettings(session).Guides).Position);
    }

    [Fact]
    public async Task PointerPlacementClampsToVisibleSlideAndExactCoordinatesCanBeOutsideThePage()
    {
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", []);
        var deck = new PresentationDocument(Guid.NewGuid(), [slide], 720.05, 405);
        await using var session = PowerPointSdk.FromDocument(deck);
        var guide = new SlideGuide(Guid.NewGuid(), SlideGuideOrientation.Vertical, 990);

        PowerPointSdk.PlaceGuide(session, slide.Id, guide, bypassSnapping: true);
        Assert.Equal(720, Assert.Single(PowerPointSdk.GetViewSettings(session).Guides).Position);
        Assert.False(PowerPointSdk.NudgeGuide(session, slide.Id, guide.Id, 1, bypassSnapping: true).Changed);
        PowerPointSdk.SetGuide(session, guide with { Position = -19.1875 });
        Assert.Equal(-19.25, Assert.Single(PowerPointSdk.GetViewSettings(session).Guides).Position);
        Assert.False(PowerPointSdk.NudgeGuide(session, slide.Id, guide.Id, -1, bypassSnapping: true).Changed);
        Assert.Equal(-19.25, Assert.Single(PowerPointSdk.GetViewSettings(session).Guides).Position);
    }

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task MovedAndRemovedGuidesRetainNativePrecisionAndIdentityAfterReopening(WorksFormat format)
    {
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", []);
        var vertical = new SlideGuide(Guid.NewGuid(), SlideGuideOrientation.Vertical, 33.25);
        var horizontal = new SlideGuide(Guid.NewGuid(), SlideGuideOrientation.Horizontal, 21);
        var view = new SlideViewSettings(20, 10, ShowRulers: true, ShowGuides: false) { Guides = [vertical, horizontal] };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]) { ViewSettings = view });
        var added = new SlideGuide(Guid.NewGuid(), SlideGuideOrientation.Vertical, 80.0625);

        PowerPointSdk.SetGuide(session, added);
        PowerPointSdk.PlaceGuide(session, slide.Id, horizontal with { Position = 31.3 });
        Assert.True(PowerPointSdk.RemoveGuide(session, vertical.Id).Changed);
        Assert.False(PowerPointSdk.RemoveGuide(session, vertical.Id).Changed);
        Assert.Equal(3, session.GetSnapshot().Revision);
        Assert.True(session.Undo());
        Assert.Contains(vertical, PowerPointSdk.GetViewSettings(session).Guides);
        Assert.True(session.Redo());

        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        stream.Position = 0;
        if (format == WorksFormat.Pptx)
        {
            using (var native = Pptx.Open(stream, false))
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(error => error.Description));
            stream.Position = 0;
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            using var part = zip.GetEntry("ppt/viewProps.xml")!.Open();
            XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
            var lines = XDocument.Load(part).Descendants(p + "guide");
            Assert.Equal(new[] { ("horz", "240"), ("vert", "641") }, lines.Select(line => ((string)line.Attribute("orient")!, (string)line.Attribute("pos")!)));
        }
        stream.Position = 0;
        await using var restored = await PowerPointSdk.OpenAsync(stream, new("guides" + DocumentStore.Extension(format)));
        Assert.Empty(restored.Compatibility);
        var settings = PowerPointSdk.GetViewSettings(restored);
        Assert.True(settings.ShowRulers);
        Assert.True(settings.ShowGuides);
        Assert.Equal(new[] { horizontal with { Position = 30 }, added with { Position = 80.125 } }, settings.Guides.ToArray());
    }
}
