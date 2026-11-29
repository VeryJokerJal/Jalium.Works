using System.Collections.Immutable;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Drawing = DocumentFormat.OpenXml.Drawing;
using Picture = DocumentFormat.OpenXml.Presentation.Picture;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using PdfReader = UglyToad.PdfPig.PdfDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlidePictureMaskTests
{
    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task PresetGalleryRoundTripsNativeMasksAndNamedAdjustments(WorksFormat format)
    {
        (SlidePictureMask Mask, string Native)[] shapes =
        [
            (SlidePictureMask.Rectangle, "rect"), (SlidePictureMask.Ellipse, "ellipse"),
            (SlidePictureMask.RoundedRectangle, "roundRect"), (SlidePictureMask.SnippedRectangle, "snip1Rect"),
            (SlidePictureMask.Triangle, "triangle"), (SlidePictureMask.RightTriangle, "rtTriangle"),
            (SlidePictureMask.Diamond, "diamond"), (SlidePictureMask.Parallelogram, "parallelogram"),
            (SlidePictureMask.Trapezoid, "trapezoid"), (SlidePictureMask.Pentagon, "pentagon"),
            (SlidePictureMask.Hexagon, "hexagon"), (SlidePictureMask.Octagon, "octagon"),
            (SlidePictureMask.Chevron, "chevron"), (SlidePictureMask.RightArrow, "rightArrow"),
            (SlidePictureMask.FivePointStar, "star5"), (SlidePictureMask.Heart, "heart"),
            (SlidePictureMask.Plus, "plus"), (SlidePictureMask.Donut, "donut")
        ];
        Assert.Equal(Enum.GetValues<SlidePictureMask>(), shapes.Select(shape => shape.Mask));
        var asset = Asset(219, 57, 89);
        var objects = shapes.Select((_, index) => new SlideObject(Guid.NewGuid(), SlideObjectKind.Image,
            new(10 + index % 6 * 54, 15 + index / 6 * 55, 46, 37), AssetId: asset.Id)).ToImmutableArray();
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", objects);
        await using var session = PowerPointSdk.FromDocument(Deck(slide, asset));

        var margins = new ImageCrop(.10, .05, .10, .05);
        for (int i = 0; i < shapes.Length; i++)
            Assert.True(PowerPointSdk.SetPictureCrop(session, slide.Id, objects[i].Id, margins, shapes[i].Mask).Changed);
        int arrowIndex = Array.FindIndex(shapes, shape => shape.Mask == SlidePictureMask.RightArrow);
        var arrow = objects[arrowIndex];
        ImmutableArray<SlidePictureMaskAdjustment> adjusted = [new("adj1", 32_000), new("adj2", 76_500)];
        Assert.True(PowerPointSdk.SetPictureCropWithAdjustments(session, slide.Id, arrow.Id, margins, SlidePictureMask.RightArrow, adjusted).Changed);
        Assert.False(PowerPointSdk.SetPictureCropWithAdjustments(session, slide.Id, arrow.Id, margins, SlidePictureMask.RightArrow,
            adjusted.ToArray().ToImmutableArray()).Changed);
        Assert.Throws<ArgumentException>(() => PowerPointSdk.SetPictureCropWithAdjustments(session, slide.Id, arrow.Id, margins,
            SlidePictureMask.RightArrow, [new("adj2", 50_000), new("adj2", 60_000)]));

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format);
        bytes.Position = 0;
        if (format == WorksFormat.Pptx)
        {
            using var native = Pptx.Open(bytes, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(issue => issue.Description));
            var presets = native.PresentationPart!.SlideParts.Single().Slide!.Descendants<Picture>()
                .Select(picture => picture.ShapeProperties!.GetFirstChild<Drawing.PresetGeometry>()!).ToArray();
            Assert.Equal(shapes.Select(shape => shape.Native), presets.Select(preset => preset.GetAttribute("prst", "").Value));
            Assert.Equal(new[] { "val 32000", "val 76500" },
                presets[arrowIndex].Descendants<Drawing.ShapeGuide>().Select(guide => guide.Formula!.Value));
        }
        bytes.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(bytes, new("masks" + DocumentStore.Extension(format)));
        Assert.Empty(opened.Compatibility);
        var reopened = PowerPointSdk.GetDocument(opened);
        Assert.Equal(shapes.Select(shape => shape.Mask), reopened.Slides[0].Objects.Select(item => item.PictureMask));
        Assert.All(reopened.Slides[0].Objects, image => Assert.Equal(margins, image.Crop));
        Assert.True(adjusted.AsSpan().SequenceEqual(reopened.Slides[0].Objects[arrowIndex].PictureMaskAdjustments.AsSpan()));
        Assert.Equal(asset.Bytes.AsSpan().ToArray(), Assert.Single(reopened.Assets.Values).Bytes.AsSpan().ToArray());

        var replacement = Asset(45, 135, 95);
        PowerPointSdk.ReplacePicture(opened, slide.Id, arrow.Id, replacement);
        var replaced = PowerPointSdk.GetDocument(opened).Slides[0].Objects[arrowIndex];
        Assert.Equal(reopened.Slides[0].Objects[arrowIndex] with { AssetId = replacement.Id }, replaced);
        Assert.True(PowerPointSdk.SetPictureCrop(opened, slide.Id, arrow.Id, null, SlidePictureMask.Rectangle).Changed);
        var reset = PowerPointSdk.GetDocument(opened).Slides[0].Objects[arrowIndex];
        Assert.True(reset.PictureMaskAdjustments.IsDefaultOrEmpty);
        Assert.Null(reset.Crop);
        Assert.InRange(Math.Abs(reset.Bounds.Width - arrow.Bounds.Width), 0, .00015);
        Assert.InRange(Math.Abs(reset.Bounds.Height - arrow.Bounds.Height), 0, .00015);
        Assert.True(opened.Undo());
        Assert.Equal(replaced, PowerPointSdk.GetDocument(opened).Slides[0].Objects[arrowIndex]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task HolesAndReflectedAsymmetricMasksClipBothRenderingPaths(bool svg, bool withTable)
    {
        var asset = Asset(219, 57, 89);
        var ring = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(20, 18, 144, 96),
            AssetId: asset.Id, Rotation: 17) { PictureMask = SlidePictureMask.Donut, FlipHorizontal = true };
        var arrow = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(184, 27, 148, 101),
            AssetId: asset.Id, Rotation: -20)
        {
            PictureMask = SlidePictureMask.RightArrow,
            FlipHorizontal = true,
            PictureMaskAdjustments = [new("adj1", 50_000), new("adj2", 40_000)]
        };
        var objects = ImmutableArray.Create(ring, arrow);
        if (withTable)
            objects = objects.Add(new(Guid.NewGuid(), SlideObjectKind.Table, new(30, 185, 70, 32))
            { Table = SlideTable.Create(1, 1, 70, 32) });
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", objects);
        await using var session = PowerPointSdk.FromDocument(Deck(slide, asset));
        if (svg)
        {
            var vector = SlideVisualAsset.ReadSvg("""
                <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 144 100" preserveAspectRatio="none">
                  <rect width="144" height="100" fill="#DB3959"/>
                </svg>
                """u8);
            PowerPointSdk.ReplacePicture(session, slide.Id, ring.Id, vector);
            PowerPointSdk.ReplacePicture(session, slide.Id, arrow.Id, vector);
        }
        PowerPointSdk.SetPictureOpacity(session, slide.Id, ring.Id, .6);
        PowerPointSdk.SetPictureOpacity(session, slide.Id, arrow.Id, .6);

        var circleFrame = new SlideTransformFrame(ring.Bounds, ring.Rotation);
        var arrowFrame = new SlideTransformFrame(arrow.Bounds, arrow.Rotation);
        var center = circleFrame.Point(0, 0);
        var leftRing = circleFrame.Point(-62, 0);
        var rightRing = circleFrame.Point(62, 0);
        // The flipped arrow has its head on the left. This point is above its shaft.
        var arrowHead = arrowFrame.Point(-38, -31);
        var arrowCut = arrowFrame.Point(38, -31);
        Assert.Null(PowerPointSdk.HitTestObject(session, slide.Id, center.X, center.Y));
        Assert.Equal(ring.Id, PowerPointSdk.HitTestObject(session, slide.Id, leftRing.X, leftRing.Y)?.ObjectId);
        Assert.Equal(ring.Id, PowerPointSdk.HitTestObject(session, slide.Id, rightRing.X, rightRing.Y)?.ObjectId);
        Assert.Equal(arrow.Id, PowerPointSdk.HitTestObject(session, slide.Id, arrowHead.X, arrowHead.Y)?.ObjectId);
        Assert.Null(PowerPointSdk.HitTestObject(session, slide.Id, arrowCut.X, arrowCut.Y));

        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new(Dpi: 144, Background: PngBackground.Transparent));
        var pixels = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.Equal(0, At(center.X, center.Y, 3));
        Assert.Equal(153, At(leftRing.X, leftRing.Y, 3));
        Assert.Equal(153, At(rightRing.X, rightRing.Y, 3));
        Assert.Equal(219, At(rightRing.X, rightRing.Y, 0));
        Assert.Equal(153, At(arrowHead.X, arrowHead.Y, 3));
        Assert.Equal(0, At(arrowCut.X, arrowCut.Y, 3));

        using var pdf = new MemoryStream();
        await session.ExportWithEnvironmentAsync(pdf, "Picture masks", FixedPageSettings.Capture());
        using var read = PdfReader.Open(pdf.ToArray());
        var page = read.GetPage(1);
        var operations = page.Operations.Select(operation => operation.Operator).ToArray();
        Assert.True(operations.Count(operation => operation == "c") >= 8);
        Assert.True(operations.Count(operation => operation == "W") >= 4);
        if (svg) Assert.Empty(page.GetImages());
        else Assert.Equal(2, page.GetImages().Count());

        byte At(double x, double y, int channel) => pixels.Pixels[((int)(y * 2) * pixels.Width + (int)(x * 2)) * 4 + channel];
    }

    private static PresentationDocument Deck(Slide slide, RasterAsset asset) =>
        new(Guid.NewGuid(), [slide], 360, 240)
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset)
        };

    private static RasterAsset Asset(byte red, byte green, byte blue) =>
        RasterAsset.Read(PngPageWriter.EncodeRgba(1, 1, [red, green, blue, 255]));
}
