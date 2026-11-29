using System.Collections.Immutable;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;
using NativePresentation = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PictureCompressionTests
{
    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task CompressedCopyIsSmallerAndEditableCopyKeepsTheExactOriginal(WorksFormat format)
    {
        var original = TransparentPng();
        var picture = Picture(original) with
        {
            Crop = new(0, 0, .25, 0), PictureMask = SlidePictureMask.Ellipse,
            PictureOpacity = .65, Rotation = 16, FlipHorizontal = true
        };
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", [picture]);
        await using var session = PowerPointSdk.FromDocument(Create(slide, original));
        using var before = new MemoryStream();
        await session.SaveCopyAsync(before, format);

        var plan = PowerPointSdk.PreviewPictureCompression(session, slide.Id, picture.Id, 96);
        Assert.True(plan.CanApply);
        Assert.Equal(192, plan.AfterWidth);
        Assert.Equal(128, plan.AfterHeight);
        Assert.True(plan.AfterBytes < plan.BeforeBytes);
        Assert.True(PowerPointSdk.ApplyPictureCompression(session, plan).Changed);
        var compressed = Current(session);
        Assert.Equal(picture with { AssetId = compressed.AssetId, OriginalPictureAssetId = original.Id }, compressed);
        var deck = PowerPointSdk.GetDocument(session);
        var optimized = deck.Assets[compressed.AssetId!.Value];
        Assert.Equal((192, 128), (optimized.PixelWidth, optimized.PixelHeight));
        var decoded = RasterAssetDecoder.Decode(optimized);
        // Four source samples consist of two transparent red pixels and two opaque blue ones.
        Assert.Equal(new byte[] { 0, 40, 215, 128 }, decoded.Pixels[..4]);
        Assert.True(session.Undo());
        Assert.Equal(picture, Current(session));
        Assert.True(session.Redo());
        Assert.Equal(compressed, Current(session));

        using var editable = new MemoryStream();
        await session.SaveCopyAsync(editable, format);
        editable.Position = 0;
        if (format == WorksFormat.Pptx)
        {
            using var native = NativePresentation.Open(editable, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(item => item.Description));
        }
        editable.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(editable, new("editable" + DocumentStore.Extension(format)));
        Assert.Empty(reopened.Compatibility);
        var reopenedDeck = PowerPointSdk.GetDocument(reopened);
        Assert.Equal(original.Bytes.ToArray(), reopenedDeck.Assets[original.Id].Bytes.ToArray());
        Assert.Equal(original.Id, Current(reopened).OriginalPictureAssetId);
        Assert.True(PowerPointSdk.RestorePictureSource(reopened, slide.Id, picture.Id).Changed);
        Assert.Equal(original.Id, Current(reopened).AssetId);
        Assert.Null(Current(reopened).OriginalPictureAssetId);
        Assert.Equal(picture.Crop, Current(reopened).Crop);
        Assert.DoesNotContain(optimized.Id, PowerPointSdk.GetDocument(reopened).Assets.Keys);

        long revision = session.GetSnapshot().Revision;
        using var compact = new MemoryStream();
        var receipt = await PowerPointSdk.SaveCompactCopyAsync(session, compact, format, revision);
        Assert.Equal(revision, receipt.Revision);
        Assert.Equal(compact.Length, receipt.ByteLength);
        Assert.True(compact.Length < before.Length);
        Assert.True(compact.Length < editable.Length);
        Assert.Same(deck, PowerPointSdk.GetDocument(session));
        compact.Position = 0;
        await using var shared = await PowerPointSdk.OpenAsync(compact, new("compact" + DocumentStore.Extension(format)));
        Assert.Null(Current(shared).OriginalPictureAssetId);
        Assert.DoesNotContain(original.Id, PowerPointSdk.GetDocument(shared).Assets.Keys);
        Assert.Equal(optimized.Id, Current(shared).AssetId);
        Assert.Equal(picture.Crop, Current(shared).Crop);
        Assert.Equal(picture.PictureOpacity, Current(shared).PictureOpacity);
    }

    [Fact]
    public async Task JpegCompressionUsesProjectedGroupBoundsAndProducesAnIndependentDecodableFile()
    {
        using var bitmap = new SKBitmap(517, 353);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint
            {
                Shader = SKShader.CreateLinearGradient(new(0, 0), new(bitmap.Width, bitmap.Height),
                    [new SKColor(36, 75, 180), new SKColor(244, 160, 104)], null, SKShaderTileMode.Clamp)
            };
            canvas.DrawRect(new(0, 0, bitmap.Width, bitmap.Height), paint);
        }
        using var source = bitmap.Encode(SKEncodedImageFormat.Jpeg, 100);
        var original = RasterAsset.Read(source.ToArray());
        var picture = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(20, 30, 72, 36), AssetId: original.Id);
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(20, 30, 72, 36));
        var slide = new Slide(Guid.NewGuid(), null, [picture, shape]);
        await using var session = PowerPointSdk.FromDocument(Create(slide, original));
        var id = Guid.NewGuid();
        PowerPointSdk.GroupObjects(session, slide.Id, id, [picture.Id, shape.Id], "图片和图形");
        PowerPointSdk.SetGroupGeometry(session, slide.Id, id, new(20, 30, 144, 72), rotation: 0);

        var plan = PowerPointSdk.PreviewPictureCompression(session, slide.Id, picture.Id, 96);
        Assert.Equal(192, plan.AfterWidth);
        Assert.Equal(132, plan.AfterHeight);
        Assert.True(plan.CanApply);
        Assert.True(PowerPointSdk.ApplyPictureCompression(session, plan).Changed);
        var deck = PowerPointSdk.GetDocument(session);
        var child = deck.Slides[0].Objects[0].Group!.Children[0];
        Assert.Equal(original.Id, child.OriginalPictureAssetId);
        var asset = deck.Assets[child.AssetId!.Value];
        Assert.Equal(RasterFormat.Jpeg, asset.Format);
        Assert.True(asset.Bytes.Length < original.Bytes.Length);
        Assert.True(RasterAssetDecoder.TryGetJpegColorTransform(asset, out int transform));
        Assert.Equal(1, transform);
        using var independent = SKBitmap.Decode(asset.Bytes.ToArray());
        Assert.NotNull(independent);
        Assert.Equal((192, 132), (independent.Width, independent.Height));
        var expected = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
        var actual = independent.GetPixel(independent.Width / 2, independent.Height / 2);
        Assert.InRange(Math.Abs(expected.Red - actual.Red), 0, 7);
        Assert.InRange(Math.Abs(expected.Green - actual.Green), 0, 7);
        Assert.InRange(Math.Abs(expected.Blue - actual.Blue), 0, 7);
    }

    [Fact]
    public async Task PreviewRevisionAndSharedAssetReferencesArePreserved()
    {
        var original = TransparentPng();
        var picture = Picture(original);
        var duplicate = picture with { Id = Guid.NewGuid() };
        var slide = new Slide(Guid.NewGuid(), null, [picture, duplicate]);
        await using var session = PowerPointSdk.FromDocument(Create(slide, original));
        var stale = PowerPointSdk.PreviewPictureCompression(session, slide.Id, picture.Id, 96);
        PowerPointSdk.SetPictureOpacity(session, slide.Id, picture.Id, .8);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            PowerPointSdk.ApplyPictureCompression(session, stale)).Diagnostic.Code);
        var plan = PowerPointSdk.PreviewPictureCompression(session, slide.Id, picture.Id, 96);
        PowerPointSdk.ApplyPictureCompression(session, plan);

        using var copy = new MemoryStream();
        await PowerPointSdk.SaveCompactCopyAsync(session, copy, WorksFormat.Works);
        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new("shared.jwork"));
        var document = PowerPointSdk.GetDocument(reopened);
        Assert.Null(document.Slides[0].Objects[0].OriginalPictureAssetId);
        Assert.Equal(original.Id, document.Slides[0].Objects[1].AssetId);
        Assert.Contains(original.Id, document.Assets.Keys);

        var unshared = PowerPointSdk.PreviewPictureCompression(session, slide.Id, duplicate.Id, 96);
        PowerPointSdk.ApplyPictureCompression(session, unshared);
        document = PowerPointSdk.GetDocument(session);
        Assert.Equal(document.Slides[0].Objects[0].AssetId, document.Slides[0].Objects[1].AssetId);
        Assert.Equal(2, document.Assets.Count);
    }

    private static SlideObject Current(WorksSession session) => PowerPointSdk.GetDocument(session).Slides[0].Objects[0];

    private static SlideObject Picture(RasterAsset asset) =>
        new(Guid.NewGuid(), SlideObjectKind.Image, new(15, 30, 108, 72), AssetId: asset.Id);

    private static PresentationDocument Create(Slide slide, RasterAsset asset) =>
        new(Guid.NewGuid(), [slide], 480, 320)
        {
            Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset)
        };

    private static RasterAsset TransparentPng()
    {
        const int width = 768, height = 512;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                bool visible = x % 4 >= 2;
                pixels[i] = visible ? (byte)0 : (byte)220;
                pixels[i + 1] = visible ? (byte)40 : (byte)0;
                pixels[i + 2] = visible ? (byte)215 : (byte)0;
                pixels[i + 3] = visible ? (byte)255 : (byte)0;
            }
        return RasterAsset.Read(PngPageWriter.EncodeRgba(width, height, pixels));
    }
}
