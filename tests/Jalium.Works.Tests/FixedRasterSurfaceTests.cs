using System.Numerics;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class FixedRasterSurfaceTests
{
    [Fact]
    public void BilinearSamplingNeverMixesHiddenColorFromTransparentPixels()
    {
        var image = new DecodedRaster(2, 1, [255, 0, 0, 255, 0, 0, 255, 0], true);
        var surface = new FixedRasterSurface(4, 1);
        var transform = Matrix3x2.CreateScale(2, 1);
        surface.DrawImage(image, transform);
        Assert.Equal(new byte[]
        {
            255, 0, 0, 255,
            255, 0, 0, 191,
            255, 0, 0, 64,
            0, 0, 0, 0
        }, surface.Pixels.ToArray());

        surface.Clear(0xffffffff);
        surface.DrawImage(image, transform);
        Assert.Equal(new byte[]
        {
            255, 0, 0, 255,
            255, 64, 64, 255,
            255, 191, 191, 255,
            255, 255, 255, 255
        }, surface.Pixels.ToArray());
    }

    [Fact]
    public void DrawsAndClipsImagesAndEvenOddPathsToTheSameConvexIntersection()
    {
        var diamond = RasterClip.Polygon([new(6, 1), new(11, 6), new(6, 11), new(1, 6)]);
        var band = RasterClip.Rectangle(3.5, 0, 5, 12, Matrix3x2.Identity);
        var clip = diamond.Intersect(band);
        var fill = new FixedRasterSurface(12, 12);
        var copy = new FixedRasterSurface(12, 12);
        var rectangle = FixedSvgPath.Parse("M0 0 H12 V12 H0 Z")!;
        fill.DrawPath(rectangle, Matrix3x2.Identity, 0xff1d7a4d, null, evenOdd: false, clip);
        copy.DrawImage(new DecodedRaster(1, 1, [29, 122, 77, 255], false), Matrix3x2.CreateScale(12), clip);
        Assert.Equal(fill.Pixels.ToArray(), copy.Pixels.ToArray());
        Assert.Equal(new byte[] { 29, 122, 77, 255 }, Pixel(copy, 12, 6, 6));
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, Pixel(copy, 12, 2, 6));
        Assert.Equal(new byte[] { 29, 122, 77, 128 }, Pixel(copy, 12, 3, 6));

        fill.Clear(0);
        var hole = FixedSvgPath.Parse("M0 0 H12 V12 H0 Z M5 5 H8 V8 H5 Z")!;
        fill.DrawPath(hole, Matrix3x2.Identity, 0xff1d7a4d, null, evenOdd: true, clip);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, Pixel(fill, 12, 6, 6));
    }

    [Fact]
    public void UsesExactGlobalSampleCoordinatesAcrossAffineTileBoundaries()
    {
        const int width = 91, height = 74, left = 160_091, top = -50_400;
        var offset = Matrix3x2.CreateTranslation(left + 31.3f, top + 12.8f);
        var curved = FixedSvgPath.Parse("M-18 8 C-8 -16 37 -10 41 13 Q47 30 21 41 L-16 33 Z M-3 8 H12 V21 H-3 Z")!;
        var measurement = FixedSvgPath.Parse("M-10 2 L25 4 L30 17 L-21 34 Z")!;
        var curveTransform = Matrix3x2.CreateSkew(.17f, -.09f) * Matrix3x2.CreateRotation(.34f) * offset;
        var clip = RasterClip.Rectangle(-22.3, -4.1, 67.4, 53.75, Matrix3x2.CreateRotation(-.193f) * offset)
            .Intersect(RasterClip.Rectangle(left + 14.2, top + 2.375, 56.42, 61.2, Matrix3x2.Identity));
        var pixels = new byte[8 * 9 * 4];
        for (int index = 0; index < pixels.Length; index++)
            pixels[index] = unchecked((byte)(37 + index * 29));
        var image = new DecodedRaster(8, 9, pixels, true);
        var imageTransform = Matrix3x2.CreateScale(-4.9f, 4.6f) * Matrix3x2.CreateRotation(-.17f) *
            Matrix3x2.CreateTranslation(left + 67.4f, top + 10.2f);

        var full = Render(width, height, left, top);
        byte[] assembled = new byte[width * height * 4];
        int[] xStarts = [0, 12, 29, 43, 58, 65, width];
        int[] yStarts = [0, 9, 25, 33, 41, 50, height];
        for (int tileY = 0; tileY < yStarts.Length - 1; tileY++)
        for (int tileX = 0; tileX < xStarts.Length - 1; tileX++)
        {
            int x = xStarts[tileX], y = yStarts[tileY];
            int tileWidth = xStarts[tileX + 1] - x, tileHeight = yStarts[tileY + 1] - y;
            var tile = Render(tileWidth, tileHeight, left + x, top + y);
            for (int row = 0; row < tileHeight; row++)
                tile.Pixels.Slice(row * tileWidth * 4, tileWidth * 4).CopyTo(assembled.AsSpan(((y + row) * width + x) * 4));
        }
        Assert.Equal(full.Pixels.ToArray(), assembled);

        FixedRasterSurface Render(int columns, int rows, int x, int y)
        {
            var surface = new FixedRasterSurface(columns, rows, x, y);
            surface.Clear(0x26abdc97);
            surface.DrawPath(curved, curveTransform, 0xbbe5633d, null, evenOdd: true, clip);
            surface.DrawImage(image, imageTransform, clip);
            surface.DrawPath(measurement, curveTransform, 0x814188ee, null, evenOdd: false);
            return surface;
        }
    }

    [Fact]
    public void EmptyAndSingularClipsLeaveTheSurfaceIntact()
    {
        var surface = new FixedRasterSurface(1, 1, 5, 3);
        surface.Clear(0x80112233);
        var image = new DecodedRaster(1, 1, [255, 255, 255, 255], false);
        surface.DrawImage(image, Matrix3x2.CreateScale(0) * Matrix3x2.CreateTranslation(5, 3));
        var inverted = RasterClip.Rectangle(0, 0, 4, 3, Matrix3x2.CreateScale(-1, 1));
        var disjoint = inverted.Intersect(RasterClip.Rectangle(2, 2, 2, 2, Matrix3x2.Identity));
        Assert.True(disjoint.IsEmpty);
        surface.DrawImage(image, Matrix3x2.CreateTranslation(5, 3), disjoint);
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0x80 }, surface.Pixels.ToArray());

        surface.MoveTo(-1, -1);
        surface.Clear(0);
        surface.DrawImage(image, Matrix3x2.CreateTranslation(-1, -1));
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, surface.Pixels.ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => surface.MoveTo(int.MaxValue, 0));
    }

    [Fact]
    public void CullsOffTileCurvesBeforeConsumingTheirFlatteningBudget()
    {
        var path = new FixedPathSegment[4_001];
        path[0] = new(FixedPathVerb.Move, new(720_000, 40));
        for (int index = 1; index < path.Length; index++)
            path[index] = new(FixedPathVerb.Cubic, new(730_000, 40), new(800_000, 900_000), new(800_000, -900_000));
        var surface = new FixedRasterSurface(5, 5);
        surface.DrawPath(path, Matrix3x2.Identity, 0xff772522, null, evenOdd: false);
        surface.MoveTo(120_000, 0);
        surface.DrawPath(path, Matrix3x2.Identity, 0xff772522, null, evenOdd: false);
        Assert.All(surface.Pixels.ToArray(), channel => Assert.Equal(0, channel));
    }

    [Fact]
    public void TileEstimateBoundsCoverageAndRejectsExcessFlatteningBeforeDrawing()
    {
        const int columns = 1540, rows = 68;
        var oversizedPageFill = FixedSvgPath.Parse("M0 0 H1540 V128 H0 Z")!;
        var transform = Matrix3x2.Identity;
        Assert.Equal((long)columns * rows,
            FixedRasterSurface.EstimatePathTileWork(oversizedPageFill, transform, 0xff335566, null, columns, rows));
        var fractional = Matrix3x2.CreateTranslation(.25f, .25f);
        long work = FixedRasterSurface.EstimatePathTileWork(oversizedPageFill, fractional, 0xff335566, null, columns, rows);
        Assert.InRange(work, (long)columns * rows * 5, 550_000);
        Assert.True(work * 100 > FixedRasterSurface.MaximumWork);
        var offPage = RasterClip.Rectangle(20_000, 20_000, 100, 100, transform);
        Assert.Equal(0, FixedRasterSurface.EstimatePathTileWork(oversizedPageFill, transform, 0xff335566, null,
            columns, rows, offPage));

        var highCurvature = new FixedPathSegment[4_001];
        highCurvature[0] = new(FixedPathVerb.Move, new(0, 0));
        for (int index = 1; index < highCurvature.Length; index++)
            highCurvature[index] = new(FixedPathVerb.Cubic, new(3, 0), new(-1_000_000, 2_000_000), new(1_000_000, -2_000_000));
        Assert.Equal(FixedRasterSurface.MaximumWork + 1L, FixedRasterSurface.EstimatePathTileWork(highCurvature, transform,
            0xff335566, null, columns, rows));
    }

    private static byte[] Pixel(FixedRasterSurface surface, int width, int x, int y) =>
        surface.Pixels.Slice((y * width + x) * 4, 4).ToArray();
}
