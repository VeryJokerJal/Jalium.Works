using System.Collections.Immutable;
using System.IO.Compression;
using System.Text.Json;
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

public sealed class PresentationArtworkTests
{
    [Fact]
    public async Task MasterUpdatesKeepLocalCopiesAndHonorTheVisibilityOfBothDesignLayers()
    {
        var red = Pixel(192, 43, 60);
        var blue = Pixel(22, 93, 156);
        var green = Pixel(26, 150, 82);
        await using var seed = PowerPointSdk.Create();
        var catalog = PowerPointSdk.CreateDesign(seed);
        var logo = Picture(red, new(40, 40, 120, 60), "Master logo");
        var master = catalog.Masters[0] with { Artwork = [logo] };
        var accent = Picture(green, new(90, 50, 120, 60), "Layout logo");
        var layout = catalog.Layouts[0] with { Artwork = [accent] };
        var mutedLayout = catalog.Layouts[1] with { ShowMasterArtwork = false, Artwork = [accent with { Id = Guid.NewGuid() }] };
        var local = Picture(red, new(132, 64, 32, 30), "Slide-local copy");
        var visible = new Slide(Guid.NewGuid(), null, [local]) { Design = new(layout.Id) };
        var hidden = new Slide(Guid.NewGuid(), null, [local with { Id = Guid.NewGuid() }])
        {
            Design = new(layout.Id, ShowMasterArtwork: false)
        };
        var layoutOnly = new Slide(Guid.NewGuid(), null, []) { Design = new(mutedLayout.Id) };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [visible, hidden, layoutOnly])
        {
            Design = catalog with { Masters = [master], Layouts = [layout, mutedLayout] },
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(red.Id, red).Add(green.Id, green)
        });
        var before = PowerPointSdk.GetDocument(session);
        Assert.Equal([logo.Id, accent.Id], before.Slides[0].InheritedArtwork.Select(item => item.Id));
        Assert.Empty(before.Slides[1].InheritedArtwork);
        Assert.Equal(mutedLayout.Artwork[0].Id, Assert.Single(before.Slides[2].InheritedArtwork).Id);
        var original = await Render(session, 1);
        Assert.Equal((192, 43, 60), At(original, 50, 60));
        Assert.Equal((26, 150, 82), At(original, 104, 76));
        Assert.Equal((192, 43, 60), At(original, 140, 80));
        Assert.Equal((255, 255, 255), At(await Render(session, 2), 104, 76));
        var stats = PowerPointSdk.GetPageRenderStatistics(session);

        var replacement = logo with { AssetId = blue.Id, Crop = new(.10, 0, .10, 0), Rotation = 12 };
        Assert.True(PowerPointSdk.SetMasterArtwork(session, master.Id, [replacement], [blue], expectedRevision: 0).Changed);
        var after = PowerPointSdk.GetDocument(session);
        Assert.Equal(replacement, after.Slides[0].InheritedArtwork[0]);
        Assert.Empty(after.Slides[1].InheritedArtwork);
        Assert.Equal(local, Assert.Single(after.Slides[0].Objects));
        Assert.Equal(red.Id, Assert.Single(after.Slides[1].Objects).AssetId);
        Assert.True(after.Assets.ContainsKey(red.Id));
        var recolored = await Render(session, 1);
        Assert.Equal((22, 93, 156), At(recolored, 76, 60));
        Assert.Equal((26, 150, 82), At(recolored, 104, 76));
        Assert.Equal((192, 43, 60), At(recolored, 140, 80));
        Assert.Equal(stats.RecordedPages + 1, PowerPointSdk.GetPageRenderStatistics(session).RecordedPages);
        Assert.True(session.Undo());
        Assert.Same(before, PowerPointSdk.GetDocument(session));
        Assert.True(session.Redo());
        Assert.Same(after, PowerPointSdk.GetDocument(session));

        var noLocalCopies = after.Slides.Select(page => page with { Objects = [] }).ToImmutableArray();
        Apply(session, new SetSlides(noLocalCopies));
        var remaining = PowerPointSdk.GetDocument(session);
        Assert.Equal(2, remaining.Assets.Count);
        Assert.False(remaining.Assets.ContainsKey(red.Id));
        Assert.False(Apply(session, new CleanPresentation(SlideCleanupOperations.RemoveUnusedImages)).Changed);
        PowerPointSdk.SetMasterArtwork(session, master.Id, []);
        Assert.Equal(green.Id, Assert.Single(PowerPointSdk.GetDocument(session).Assets).Key);
    }

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task NativePicturesAndFilledPicturePlaceholdersKeepTheirGeometryAndAssetsAcrossSave(WorksFormat format)
    {
        var preview = Pixel(185, 55, 94);
        var svg = SlideVisualAsset.ReadSvg("""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 12"><rect width="24" height="12" fill="#2F745D"/></svg>
            """u8);
        await using var seed = PowerPointSdk.Create();
        var design = PowerPointSdk.CreateDesign(seed);
        var masterPicture = Picture(preview, new(35, 45, 120, 60), "Master mark") with
            { Rotation = 12, Crop = new(.1, 0, .05, 0), PictureOpacity = .4 };
        var master = design.Masters[0] with { Artwork = [masterPicture] };
        var vector = Picture(preview, new(620, 40, 180, 90), "Vector in layout") with
            { Visual = new(SlideVisualKind.Svg, svg.Id), PictureOpacity = .65 };
        var placeholder = new SlidePlaceholderDefinition(8, "pic", new(new(105, 215, 280, 140), Rotation: 8));
        var layout = design.Layouts[0] with { Placeholders = [placeholder], Artwork = [vector] };
        var photo = Picture(preview, new(40, 25, 80, 40), "Local photo") with
        {
            Design = new(8, "pic", SlideInheritedFormatting.Bounds | SlideInheritedFormatting.Rotation), IsDecorative = false
        };
        var binding = new SlideDesignBinding(layout.Id);
        var page = new Slide(Guid.NewGuid(), null, [photo]) { Design = binding };
        var suppressed = new Slide(Guid.NewGuid(), null, []) { Design = binding with { ShowMasterArtwork = false } };
        var unassigned = new Slide(Guid.NewGuid(), null, []);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [page, suppressed, unassigned])
        {
            Design = design with { Masters = [master], Layouts = [layout] },
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(preview.Id, preview),
            VisualAssets = ImmutableDictionary<Guid, SlideVisualAsset>.Empty.Add(svg.Id, svg)
        });
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, format);
        file.Position = 0;
        if (format == WorksFormat.Pptx) CheckNativeParts(file);
        file.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(file, new("artwork" + DocumentStore.Extension(format)));
        var imported = PowerPointSdk.GetDocument(opened);
        Assert.DoesNotContain(opened.Compatibility, notice => notice.Code == "PPT-MASTER");
        Assert.Equal(masterPicture, Assert.Single(imported.Design!.Masters[0].Artwork));
        Assert.Equal(vector, Assert.Single(imported.Design.Layouts[0].Artwork));
        Assert.Equal(svg.Bytes.ToArray(), Assert.Single(imported.VisualAssets).Value.Bytes.ToArray());
        Assert.Equal(2, imported.Slides[0].InheritedArtwork.Length);
        Assert.Equal(new double?[] { .4, .65 }, imported.Slides[0].InheritedArtwork.Select(item => item.PictureOpacity));
        Assert.Empty(imported.Slides[1].InheritedArtwork);
        Assert.Empty(imported.Slides[2].InheritedArtwork);
        var reloaded = Assert.Single(imported.Slides[0].Objects);
        Assert.Equal(photo.Design, reloaded.Design);
        Assert.Equal(placeholder.Formatting.Bounds, reloaded.Bounds);
        Assert.Equal(8, reloaded.Rotation);

        PowerPointSdk.MoveObjects(opened, page.Id, [photo.Id], 40, 0, bypassSnapping: true);
        var revisedLayout = imported.Design.Layouts[0] with
        {
            Placeholders = [placeholder with { Formatting = new(new(155, 230, 250, 125), Rotation: 15) }]
        };
        PowerPointSdk.SetDesign(opened, imported.Design with { Layouts = [revisedLayout] });
        var moved = Assert.Single(PowerPointSdk.GetDocument(opened).Slides[0].Objects);
        Assert.Equal(new LogicalBounds(145, 215, 280, 140), moved.Bounds);
        Assert.Equal(15, moved.Rotation);
        Assert.Equal(SlideInheritedFormatting.Rotation, moved.Design!.Inherited);
        using var updated = new MemoryStream();
        await opened.SaveCopyAsync(updated, format);
        updated.Position = 0;
        await using var restored = await PowerPointSdk.OpenAsync(updated, new("edited" + DocumentStore.Extension(format)));
        var roundTrip = Assert.Single(PowerPointSdk.GetDocument(restored).Slides[0].Objects);
        Assert.Equal(moved.Bounds, roundTrip.Bounds);
        Assert.Equal(moved.Rotation, roundTrip.Rotation);
    }

    [Fact]
    public async Task ArtworkCommandsValidateAsAUnitAndUseSourceGeneratedSerialization()
    {
        await using var session = PowerPointSdk.Create();
        var design = PowerPointSdk.CreateDesign(session);
        PowerPointSdk.SetDesign(session, design, design.Layouts[0].Id);
        var previous = PowerPointSdk.GetDocument(session);
        long revision = session.GetSnapshot().Revision;
        var asset = Pixel(41, 151, 135);
        var shape = Picture(asset, new(32, 46, 90, 45), "Shared mark");
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetLayoutArtwork(session, design.Layouts[0].Id, [shape]));
        Assert.Same(previous, PowerPointSdk.GetDocument(session));
        Assert.Equal(revision, session.GetSnapshot().Revision);

        var edit = new SetPresentationArtwork(design.Layouts[0].Id, SlideArtworkLayer.Layout, [shape], [asset]);
        var payload = new RemoteApplyRequest(revision, Guid.NewGuid(), [edit]);
        string json = JsonSerializer.Serialize(payload, WorksProtocolJson.Default.RemoteApplyRequest);
        var decoded = JsonSerializer.Deserialize(json, WorksProtocolJson.Default.RemoteApplyRequest)!;
        var request = new ApplyRequest(session.DocumentId, revision, decoded.IdempotencyKey, "test", decoded.Edits);
        var result = session.ApplyCommands(request);
        Assert.True(result.Changed);
        Assert.Equal(result, session.ApplyCommands(request));
        Assert.Equal(shape, Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].InheritedArtwork));
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetLayoutArtwork(session, design.Layouts[0].Id, [], expectedRevision: revision));
        Assert.True(session.Undo());
        Assert.Same(previous, PowerPointSdk.GetDocument(session));
    }

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task NestedMasterAndLayoutGroupsRetainTheirGeometryResourcesAndInheritance(WorksFormat format)
    {
        var pictureAsset = Pixel(39, 83, 167);
        var svg = SlideVisualAsset.ReadSvg("""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><rect width="16" height="16" fill="#1C8F62"/></svg>
            """u8);
        await using var session = PowerPointSdk.Create();
        var design = PowerPointSdk.CreateDesign(session);
        var badge = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(5, 5, 10, 10))
        {
            Design = new(Fill: new("accent1", FromTheme: true)), IsDecorative = true
        };
        var picture = Picture(pictureAsset, new(27, 17, 10, 8), "Logo");
        var nested = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, new(10, 10, 50, 30))
        {
            FlipVertical = true, Group = new("Logo and accent", new(0, 0, 50, 30), [badge, picture])
        };
        var masterGroup = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, new(10, 20, 200, 120), Rotation: 90)
        {
            FlipHorizontal = true, Group = new("Brand lockup", new(0, 0, 100, 60), [nested])
        };
        var vector = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(0, 0, 30, 20))
        {
            Visual = new(SlideVisualKind.Svg, svg.Id)
        };
        var layoutGroup = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, new(410, 34, 120, 60))
        {
            Group = new("Layout mark", new(0, 0, 60, 30), [vector])
        };
        var layout = design.Layouts[0];
        var hiddenMaster = design.Layouts[1] with
        {
            ShowMasterArtwork = false
        };
        PowerPointSdk.SetDesign(session, design with { Layouts = [layout, hiddenMaster] }, layout.Id);
        var original = PowerPointSdk.GetDocument(session);
        var local = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(110, 140, 6, 7), Fill: "#A52F58");
        var visible = original.Slides[0] with { Objects = [local] };
        Apply(session, new SetSlides([visible,
            new Slide(Guid.NewGuid(), null, []) { Design = new(layout.Id, ShowMasterArtwork: false) },
            new Slide(Guid.NewGuid(), null, []) { Design = new(hiddenMaster.Id) }]));

        var missing = PowerPointSdk.GetDocument(session);
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetMasterArtwork(session, design.Masters[0].Id, [masterGroup]));
        Assert.Same(missing, PowerPointSdk.GetDocument(session));
        PowerPointSdk.SetMasterArtwork(session, design.Masters[0].Id, [masterGroup], [pictureAsset]);
        PowerPointSdk.SetLayoutArtwork(session, layout.Id, [layoutGroup], addVisualAssets: [svg]);
        PowerPointSdk.SetLayoutArtwork(session, hiddenMaster.Id, [layoutGroup with { Id = Guid.NewGuid() }]);
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, format);
        file.Position = 0;
        if (format == WorksFormat.Pptx)
        {
            using var native = Pptx.Open(file, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2021).Validate(native).Select(error => error.Description));
            var master = Assert.Single(native.PresentationPart!.SlideMasterParts);
            Assert.Single(master.ImageParts);
            Assert.Single(master.SlideMaster!.Descendants<DocumentFormat.OpenXml.Presentation.Picture>());
            Assert.Equal(2, master.SlideMaster.Descendants<DocumentFormat.OpenXml.Presentation.GroupShape>().Count());
        }
        file.Position = 0;

        await using var opened = await PowerPointSdk.OpenAsync(file, new("grouped-artwork" + DocumentStore.Extension(format)));
        var before = PowerPointSdk.GetDocument(opened);
        var importedGroup = Assert.Single(before.Design!.Masters[0].Artwork);
        Assert.Equal(masterGroup.Id, importedGroup.Id);
        Assert.Equal(masterGroup.Bounds, importedGroup.Bounds);
        Assert.Equal(masterGroup.Rotation, importedGroup.Rotation);
        Assert.True(importedGroup.FlipHorizontal);
        Assert.Equal(masterGroup.Group!.ChildBounds, importedGroup.Group!.ChildBounds);
        var importedNested = Assert.Single(importedGroup.Group.Children);
        Assert.Equal(nested.Id, importedNested.Id);
        Assert.True(importedNested.FlipVertical);
        Assert.Equal([badge.Id, picture.Id], importedNested.Group!.Children.Select(item => item.Id));
        Assert.Equal(pictureAsset.Id, importedNested.Group.Children[1].AssetId);
        Assert.Equal(svg.Id, Assert.Single(before.Design.Layouts[0].Artwork[0].Group!.Children).Visual!.AssetId);

        Assert.Equal([badge.Id, picture.Id, vector.Id], before.Slides[0].InheritedArtwork.Select(item => item.Id));
        var projectedBadge = before.Slides[0].InheritedArtwork[0];
        Assert.Equal(new LogicalBounds(100, 130, 20, 20), projectedBadge.Bounds);
        Assert.Equal(90, projectedBadge.Rotation);
        Assert.True(projectedBadge.FlipHorizontal);
        Assert.True(projectedBadge.FlipVertical);
        Assert.Empty(before.Slides[1].InheritedArtwork);
        Assert.Equal(vector.Id, Assert.Single(before.Slides[2].InheritedArtwork).Id);
        var page = await Render(opened, 1);
        Assert.Equal((36, 118, 88), At(page, 104, 134));
        Assert.Equal((165, 47, 88), At(page, 112, 143));
        Assert.Equal((28, 143, 98), At(page, 415, 40));

        var moved = importedGroup with { Bounds = importedGroup.Bounds with { X = 106 } };
        Assert.True(PowerPointSdk.SetMasterArtwork(opened, design.Masters[0].Id, [moved]).Changed);
        var after = PowerPointSdk.GetDocument(opened);
        Assert.Equal(new LogicalBounds(196, 130, 20, 20), after.Slides[0].InheritedArtwork[0].Bounds);
        Assert.Equal(before.Slides[0].Objects, after.Slides[0].Objects);
        Assert.Same(before.Slides[1], after.Slides[1]);
        Assert.Same(before.Slides[2], after.Slides[2]);
        Assert.Equal((36, 118, 88), At(await Render(opened, 1), 200, 134));
        Assert.True(opened.Undo());
        Assert.Same(before, PowerPointSdk.GetDocument(opened));
        Assert.True(opened.Redo());
        Assert.Same(after, PowerPointSdk.GetDocument(opened));

        PowerPointSdk.SetMasterArtwork(opened, design.Masters[0].Id, []);
        var cleaned = PowerPointSdk.GetDocument(opened);
        Assert.False(cleaned.Assets.ContainsKey(pictureAsset.Id));
        Assert.True(cleaned.VisualAssets.ContainsKey(svg.Id));
    }

    [Fact]
    public async Task OdpMasterGroupsKeepChildrenAndTheirProjectedPlacement()
    {
        await using var session = PowerPointSdk.Create();
        var initial = PowerPointSdk.CreateDesign(session);
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(24, 16, 48, 28), Fill: "#4E58BB");
        var inner = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, new(68, 90, 48, 28))
        {
            Group = new("Inner", shape.Bounds, [shape])
        };
        var parent = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, new(240, 170, 96, 56), Rotation: 90)
        {
            Group = new("Outer", inner.Bounds, [inner])
        };
        var master = initial.Masters[0] with { Placeholders = [], Artwork = [parent] };
        var layout = initial.Layouts[0];
        PowerPointSdk.SetDesign(session, initial with { Masters = [master], Layouts = [layout] }, layout.Id);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, WorksFormat.Odp);
        output.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(output, new("grouped-master.odp"));
        var deck = PowerPointSdk.GetDocument(reopened);
        var outer = Assert.Single(Assert.Single(deck.Design!.Masters).Artwork).Group!;
        Assert.Equal(parent.Group.Name, outer.Name);
        var group = Assert.Single(outer.Children).Group!;
        Assert.Equal(inner.Group.Name, group.Name);
        Assert.Equal("#4E58BB", Assert.Single(group.Children).Fill);
        var drawn = Assert.Single(deck.Slides[0].InheritedArtwork);
        Assert.Equal(new LogicalBounds(240, 170, 96, 56), drawn.Bounds);
        Assert.Equal(90, drawn.Rotation, 5);
        Assert.Equal((78, 88, 187), At(await Render(reopened, 1), 288, 195));
    }

    private static void CheckNativeParts(Stream file)
    {
        using (var native = Pptx.Open(file, false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2021).Validate(native).Select(error => error.Description));
        file.Position = 0;
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        var master = Read(zip, "ppt/slideMasters/slideMaster1.xml");
        var layout = Read(zip, "ppt/slideLayouts/slideLayout1.xml");
        var page = Read(zip, "ppt/slides/slide1.xml");
        XNamespace p = master.Name.Namespace;
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var crop = Assert.Single(Assert.Single(master.Descendants(p + "pic")).Descendants(a + "srcRect"));
        Assert.Equal(10_000, (int)crop.Attribute("l")!);
        Assert.Single(layout.Descendants(p + "pic"));
        var inserted = Assert.Single(page.Descendants(p + "pic"));
        Assert.Empty(inserted.Descendants(a + "xfrm"));
        Assert.Equal("pic", (string?)Assert.Single(inserted.Descendants(p + "ph")).Attribute("type"));
        string rasterTarget = Relationship(Read(zip, "ppt/slideMasters/_rels/slideMaster1.xml.rels"), master.Descendants(a + "blip").Single().Attribute(r + "embed")!.Value);
        Assert.Equal(rasterTarget, Relationship(Read(zip, "ppt/slideLayouts/_rels/slideLayout1.xml.rels"), layout.Descendants(a + "blip").Single().Attribute(r + "embed")!.Value));
        Assert.Equal(rasterTarget, Relationship(Read(zip, "ppt/slides/_rels/slide1.xml.rels"), inserted.Descendants(a + "blip").Single().Attribute(r + "embed")!.Value));
        Assert.Single(zip.Entries, entry => entry.FullName.StartsWith("ppt/media/") && entry.FullName.EndsWith(".png"));
        Assert.Single(zip.Entries, entry => entry.FullName.StartsWith("ppt/media/") && entry.FullName.EndsWith(".svg"));

        static string Relationship(XElement part, string id) => (string)part.Elements().Single(item => (string?)item.Attribute("Id") == id).Attribute("Target")!;
        static XElement Read(ZipArchive zip, string path)
        {
            using var part = zip.GetEntry(path)!.Open();
            return XElement.Load(part);
        }
    }

    private static EditResult Apply(WorksSession session, DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId,
        session.GetSnapshot().Revision, Guid.NewGuid(), "test", [edit]));

    private static RasterAsset Pixel(byte red, byte green, byte blue) => RasterAsset.Read(PngPageWriter.EncodeRgba(1, 1, [red, green, blue, 255]));

    private static SlideObject Picture(RasterAsset asset, LogicalBounds bounds, string description) =>
        new(Guid.NewGuid(), SlideObjectKind.Image, bounds, AssetId: asset.Id, AlternateText: description) { IsDecorative = true };

    private static async Task<DecodedRaster> Render(WorksSession session, int page)
    {
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new(PageNumber: page, Dpi: 72));
        return RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
    }

    private static (int Red, int Green, int Blue) At(DecodedRaster image, int x, int y)
    {
        int offset = (y * image.Width + x) * 4;
        return (image.Pixels[offset], image.Pixels[offset + 1], image.Pixels[offset + 2]);
    }
}
