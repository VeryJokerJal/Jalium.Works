using System.Collections.Immutable;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Drawing = DocumentFormat.OpenXml.Drawing;
using NativePicture = DocumentFormat.OpenXml.Presentation.Picture;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using PdfReader = UglyToad.PdfPig.PdfDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class SlidePictureTests
{
    [Fact]
    public async Task CropGripKeepsTheOppositeEdgeOfARotatedFlippedPictureAndRestoresTheSource()
    {
        var asset = Pixel(218, 50, 60);
        var picture = Picture(asset) with { Rotation = 90, FlipHorizontal = true };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [picture]);
        var deck = Deck(slide, asset);
        await using var session = PowerPointSdk.FromDocument(deck);

        var crop = new SlidePictureCrop(picture);
        var preview = crop.Drag(picture, SlideResizeHandle.Right, 0, -40);
        Assert.Equal(.2, preview.Crop!.Left, 9);
        Assert.Equal(0, preview.Crop.Right, 9);
        Bounds(new(120, 40, 160, 120), preview.Bounds);
        var before = new SlideTransformFrame(picture.Bounds, picture.Rotation).Handle(-1, 0);
        var after = new SlideTransformFrame(preview.Bounds, preview.Rotation).Handle(-1, 0);
        Assert.Equal(before.X, after.X, 9);
        Assert.Equal(before.Y, after.Y, 9);
        Assert.Equal(0, session.GetSnapshot().Revision);

        PowerPointSdk.SetPictureCrop(session, slide.Id, picture.Id, preview.Crop, expectedRevision: 0);
        var edited = Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].Objects);
        Bounds(preview.Bounds, edited.Bounds);
        Assert.Same(asset, PowerPointSdk.GetDocument(session).Assets[asset.Id]);
        Assert.True(session.Undo());
        Assert.False(session.Undo());
        Assert.True(session.Redo());
        Assert.Throws<ArgumentException>(() => PowerPointSdk.SetPictureCrop(session, slide.Id, picture.Id,
            new ImageCrop(.7, 0, .3, 0)));
        PowerPointSdk.SetPictureCrop(session, slide.Id, picture.Id, null);
        var restored = Assert.Single(PowerPointSdk.GetDocument(session).Slides[0].Objects);
        Assert.Null(restored.Crop);
        Bounds(picture.Bounds, restored.Bounds);
    }

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task PictureCropAndReplacementPreserveGroupMembersAndNativeGeometry(WorksFormat format)
    {
        var original = Pixel(200, 25, 48);
        var replacement = Pixel(38, 102, 181);
        var picture = Picture(original) with { Rotation = 25, FlipVertical = true, IsDecorative = true };
        var second = Picture(original) with { Bounds = new(280, 40, 50, 45) };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [picture, second]);
        await using var session = PowerPointSdk.FromDocument(Deck(slide, original));
        var groupId = Guid.NewGuid();
        PowerPointSdk.GroupObjects(session, slide.Id, groupId, [picture.Id, second.Id], "照片");
        var crop = new ImageCrop(.25, .10, .15, .125);
        PowerPointSdk.SetPictureCrop(session, slide.Id, picture.Id, crop, SlidePictureMask.Ellipse);
        Assert.True(PowerPointSdk.SetPictureOpacity(session, slide.Id, picture.Id, .62731).Changed);
        Assert.False(PowerPointSdk.SetPictureOpacity(session, slide.Id, picture.Id, .62731).Changed);
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerPointSdk.SetPictureOpacity(session, slide.Id, picture.Id, double.NaN));
        var framed = PowerPointSdk.GetDocument(session).Slides[0].Objects[0].Group!.Children[0];
        Assert.True(PowerPointSdk.ReplacePicture(session, slide.Id, picture.Id, replacement).Changed);
        var replaced = PowerPointSdk.GetDocument(session);
        Assert.Equal(framed with { AssetId = replacement.Id }, replaced.Slides[0].Objects[0].Group!.Children[0]);
        Assert.Same(original, replaced.Assets[original.Id]);
        var sameFile = RasterAsset.Read(replacement.Bytes.AsSpan());
        Assert.False(PowerPointSdk.ReplacePicture(session, slide.Id, picture.Id, sameFile).Changed);
        Assert.True(session.Undo());
        Assert.Equal(framed, PowerPointSdk.GetDocument(session).Slides[0].Objects[0].Group!.Children[0]);
        Assert.True(session.Redo());

        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        stream.Position = 0;
        if (format == WorksFormat.Pptx)
        {
            using var native = Pptx.Open(stream, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(item => item.Description));
            var shape = native.PresentationPart!.SlideParts.Single().Slide!.Descendants<NativePicture>().First();
            Assert.Equal(Drawing.ShapeTypeValues.Ellipse, shape.ShapeProperties!.GetFirstChild<Drawing.PresetGeometry>()!.Preset!.Value);
            Assert.Equal(62731, shape.Descendants<Drawing.AlphaModulationFixed>().Single().Amount!.Value);
        }
        stream.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(stream, new("pictures" + DocumentStore.Extension(format)));
        var saved = PowerPointSdk.GetDocument(opened);
        var group = Assert.Single(saved.Slides[0].Objects);
        var item = group.Group!.Children[0];
        Assert.Equal(groupId, group.Id);
        Assert.Equal(picture.Id, item.Id);
        Assert.Equal(crop, item.Crop);
        Assert.Equal(SlidePictureMask.Ellipse, item.PictureMask);
        Assert.Equal(.62731, item.PictureOpacity);
        Assert.Equal(25, item.Rotation);
        Assert.True(item.FlipVertical);
        Assert.Equal(picture.AlternateText, item.AlternateText);
        Assert.Equal(replacement.Id, item.AssetId);
        Assert.True(saved.Assets[replacement.Id].Bytes.AsSpan().SequenceEqual(replacement.Bytes.AsSpan()));
        Assert.True(saved.Assets[original.Id].Bytes.AsSpan().SequenceEqual(original.Bytes.AsSpan()));
        Assert.Equal(second.Id, group.Group.Children[1].Id);
        // PPTX serializes positions and extents to integral English Metric Units.
        Bounds(framed.Bounds, item.Bounds, format == WorksFormat.Pptx ? .5 / 12_700 + 1e-9 : 1e-9);
        Assert.True(PowerPointSdk.SetPictureOpacity(opened, slide.Id, item.Id, 1).Changed);
        Assert.Null(PowerPointSdk.GetDocument(opened).Slides[0].Objects[0].Group!.Children[0].PictureOpacity);
        Assert.True(opened.Undo());
        Assert.Equal(.62731, PowerPointSdk.GetDocument(opened).Slides[0].Objects[0].Group!.Children[0].PictureOpacity);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RotatedEllipseClipsTheSourceInPngPdfAndObjectHitTesting(bool vector, bool withTable)
    {
        var asset = Pixel(219, 57, 89);
        var picture = Picture(asset) with { Rotation = 32, Bounds = new(82, 48, 154, 104) };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", withTable
            ? [picture, new(Guid.NewGuid(), SlideObjectKind.Table, new(270, 32, 70, 40)) { Table = SlideTable.Create(1, 1, 70, 40) }]
            : [picture]);
        await using var session = PowerPointSdk.FromDocument(Deck(slide, asset));
        if (vector)
        {
            var source = SlideVisualAsset.ReadSvg("""
                <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 16"><rect width="24" height="16" fill="#DB3959"/></svg>
                """u8);
            PowerPointSdk.ReplacePicture(session, slide.Id, picture.Id, source);
        }
        PowerPointSdk.SetPictureCrop(session, slide.Id, picture.Id, new(.10, .05, .10, .05), SlidePictureMask.Ellipse);
        var edited = PowerPointSdk.GetDocument(session).Slides[0].Objects[0];
        var frame = new SlideTransformFrame(edited.Bounds, edited.Rotation);
        var corner = frame.Point(-edited.Bounds.Width * .44, -edited.Bounds.Height * .44);
        Assert.Null(PowerPointSdk.HitTestObject(session, slide.Id, corner.X, corner.Y));
        Assert.Equal(picture.Id, PowerPointSdk.HitTestObject(session, slide.Id, frame.CenterX, frame.CenterY)?.ObjectId);

        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new(Dpi: 72, Background: PngBackground.Transparent));
        var pixels = RasterAssetDecoder.Decode(RasterAsset.Read(png.ToArray()));
        Assert.Equal(0, At(corner.X, corner.Y, 3));
        Assert.Equal(219, At(frame.CenterX, frame.CenterY, 0));
        Assert.Equal(255, At(frame.CenterX, frame.CenterY, 3));

        using var pdf = new MemoryStream();
        await session.ExportWithEnvironmentAsync(pdf, "Picture", FixedPageSettings.Capture());
        using var read = PdfReader.Open(pdf.ToArray());
        var operations = read.GetPage(1).Operations.Select(operation => operation.Operator).ToArray();
        Assert.Contains("c", operations);
        Assert.Contains("W", operations);
        if (!vector) Assert.Single(read.GetPage(1).GetImages());

        byte At(double x, double y, int channel) => pixels.Pixels[((int)y * pixels.Width + (int)x) * 4 + channel];
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PictureOpacityCompositesSourceAlphaOnceAndPreservesSvgPaths(bool vector, bool withTable)
    {
        var asset = RasterAsset.Read(PngPageWriter.EncodeRgba(1, 1, [200, 25, 40, 128]));
        var picture = Picture(asset);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", withTable
            ? [picture, new(Guid.NewGuid(), SlideObjectKind.Table, new(24, 190, 80, 32)) { Table = SlideTable.Create(1, 1, 80, 32) }]
            : [picture]);
        await using var session = PowerPointSdk.FromDocument(Deck(slide, asset));
        if (vector)
        {
            var source = SlideVisualAsset.ReadSvg("""
                <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 120">
                  <rect width="155" height="120" fill="#C81928"/>
                  <rect x="60" width="140" height="120" fill="#2F9450"/>
                </svg>
                """u8);
            PowerPointSdk.ReplacePicture(session, slide.Id, picture.Id, source);
        }
        PowerPointSdk.SetPictureCrop(session, slide.Id, picture.Id, null, SlidePictureMask.Ellipse);
        PowerPointSdk.SetPictureOpacity(session, slide.Id, picture.Id, .5);

        var pixels = await Render();
        Assert.Equal(0, ReadPixel(pixels, 105, 65, 3));
        Assert.Equal(vector ? 128 : 64, ReadPixel(pixels, 140, 120, 3));
        Assert.Equal(vector ? 128 : 64, ReadPixel(pixels, 198, 120, 3));
        Assert.Equal(vector ? 128 : 64, ReadPixel(pixels, 274, 120, 3));
        Assert.Equal(200, ReadPixel(pixels, 140, 120, 0));
        Assert.Equal(vector ? 47 : 200, ReadPixel(pixels, 198, 120, 0));

        using var pdf = new MemoryStream();
        await session.ExportWithEnvironmentAsync(pdf, "Picture opacity", FixedPageSettings.Capture());
        var syntax = Encoding.Latin1.GetString(pdf.ToArray());
        Assert.Contains($"/ca {NativePdfSyntax.Number(128 / 255d)}", syntax);
        if (vector)
        {
            Assert.Contains("/Group << /S /Transparency /I true /CS /DeviceRGB >>", syntax);
            using var read = PdfReader.Open(pdf.ToArray());
            Assert.Empty(read.GetPage(1).GetImages());
        }
        else Assert.Contains("/SMask ", syntax);

        PowerPointSdk.SetPictureOpacity(session, slide.Id, picture.Id, 0);
        Assert.Equal(0, ReadPixel(await Render(), 198, 120, 3));
        Assert.Equal(picture.Id, PowerPointSdk.HitTestObject(session, slide.Id, 198, 120)?.ObjectId);

        async Task<DecodedRaster> Render()
        {
            using var stream = new MemoryStream();
            await session.RenderPagePngAsync(stream, new(Dpi: 72, Background: PngBackground.Transparent));
            return RasterAssetDecoder.Decode(RasterAsset.Read(stream.ToArray()));
        }

        static byte ReadPixel(DecodedRaster pixels, int x, int y, int channel) => pixels.Pixels[(y * pixels.Width + x) * 4 + channel];
    }

    private static PresentationDocument Deck(Slide slide, RasterAsset asset) =>
        new(Guid.NewGuid(), [slide], 360, 240)
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset)
        };

    private static SlideObject Picture(RasterAsset asset) =>
        new(Guid.NewGuid(), SlideObjectKind.Image, new(100, 60, 200, 120), AssetId: asset.Id, AlternateText: "项目照片");

    private static RasterAsset Pixel(byte red, byte green, byte blue) =>
        RasterAsset.Read(PngPageWriter.EncodeRgba(1, 1, [red, green, blue, 255]));

    private static void Bounds(LogicalBounds expected, LogicalBounds actual, double tolerance = 1e-9)
    {
        Assert.InRange(Math.Abs(expected.X - actual.X), 0, tolerance);
        Assert.InRange(Math.Abs(expected.Y - actual.Y), 0, tolerance);
        Assert.InRange(Math.Abs(expected.Width - actual.Width), 0, tolerance);
        Assert.InRange(Math.Abs(expected.Height - actual.Height), 0, tolerance);
    }
}
