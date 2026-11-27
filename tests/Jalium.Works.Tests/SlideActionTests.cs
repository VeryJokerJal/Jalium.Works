using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using SkiaSharp;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class SlideActionTests
{
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";

    [Fact]
    public async Task NativeClickActionsUseSlidePartsAndExternalHyperlinksAfterReorder()
    {
        var destination = Blank(hidden: true);
        var alternate = Blank();
        var jump = new SlideAction(SlideActionKind.Slide, destination.Id, ScreenTip: "附录");
        var external = new SlideAction(SlideActionKind.External, Address: "https://example.org/agenda?q=1#details");
        var actions = new[] { jump, external, new SlideAction(SlideActionKind.LastViewed), new SlideAction(SlideActionKind.EndShow) };
        using var pixels = new SKBitmap(2, 2);
        pixels.Erase(SKColors.Teal);
        using var image = pixels.Encode(SKEncodedImageFormat.Png, 100);
        var asset = RasterAsset.Read(image.ToArray());
        var first = Blank() with { Objects = [
            Shape() with { ClickAction = actions[0] },
            new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(40, 80, 90, 55), AssetId: asset.Id) { ClickAction = actions[1] },
            new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(40, 150, 180, 90)) { Table = SlideTable.Create(2, 2, 180, 90), ClickAction = actions[2] },
            Shape() with { ClickAction = actions[3] }
        ] };
        var document = new PresentationDocument(Guid.NewGuid(), [first, alternate, destination])
            { Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset) };
        var session = DocumentSession.FromDocument(document);
        session.Execute(new SetSlides([first, destination, alternate]), "test");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var native = Path.Combine(folder.FullName, "clicks.pptx");
            var work = Path.Combine(folder.FullName, "clicks.jwork");
            await DocumentStore.SaveAsync(session, native);
            await DocumentStore.SaveAsync(session, work);
            using (var pptx = Pptx.Open(native, false)) Assert.Empty(new OpenXmlValidator().Validate(pptx));
            using (var zip = ZipFile.OpenRead(native))
            {
                var slide = Read(zip, "ppt/slides/slide1.xml");
                var click = slide.Descendants(A + "hlinkClick").ToArray();
                Assert.Equal(4, click.Length);
                Assert.All(click, item => Assert.Equal("cNvPr", item.Parent!.Name.LocalName));
                Assert.Equal("ppaction://hlinksldjump", (string?)click[0].Attribute("action"));
                Assert.Equal("附录", (string?)click[0].Attribute("tooltip"));
                Assert.Equal("ppaction://hlinkshowjump?jump=lastslideviewed", (string?)click[2].Attribute("action"));
                var relations = Read(zip, "ppt/slides/_rels/slide1.xml.rels").Elements(PackageRelationships + "Relationship").ToArray();
                var link = Assert.Single(relations, item => (string?)item.Attribute("Id") == (string?)click[0].Attribute(R + "id"));
                Assert.EndsWith("/slide", (string)link.Attribute("Type")!);
                Assert.Equal("slide2.xml", (string?)link.Attribute("Target"));
                Assert.Null(link.Attribute("TargetMode"));
                var web = Assert.Single(relations, item => (string?)item.Attribute("Id") == (string?)click[1].Attribute(R + "id"));
                Assert.EndsWith("/hyperlink", (string)web.Attribute("Type")!);
                Assert.Equal("External", (string?)web.Attribute("TargetMode"));
                Assert.Equal(external.Address, (string?)web.Attribute("Target"));
            }
            foreach (string file in new[] { native, work })
            {
                var reopened = await DocumentStore.OpenAsync(file);
                Assert.Empty(reopened.Notices);
                var deck = Assert.IsType<PresentationDocument>(reopened.Snapshot.Document);
                Assert.Equal(destination.Id, deck.Slides[1].Id);
                Assert.True(deck.Slides[1].Hidden);
                Assert.Equal(actions, deck.Slides[0].Objects.Select(item => item.ClickAction));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnsupportedProgramActionsDoNotBecomeClickableLinks()
    {
        var original = Blank() with { Objects = [Shape() with { ClickAction = new(SlideActionKind.External, Address: "https://example.org") }] };
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(folder.FullName, "program.pptx");
            await DocumentStore.SaveAsync(DocumentSession.FromDocument(new PresentationDocument(Guid.NewGuid(), [original])), path);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                const string part = "ppt/slides/slide1.xml";
                var xml = Read(zip, part);
                xml.Descendants(A + "hlinkClick").Single().SetAttributeValue("action", "ppaction://program");
                zip.GetEntry(part)!.Delete();
                await using var output = zip.CreateEntry(part).Open();
                xml.Save(output);
            }
            var reopened = await DocumentStore.OpenAsync(path);
            Assert.Null(Assert.IsType<PresentationDocument>(reopened.Snapshot.Document).Slides[0].Objects[0].ClickAction);
            Assert.Contains(reopened.Notices, notice => notice.Code == "PPT-ACTIONS");
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void DeletingATargetRemovesItsJumpAndUndoRestoresBoth()
    {
        var target = Blank();
        var action = new SlideAction(SlideActionKind.Slide, target.Id);
        var first = Blank() with { Objects = [Shape() with { ClickAction = action }] };
        var state = DocumentSession.FromDocument(new PresentationDocument(Guid.NewGuid(), [first, target]));
        state.Execute(new SetSlides([first]), "test");
        Assert.Null(Assert.IsType<PresentationDocument>(state.Snapshot.Document).Slides[0].Objects[0].ClickAction);
        Assert.True(state.Undo());
        var restored = Assert.IsType<PresentationDocument>(state.Snapshot.Document);
        Assert.Equal(target.Id, restored.Slides[1].Id);
        Assert.Equal(action, restored.Slides[0].Objects[0].ClickAction);
        var missing = first with { Objects = [first.Objects[0] with { ClickAction = new(SlideActionKind.Slide, Guid.NewGuid()) }] };
        Assert.Throws<InvalidDataException>(() => state.Execute(new SetSlides([missing, target]), "test"));
    }

    [Fact]
    public void ExplicitHiddenTargetAndLastViewedUseActualVisitHistory()
    {
        var first = Blank(); var hidden = Blank(hidden: true); var third = Blank(); var fourth = Blank();
        var playback = new SlideShowNavigation([first, hidden, third, fourth], selected: 0);
        Assert.Equal(2, playback.Next);
        Assert.True(playback.Follow(new SlideAction(SlideActionKind.Slide, hidden.Id)));
        Assert.Equal(1, playback.Current);
        Assert.True(playback.VisibleSlot < 0);
        Assert.True(playback.Follow(new SlideAction(SlideActionKind.LastViewed)));
        Assert.Equal(0, playback.Current);
        Assert.True(playback.Follow(new SlideAction(SlideActionKind.Last)));
        Assert.Equal(3, playback.Current);
        Assert.True(playback.Back());
        Assert.Equal(0, playback.Current);
        Assert.False(playback.Follow(new SlideAction(SlideActionKind.LastViewed)));
        Assert.True(playback.Follow(new SlideAction(SlideActionKind.Next)));
        Assert.Equal(2, playback.Current);
        Assert.True(playback.Follow(new SlideAction(SlideActionKind.Previous)));
        Assert.Equal(0, playback.Current);
    }

    [Theory]
    [InlineData("https://example.org/reference", true)]
    [InlineData("mailto:presenter@example.org", true)]
    [InlineData("https://example.org/\nsite", false)]
    [InlineData("https://someone@example.org/", false)]
    [InlineData("file:///C:/temp/document.txt", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("custom:external-program", false)]
    public void OnlyWordCompatibleBrowserTargetsMayOpen(string address, bool permitted)
    {
        Assert.Equal(permitted, new SlideAction(SlideActionKind.External, Address: address).TryBrowserTarget(out _));
    }

    [Fact]
    public void HitTestingUsesRotationShapeAndTopmostOcclusion()
    {
        var link = Shape() with { Bounds = new(10, 10, 100, 20), Rotation = 90, ClickAction = new(SlideActionKind.Next) };
        var overlay = Shape() with { Kind = SlideObjectKind.Ellipse, Bounds = new(55, 10, 20, 20) };
        var slide = Blank() with { Objects = [link, overlay] };
        Assert.Equal(link.Id, SlideActionHitTest.ObjectAt(slide, 55, 60, 3)!.Id);
        Assert.Equal(overlay.Id, SlideActionHitTest.ObjectAt(slide, 64, 19, 3)!.Id);
        Assert.Null(SlideActionHitTest.ObjectAt(slide, 102, 19, 3));
        var line = Shape() with { Kind = SlideObjectKind.Line, Bounds = new(0, 0, 100, 100) };
        slide = slide with { Objects = [line] };
        Assert.Equal(line.Id, SlideActionHitTest.ObjectAt(slide, 52, 51, 3)!.Id);
        Assert.Null(SlideActionHitTest.ObjectAt(slide, 15, 78, 3));
    }

    private static Slide Blank(bool hidden = false) => DocumentFactory.CreateSlide() with { Hidden = hidden };
    private static SlideObject Shape() => new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(10, 10, 90, 35), "链接");
    private static XElement Read(ZipArchive zip, string part)
    {
        using var input = zip.GetEntry(part)!.Open();
        return XElement.Load(input);
    }
}
