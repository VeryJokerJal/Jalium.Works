using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;

namespace Jalium.Works.Tests;

public sealed class SlideInspectionTests
{
    [Fact]
    public async Task InspectionUsesRotatedGeometryCroppedImageDpiAndActualRendererFonts()
    {
        var reused = Image(200, 100, SKColors.Blue);
        var unused = Image(4, 2, SKColors.Red);
        var rotated = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(5, 5, 10, 50), Fill: "#126145", Rotation: 90);
        var oversize = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(-2, 20, 1000, 50), Fill: "#126145");
        var image = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(40, 80, 72, 72), AssetId: reused.Id, Crop: new(.25, 0, .25, .5));
        const string missing = "JaliumWorks-Genuinely-Missing-Font-7DA30F";
        var font = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(40, 20, 160, 50), "Inspect fonts")
            { TextBox = new(LatinFont: missing) };
        var visible = new Slide(Guid.NewGuid(), null, [rotated, oversize, image]);
        var hidden = new Slide(Guid.NewGuid(), null, [font], Hidden: true);
        var deck = new PresentationDocument(Guid.NewGuid(), [visible, hidden], 320, 180)
            { Assets = Assets(reused, unused) };
        await using var session = PowerPointSdk.FromDocument(deck);

        var inspected = await PowerPointSdk.InspectAsync(session, minimumImageDpi: 150);
        Assert.Equal(0, inspected.Revision);
        Assert.True(inspected.DiagnosticsComplete);
        Assert.Equal(20, Assert.Single(inspected.Findings, item => item.ObjectId == rotated.Id).ProposedBounds!.X, 7);
        Assert.Null(Assert.Single(inspected.Findings, item => item.ObjectId == oversize.Id).ProposedBounds);
        var resolution = Assert.Single(inspected.Findings, item => item.Kind == SlideInspectionKind.LowImageResolution);
        Assert.Equal(image.Id, resolution.ObjectId);
        Assert.Equal(new SlideImageResolution(100, 50), resolution.Resolution);
        Assert.Equal(unused.Id, Assert.Single(inspected.Findings, item => item.Kind == SlideInspectionKind.UnusedImage).AssetId);
        var diagnostic = Assert.Single(inspected.Findings, item => item.Font?.RequestedFamily == missing);
        Assert.Equal(hidden.Id, diagnostic.SlideId);
        Assert.True(diagnostic.Font!.Issues.HasFlag(FixedPageFontIssue.RequestedFamilyMissing));
    }

    [Fact]
    public async Task CleanupIsSelectedRevisionBoundAtomicAndUndoable()
    {
        var reused = Image(4, 2, SKColors.Blue);
        var unused = Image(4, 2, SKColors.Red);
        var picture = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(-6, 20, 72, 72), AssetId: reused.Id)
            { ClickAction = new(SlideActionKind.External, Address: "https://example.org/") };
        var hiddenId = Guid.NewGuid();
        var jump = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(15, 15, 50, 50))
            { ClickAction = new(SlideActionKind.Slide, hiddenId) };
        var shared = picture with { Id = Guid.NewGuid(), Bounds = new(115, 40, 72, 72), ClickAction = null };
        var deck = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), null, [picture, jump]),
                new Slide(hiddenId, null, [shared], Hidden: true)])
            { Assets = Assets(reused, unused) };
        await using var session = PowerPointSdk.FromDocument(deck);
        await using var other = PowerPointSdk.FromDocument(deck);
        var inspected = await PowerPointSdk.InspectAsync(session);
        var noEdits = inspected.PreviewCleanup(SlideCleanupOperations.None);
        Assert.False(noEdits.CanApply);
        Assert.Throws<InvalidOperationException>(() => PowerPointSdk.ApplyCleanup(session, noEdits, Guid.NewGuid(), "test"));
        var fit = inspected.PreviewCleanup(SlideCleanupOperations.FitObjects);
        Assert.Throws<ArgumentException>(() => PowerPointSdk.ApplyCleanup(other, fit, Guid.NewGuid(), "test"));
        var applied = PowerPointSdk.ApplyCleanup(session, fit, Guid.NewGuid(), "test");
        Assert.Equal(1, applied.Revision);
        var fitted = PowerPointSdk.GetDocument(session);
        Assert.Equal(0, fitted.Slides[0].Objects[0].Bounds.X);
        Assert.Equal(picture.ClickAction, fitted.Slides[0].Objects[0].ClickAction);
        Assert.Equal(2, fitted.Assets.Count);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            PowerPointSdk.ApplyCleanup(session, inspected.PreviewCleanup(SlideCleanupOperations.RemoveExternalActions), Guid.NewGuid(), "test")).Diagnostic.Code);

        var plan = (await PowerPointSdk.InspectAsync(session)).PreviewCleanup(
            SlideCleanupOperations.RemoveExternalActions | SlideCleanupOperations.RemoveUnusedImages);
        Assert.Collection(plan.Changes, item => Assert.Equal(picture.Id, item.ObjectId), item => Assert.Equal(unused.Id, item.AssetId));
        var key = Guid.NewGuid();
        var result = PowerPointSdk.ApplyCleanup(session, plan, key, "test");
        Assert.Same(result, PowerPointSdk.ApplyCleanup(session, plan, key, "test"));
        var cleaned = PowerPointSdk.GetDocument(session);
        Assert.Null(cleaned.Slides[0].Objects[0].ClickAction);
        Assert.Equal(jump.ClickAction, cleaned.Slides[0].Objects[1].ClickAction);
        Assert.Equal(shared, cleaned.Slides[1].Objects[0]);
        Assert.Equal(reused.Id, Assert.Single(cleaned.Assets).Key);

        Assert.True(session.Undo());
        Assert.Same(fitted, PowerPointSdk.GetDocument(session));
        Assert.True(session.Redo());
        Assert.Same(cleaned, PowerPointSdk.GetDocument(session));
    }

    [Fact]
    public async Task SourceMasterCheckLooksAtActualLayoutReferencesAndPreservesTheOriginalPackage()
    {
        await using var author = PowerPointSdk.Create();
        using var native = new MemoryStream();
        await author.SaveCopyAsync(native, Engine.DocumentFormat.Pptx);
        using (var package = new ZipArchive(native, ZipArchiveMode.Update, leaveOpen: true))
        {
            const string presentation = "ppt/presentation.xml", master = "ppt/slideMasters/slideMaster1.xml",
                addedMaster = "ppt/slideMasters/slideMaster2.xml", layout = "ppt/slideLayouts/slideLayout1.xml",
                addedLayout = "ppt/slideLayouts/slideLayout2.xml";
            var deckXml = Read(package, presentation);
            var original = deckXml.Elements().Single(item => item.Name.LocalName == "sldMasterIdLst").Elements().Single();
            var second = new XElement(original);
            second.SetAttributeValue("id", 2_147_483_650L);
            second.Attributes().Single(item => item.Name.Namespace != XNamespace.None).Value = "rIdReviewMaster";
            original.AddAfterSelf(second);
            Write(package, presentation, deckXml);
            AddRelation(package, "ppt/_rels/presentation.xml.rels", "rIdReviewMaster", "slideMaster", "slideMasters/slideMaster2.xml");
            Write(package, addedMaster, Read(package, master));
            Write(package, addedLayout, Read(package, layout));
            CopyRelations(package, "ppt/slideMasters/_rels/slideMaster1.xml.rels", "ppt/slideMasters/_rels/slideMaster2.xml.rels",
                "slideLayout", "../slideLayouts/slideLayout2.xml");
            CopyRelations(package, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", "ppt/slideLayouts/_rels/slideLayout2.xml.rels",
                "slideMaster", "../slideMasters/slideMaster2.xml");
            var types = Read(package, "[Content_Types].xml");
            foreach (var (before, after) in new[] { (master, addedMaster), (layout, addedLayout) })
            {
                var contentType = new XElement(types.Elements().Single(item => (string?)item.Attribute("PartName") == "/" + before));
                contentType.SetAttributeValue("PartName", "/" + after);
                types.Add(contentType);
            }
            Write(package, "[Content_Types].xml", types);
        }
        byte[] bytes = native.ToArray();
        native.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(native, new("masters.pptx"));
        var inspected = await PowerPointSdk.InspectAsync(opened);
        var unused = Assert.Single(inspected.Findings, item => item.Kind == SlideInspectionKind.UnusedSourceMaster);
        Assert.Equal("ppt/slideMasters/slideMaster2.xml", unused.Detail);
        Assert.Equal(SlideCleanupOperations.None, unused.AvailableFix);
        using var copied = new MemoryStream();
        await opened.SaveCopyAsync(copied, Engine.DocumentFormat.Pptx);
        Assert.Equal(bytes, copied.ToArray());
    }

    private static ImmutableDictionary<Guid, RasterAsset> Assets(params RasterAsset[] images) => images.ToImmutableDictionary(item => item.Id);

    private static RasterAsset Image(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return RasterAsset.Read(encoded.ToArray());
    }

    private static XElement Read(ZipArchive package, string part)
    {
        using var input = package.GetEntry(part)!.Open();
        return XElement.Load(input);
    }

    private static void Write(ZipArchive package, string part, XElement xml)
    {
        package.GetEntry(part)?.Delete();
        using var output = package.CreateEntry(part).Open();
        xml.Save(output);
    }

    private static void AddRelation(ZipArchive package, string part, string id, string type, string target)
    {
        var xml = Read(package, part);
        xml.Add(new XElement(xml.Name.Namespace + "Relationship", new XAttribute("Id", id),
            new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/" + type),
            new XAttribute("Target", target)));
        Write(package, part, xml);
    }

    private static void CopyRelations(ZipArchive package, string source, string destination, string type, string target)
    {
        var xml = Read(package, source);
        xml.Elements().Single(item => ((string?)item.Attribute("Type"))!.EndsWith("/" + type, StringComparison.Ordinal))
            .SetAttributeValue("Target", target);
        Write(package, destination, xml);
    }
}
