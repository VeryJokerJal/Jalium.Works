using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlideObjectGroupTests
{
    [Fact]
    public async Task PowerPointGroupGeometryMatchesItsSeparatedFramesAndHitPoints()
    {
        // DrawingML coordinates and separated frames from PowerPoint after resizing and flipping a grouped pair.
        const string pair = """
            <p:grpSp xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main"
                     xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
              <p:nvGrpSpPr><p:cNvPr id="4" name="Scaled pair"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
              <p:grpSpPr><a:xfrm rot="20460000" flipH="1"><a:off x="1485900" y="787400"/><a:ext cx="3551936" cy="751332"/>
                <a:chOff x="1079500" y="1092200"/><a:chExt cx="2336800" cy="863600"/></a:xfrm></p:grpSpPr>
              <p:sp><p:nvSpPr><p:cNvPr id="2" name="Rectangle"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>
                <p:spPr><a:xfrm rot="1860000"><a:off x="1079500" y="1092200"/><a:ext cx="774700" cy="546100"/></a:xfrm>
                  <a:prstGeom prst="rect"><a:avLst/></a:prstGeom><a:solidFill><a:srgbClr val="DB2323"/></a:solidFill></p:spPr></p:sp>
              <p:sp><p:nvSpPr><p:cNvPr id="3" name="Ellipse"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>
                <p:spPr><a:xfrm><a:off x="2463800" y="1295400"/><a:ext cx="952500" cy="660400"/></a:xfrm>
                  <a:prstGeom prst="ellipse"><a:avLst/></a:prstGeom><a:solidFill><a:srgbClr val="145BCF"/></a:solidFill></p:spPr></p:sp>
            </p:grpSp>
            """;
        await using var seed = PowerPointSdk.Create();
        using var file = new MemoryStream();
        await seed.SaveCopyAsync(file, WorksFormat.Pptx);
        file.Position = 0;
        ReplaceSlideArtwork(file, XElement.Parse(pair));
        file.Position = 0;
        await using var session = await PowerPointSdk.OpenAsync(file, new("scaled.pptx"));
        var slide = PowerPointSdk.GetDocument(session).Slides[0];
        var group = Assert.Single(slide.Objects);
        var children = Assert.IsType<SlideObjectGroup>(group.Group).Children;
        Assert.Equal("Scaled pair", group.Group!.Name);
        Assert.True(group.FlipHorizontal);
        Assert.DoesNotContain(session.Compatibility, notice => notice.Code == "PPT-OBJECTS");
        Assert.Equal(new SlideObjectHit(group.Id, children[0].Id), PowerPointSdk.HitTestObject(session, slide.Id, 340, 51));
        Assert.Equal(new SlideObjectHit(group.Id, children[1].Id), PowerPointSdk.HitTestObject(session, slide.Id, 179, 126));
        Assert.Null(PowerPointSdk.HitTestObject(session, slide.Id, 242, 93));
        byte[] painted = await Render(session);

        Assert.True(PowerPointSdk.UngroupObject(session, slide.Id, group.Id, expectedRevision: 0).Changed);
        var released = PowerPointSdk.GetDocument(session).Slides[0].Objects;
        Assert.Equal(children.Select(item => item.Id), released.Select(item => item.Id));
        Assert.Equal(295.3265, released[0].Bounds.X, .0001);
        Assert.Equal(32.1584, released[0].Bounds.Y, .0001);
        Assert.Equal(92.72, released[0].Bounds.Width, .0001);
        Assert.Equal(37.41, released[0].Bounds.Height, .0001);
        Assert.Equal(310, released[0].Rotation, .0001);
        Assert.True(released[0].FlipHorizontal);
        Assert.Equal(123.7792, released[1].Bounds.X, .0001);
        Assert.Equal(102.5109, released[1].Bounds.Y, .0001);
        Assert.Equal(painted, await Render(session));
        Assert.True(session.Undo());
        Assert.Same(group, Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].Objects));
    }

    [Fact]
    public async Task NestedNativeRoundTripsAndSlideDuplicationRetainMemberAssetsAndTargets()
    {
        var image = RasterAsset.Read(PngPageWriter.EncodeRgba(2, 1, [228, 32, 62, 255, 35, 68, 201, 255]));
        var picture = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(50, 80, 92, 44), AssetId: image.Id)
        {
            FlipHorizontal = true,
            ClickAction = new(SlideActionKind.EndShow)
        };
        var box = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(160, 58, 63, 79), Fill: "#2A9835", Rotation: 45);
        var label = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(244, 118, 100, 42), "Grouped label");
        var animation = new SlideAnimation(Guid.NewGuid(), picture.Id, SlideAnimationKind.Appear, SlideAnimationTrigger.OnClick, DurationMilliseconds: 1);
        var page = new Slide(Guid.NewGuid(), "#FFFFFF", [picture, box, label]) { Animations = [animation], ReadingOrder = [label.Id, picture.Id, box.Id] };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [page])
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(image.Id, image)
        });
        Guid inner = Guid.NewGuid(), outer = Guid.NewGuid();
        Assert.True(PowerPointSdk.GroupObjects(session, page.Id, inner, [box.Id, picture.Id], "Inner").Changed);
        Assert.True(PowerPointSdk.GroupObjects(session, page.Id, outer, [label.Id, inner], "Outer").Changed);
        Assert.True(PowerPointSdk.SetGroupGeometry(session, page.Id, outer, new(78, 61, 310, 115), 18, flipVertical: true).Changed);
        var grouped = Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].Objects);
        Assert.Equal(inner, grouped.Group!.Children[0].Id);
        Assert.Equal(picture, grouped.Group.Children[0].Group!.Children[0]);
        Assert.Equal(image.Id, Assert.Single(PowerPointSdk.GetDocument(session).Assets).Key);
        byte[] painted = await Render(session);
        foreach (var format in new[] { WorksFormat.Pptx, WorksFormat.Works })
        {
            using var file = new MemoryStream();
            await session.SaveCopyAsync(file, format);
            file.Position = 0;
            if (format == WorksFormat.Pptx)
            {
                using var native = Pptx.Open(file, false);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native)
                    .Select(error => $"{error.Path?.XPath}: {error.Description}"));
            }
            file.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(file, new("nested" + DocumentStore.Extension(format)));
            var loaded = PowerPointSdk.GetDocument(reopened);
            var restored = Assert.Single(loaded.Slides[0].Objects);
            Assert.Equal(outer, restored.Id);
            Assert.Equal(grouped.Bounds, restored.Bounds);
            Assert.Equal(grouped.Group.ChildBounds, restored.Group!.ChildBounds);
            Assert.Equal(inner, restored.Group.Children[0].Id);
            var nestedPicture = restored.Group.Children[0].Group!.Children[0];
            Assert.Equal(picture.Id, nestedPicture.Id);
            Assert.Equal(picture.ClickAction, nestedPicture.ClickAction);
            Assert.Equal(picture.FlipHorizontal, nestedPicture.FlipHorizontal);
            Assert.True(restored.FlipVertical);
            Assert.Equal(picture.Id, Assert.Single(loaded.Slides[0].Animations).ObjectId);
            Assert.Contains(picture.Id, loaded.Slides[0].ReadingOrder);
            Assert.Equal(image.Id, Assert.Single(loaded.Assets).Key);
            if (format == WorksFormat.Works) Assert.Equal(painted, await Render(reopened));
        }

        Guid copy = Guid.NewGuid();
        Assert.True(PowerPointSdk.DuplicateSlide(session, page.Id, copy).Changed);
        var duplicate = PowerPointSdk.GetDocument(session).Slides[1];
        var copiedOuter = Assert.Single(duplicate.Objects);
        var copiedInner = copiedOuter.Group!.Children[0];
        var ids = copiedOuter.Group.Children.Concat(copiedInner.Group!.Children).Prepend(copiedOuter).Select(item => item.Id).ToArray();
        Assert.DoesNotContain(ids, id => id == picture.Id || id == box.Id || id == label.Id || id == outer || id == inner);
        var copiedPicture = copiedInner.Group.Children[0];
        Assert.Equal(copiedPicture.Id, Assert.Single(duplicate.Animations).ObjectId);
        Assert.Equal(image.Id, copiedPicture.AssetId);
        Assert.Equal(painted, await Render(session, 2));
    }

    private static async Task<byte[]> Render(WorksSession session, int page = 1)
    {
        using var file = new MemoryStream();
        await session.RenderPagePngAsync(file, new(PageNumber: page, Dpi: 72));
        return file.ToArray();
    }

    private static void ReplaceSlideArtwork(Stream file, XElement group)
    {
        using var archive = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true);
        const string name = "ppt/slides/slide1.xml";
        var part = archive.GetEntry(name)!;
        XDocument markup;
        using (var content = part.Open()) markup = XDocument.Load(content);
        part.Delete();
        XNamespace presentation = group.Name.Namespace;
        markup.Descendants(presentation + "spTree").Single().Add(group);
        using var updated = archive.CreateEntry(name).Open();
        markup.Save(updated);
    }
}
