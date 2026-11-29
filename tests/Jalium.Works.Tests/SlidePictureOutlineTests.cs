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

public sealed class SlidePictureOutlineTests
{
    private static SlidePicturePath Outline => new(1000, 1000,
    [
        new(SlidePicturePathCommand.MoveTo, new(80, 90)),
        new(SlidePicturePathCommand.LineTo, new(700, 90)),
        new(SlidePicturePathCommand.CubicBezierTo, new(980, 360), new(940, 80), new(1000, 145)),
        new(SlidePicturePathCommand.LineTo, new(970, 820)),
        new(SlidePicturePathCommand.QuadraticBezierTo, new(630, 970), new(955, 957)),
        new(SlidePicturePathCommand.LineTo, new(190, 930)),
        new(SlidePicturePathCommand.LineTo, new(50, 560)),
        new(SlidePicturePathCommand.Close),
        new(SlidePicturePathCommand.MoveTo, new(320, 320)),
        new(SlidePicturePathCommand.LineTo, new(320, 660)),
        new(SlidePicturePathCommand.LineTo, new(650, 660)),
        new(SlidePicturePathCommand.LineTo, new(650, 320)),
        new(SlidePicturePathCommand.Close)
    ]);

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task CustomOutlineRoundTripsItsCoordinatesAndPreservesCropOnReplaceAndUndo(WorksFormat format)
    {
        var asset = Asset(219);
        var image = PictureObject(asset);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [image]);
        await using var session = PowerPointSdk.FromDocument(Deck(slide, asset));
        var crop = new ImageCrop(.12, .05, .18, .1);
        var outline = Outline;
        Assert.True(PowerPointSdk.SetPictureCropWithOutline(session, slide.Id, image.Id, crop, outline).Changed);
        Assert.False(PowerPointSdk.SetPictureCropWithOutline(session, slide.Id, image.Id, crop, Outline).Changed);
        Assert.False(PowerPointSdk.SetPictureCrop(session, slide.Id, image.Id, crop).Changed);

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, format);
        bytes.Position = 0;
        if (format == WorksFormat.Pptx)
        {
            using var native = Pptx.Open(bytes, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(issue => issue.Description));
            var properties = native.PresentationPart!.SlideParts.Single().Slide!.Descendants<Picture>().Single().ShapeProperties!;
            Assert.Null(properties.GetFirstChild<Drawing.PresetGeometry>());
            var path = properties.Descendants<Drawing.Path>().Single();
            Assert.Equal(1000L, path.Width!.Value);
            Assert.Equal(1000L, path.Height!.Value);
            Assert.Equal(2, path.Elements<Drawing.CloseShapePath>().Count());
            Assert.Equal("940", path.Descendants<Drawing.CubicBezierCurveTo>().Single().Descendants<Drawing.Point>().First().X!.Value);
            Assert.Single(path.Descendants<Drawing.QuadraticBezierCurveTo>());
        }

        bytes.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(bytes, new("outline" + DocumentStore.Extension(format)));
        Assert.Empty(opened.Compatibility);
        var original = Current();
        Assert.Equal(crop, original.Crop);
        Assert.True(outline.SameAs(Assert.IsType<SlidePicturePath>(original.PictureOutline)));
        var replacement = Asset(60);
        Assert.True(PowerPointSdk.ReplacePicture(opened, slide.Id, image.Id, replacement).Changed);
        Assert.Equal(original with { AssetId = replacement.Id }, Current());
        Assert.True(PowerPointSdk.SetPictureCrop(opened, slide.Id, image.Id, null, SlidePictureMask.Rectangle).Changed);
        Assert.Null(Current().PictureOutline);
        Assert.Null(Current().Crop);
        Assert.InRange(Math.Abs(Current().Bounds.Width - image.Bounds.Width), 0, .00015);
        Assert.True(opened.Undo());
        Assert.Equal(original with { AssetId = replacement.Id }, Current());

        SlideObject Current() => PowerPointSdk.GetDocument(opened).Slides[0].Objects[0];
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PictureOutlineClipsTheRotatedImageAndItsHitTargets(bool withTable, bool svg)
    {
        var asset = Asset(219);
        var image = PictureObject(asset) with { PictureOutline = Outline, PictureOpacity = .6 };
        var objects = ImmutableArray.Create(image);
        if (withTable) objects = objects.Add(new(Guid.NewGuid(), SlideObjectKind.Table, new(20, 195, 60, 28))
        { Table = SlideTable.Create(1, 1, 60, 28) });
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", objects);
        await using var session = PowerPointSdk.FromDocument(Deck(slide, asset));
        if (svg)
            PowerPointSdk.ReplacePicture(session, slide.Id, image.Id, SlideVisualAsset.ReadSvg("""
                <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100" preserveAspectRatio="none">
                  <rect width="100" height="100" fill="#DB3959" />
                </svg>
                """u8));

        var filled = Project(.2, .36);
        var hole = Project(.48, .5);
        var outside = Project(.11, .04);
        Assert.Equal(image.Id, PowerPointSdk.HitTestObject(session, slide.Id, filled.X, filled.Y)?.ObjectId);
        Assert.Null(PowerPointSdk.HitTestObject(session, slide.Id, hole.X, hole.Y));
        Assert.Null(PowerPointSdk.HitTestObject(session, slide.Id, outside.X, outside.Y));

        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new(Dpi: 144, Background: PngBackground.Transparent));
        var pixels = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.Equal(153, Alpha(filled));
        Assert.Equal(0, Alpha(hole));
        Assert.Equal(0, Alpha(outside));

        using var pdf = new MemoryStream();
        await session.ExportWithEnvironmentAsync(pdf, "Picture outline", FixedPageSettings.Capture());
        using var read = PdfReader.Open(pdf.ToArray());
        var page = read.GetPage(1);
        Assert.True(page.Operations.Count(operation => operation.Operator == "c") >= 2);
        Assert.True(page.Operations.Count(operation => operation.Operator == "W") >= 2);
        if (svg) Assert.Empty(page.GetImages());
        else Assert.Single(page.GetImages());

        (double X, double Y) Project(double x, double y) => new SlideTransformFrame(image.Bounds, image.Rotation)
            .Point((.5 - x) * image.Bounds.Width, (y - .5) * image.Bounds.Height);
        byte Alpha((double X, double Y) point) => pixels.Pixels[((int)(point.Y * 2) * pixels.Width + (int)(point.X * 2)) * 4 + 3];
    }

    [Fact]
    public async Task UnsupportedNativePathIsReportedAndInvalidOutlineEditsAreAtomic()
    {
        var asset = Asset(219);
        var image = PictureObject(asset) with { PictureOutline = Outline };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [image]);
        await using var session = PowerPointSdk.FromDocument(Deck(slide, asset));
        var invalid = Outline with { Segments = Outline.Segments.RemoveAt(Outline.Segments.Length - 1) };
        Assert.Throws<ArgumentException>(() => PowerPointSdk.SetPictureCropWithOutline(session, slide.Id, image.Id, null, invalid));
        Assert.Equal(image, PowerPointSdk.GetDocument(session).Slides[0].Objects[0]);
        Assert.Throws<ArgumentException>(() => SlidePicturePath.Polygon(100, 100, [new(0, 0), new(40, 40), new(80, 80)]));

        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, WorksFormat.Pptx);
        bytes.Position = 0;
        using (var native = Pptx.Open(bytes, true))
        {
            var content = native.PresentationPart!.SlideParts.Single().Slide!;
            var path = content.Descendants<Drawing.Path>().Single();
            path.Fill = Drawing.PathFillModeValues.None;
            content.Save();
        }
        bytes.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(bytes, new("no-fill.pptx"));
        Assert.Contains(opened.Compatibility, item => item.Code == "PPT-IMAGE-STYLE");
        Assert.Null(PowerPointSdk.GetDocument(opened).Slides[0].Objects[0].PictureOutline);
    }

    private static SlideObject PictureObject(RasterAsset asset) => new(Guid.NewGuid(), SlideObjectKind.Image, new(54, 30, 210, 130),
        Rotation: 17, AssetId: asset.Id) { FlipHorizontal = true };

    private static PresentationDocument Deck(Slide slide, RasterAsset asset) => new(Guid.NewGuid(), [slide], 360, 240)
    { Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset) };

    private static RasterAsset Asset(byte red) => RasterAsset.Read(PngPageWriter.EncodeRgba(1, 1, [red, 57, 89, 255]));
}
