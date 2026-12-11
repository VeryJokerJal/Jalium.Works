using System.Numerics;
using System.Security.Cryptography;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal sealed class GraphicsSlidePng(PngPageReceipt receipt, double width, double height, uint background,
    GraphicsSlideScene scene, Dictionary<Guid, DecodedRaster> images)
{
    private const long ImagePixelLimit = 20_000_000;
    private static readonly SemaphoreSlim ImageDecoding = new(1, 1);
    internal PngPageReceipt Receipt { get; } = receipt;

    internal static GraphicsSlidePng? Prepare(DocumentSnapshot snapshot, PresentationDocument deck, PngPageOptions options,
        DocumentOutput.PresentationPageCache? cache, CancellationToken token)
    {
        var visible = deck.Slides.Where(slide => !slide.Hidden).ToArray();
        if (visible.Length == 0) throw new InvalidOperationException("演示文稿没有可导出的可见幻灯片。");
        if (options.PageNumber > visible.Length) throw new ArgumentOutOfRangeException(nameof(options), "指定的页面不存在。");
        var slide = visible[options.PageNumber - 1];
        var receipt = PngPageWriter.Prepare(snapshot.Revision, options, deck.Width, deck.Height);
        uint background = options.Background == PngBackground.Transparent ? 0 : GraphicsSlideReader.White;
        if (options.Background == PngBackground.Document && !GraphicsSlideReader.TryColor(slide.Background, background, out background))
            return null;
        var scene = cache?.PeekGraphics(deck, slide) ?? new GraphicsSlideReader(deck).Read(slide, token);
        if (scene is null || scene.HasText) return null;
        if (!PngPageWriter.FitsGraphicsTileBudget(scene, deck.Width, deck.Height, receipt, token)) return null;
        if (DecodeImages(scene, token) is not { } images) return null;
        cache?.UseGraphics(deck, slide, scene, token);
        return new(receipt, deck.Width, deck.Height, background, scene, images);
    }

    internal static Dictionary<Guid, DecodedRaster>? DecodeImages(GraphicsSlideScene scene, CancellationToken token,
        IEnumerable<RasterAsset>? pictures = null)
    {
        var images = new Dictionary<Guid, DecodedRaster>();
        long pixels = 0;
        var assets = scene.Items.Select(item => item.Raster?.Asset).OfType<RasterAsset>();
        foreach (var asset in pictures is null ? assets : assets.Concat(pictures))
        {
            if (images.ContainsKey(asset.Id)) continue;
            token.ThrowIfCancellationRequested();
            pixels += (long)asset.PixelWidth * asset.PixelHeight;
            if (pixels > ImagePixelLimit) return null;
            ImageDecoding.Wait(token);
            try { images.Add(asset.Id, RasterAssetDecoder.Decode(asset)); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException) { return null; }
            finally { ImageDecoding.Release(); }
        }

        return images;
    }

    internal void DrawTile(FixedRasterSurface surface, Matrix3x2 pageToDevice, CancellationToken token)
    {
        surface.Clear(background);
        var page = RasterClip.Rectangle(0, 0, width, height, pageToDevice);
        foreach (var item in scene.Items)
        {
            token.ThrowIfCancellationRequested();
            var transform = item.Transform * pageToDevice;
            var clip = item.ClipRaster(page, transform);
            if (clip.IsEmpty) continue;
            if (item.Raster is { } raster && item.ImageBounds is { } bounds)
            {
                var image = images[raster.Asset.Id];
                var imageToDevice = Matrix3x2.CreateScale((float)(bounds.Width / image.Width), (float)(bounds.Height / image.Height)) *
                    Matrix3x2.CreateTranslation((float)bounds.X, (float)bounds.Y) * transform;
                surface.DrawImage(image, imageToDevice, clip, item.Opacity);
            }
            surface.DrawPaths(item.Paths, transform, clip, item.Opacity);
        }
    }
}

internal static partial class PngPageWriter
{
    internal static bool FitsGraphicsTileBudget(GraphicsSlideScene scene, double width, double height, PngPageReceipt receipt, CancellationToken token)
    {
        var pageToDevice = PageToDevice(receipt);
        var page = RasterClip.Rectangle(0, 0, width, height, pageToDevice);
        long work = 0;
        foreach (var item in scene.Items)
        {
            token.ThrowIfCancellationRequested();
            var transform = item.Transform * pageToDevice;
            var clip = item.ClipRaster(page, transform);
            if (clip.IsEmpty) continue;
            if (item.Raster is not null) work += EstimateManagedImageTileWork(clip);
            work += EstimatePathsTileWork(item.Paths, transform, clip, item.Opacity, token);
            if (work > FixedRasterSurface.MaximumWork) return false;
        }
        return true;
    }

    internal static Task WriteManagedAsync(Stream output, PngPageReceipt receipt,
        Action<FixedRasterSurface, Matrix3x2, CancellationToken> draw, CancellationToken token, bool binary = false,
        IncrementalHash? pixelHash = null)
    {
        var surface = new FixedRasterSurface(GuardedTileWidth, GuardedTileHeight);
        var pageToDevice = PageToDevice(receipt);
        return WriteTilesAsync(output, receipt, (tile, band, cancellation) =>
        {
            DrawManagedTile(surface, tile, band.Span, pageToDevice, draw, cancellation, binary);
            return ValueTask.CompletedTask;
        }, token, pixelHash);
    }

    internal static byte[] RenderManagedPixels(PngPageReceipt receipt,
        Action<FixedRasterSurface, Matrix3x2, CancellationToken> draw, CancellationToken token, bool binary = false)
    {
        token.ThrowIfCancellationRequested();
        ValidateRasterGrid(receipt, minimumDpi: double.Epsilon);
        var pixels = new byte[checked(receipt.PixelWidth * receipt.PixelHeight * 4)];
        var surface = new FixedRasterSurface(GuardedTileWidth, GuardedTileHeight);
        var pageToDevice = PageToDevice(receipt);
        foreach (var tile in Tiles(receipt))
        {
            token.ThrowIfCancellationRequested();
            DrawManagedTile(surface, tile, pixels.AsSpan(tile.OutputY * tile.BandStride), pageToDevice, draw, token, binary);
        }
        return pixels;
    }

    private static void DrawManagedTile(FixedRasterSurface surface, PngTile tile, Span<byte> band, Matrix3x2 pageToDevice,
        Action<FixedRasterSurface, Matrix3x2, CancellationToken> draw, CancellationToken token, bool binary)
    {
        surface.MoveTo(tile.OriginX, tile.OriginY);
        draw(surface, pageToDevice, token);
        CopyTileRows(tile, surface.Pixels, band, binary);
    }

    private static void CopyTileRows(PngTile tile, ReadOnlySpan<byte> pixels, Span<byte> band, bool binary = false)
    {
        const int stride = GuardedTileWidth * 4;
        for (int y = 0; y < tile.Rows; y++)
        {
            var row = band.Slice(y * tile.BandStride + tile.BandOffset, tile.RowBytes);
            pixels.Slice((tile.SourceY + y) * stride + tile.SourceX * 4, tile.RowBytes).CopyTo(row);
            if (binary) PresentationPrintColorConversion.QuantizeRgba(row);
        }
    }

    internal static long EstimateManagedFillTileWork(FixedPathSegment[] path, Matrix3x2 transform, uint color, RasterClip clip) =>
        EstimateManagedPathTileWork(path, transform, color, null, clip);

    internal static long EstimateManagedPathTileWork(FixedPathSegment[] path, Matrix3x2 transform, uint? fill,
        SlideSvgStroke? stroke, RasterClip clip) =>
        FixedRasterSurface.EstimatePathTileWork(path, transform, fill, stroke, GuardedTileWidth, GuardedTileHeight, clip);

    internal static long EstimatePathsTileWork(GraphicsSlidePath[] paths, Matrix3x2 transform, RasterClip clip, byte opacity, CancellationToken token)
    {
        if (paths.Length == 0 || opacity == 0 || clip.IsEmpty) return 0;
        long work = opacity < 255 ? EstimateManagedImageTileWork(clip) : 0;
        var pathClip = opacity < 255 ? clip.EnclosingPixels() : clip;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            work += EstimateManagedPathTileWork(path.Segments, path.Transform * transform, path.Fill, path.Stroke, pathClip);
            if (work > FixedRasterSurface.MaximumWork) break;
        }
        return work;
    }

    internal static long EstimateManagedImageTileWork(RasterClip footprint)
    {
        if (footprint.IsEmpty) return 0;
        var bounds = footprint.Bounds;
        int rows = (int)Math.Min(GuardedTileHeight, Math.Ceiling(bounds.Bottom - bounds.Top) + 2);
        long area = (long)Math.Min(GuardedTileWidth, Math.Ceiling(bounds.Right - bounds.Left) + 2) * rows;
        return footprint.MaskEdges == 0 ? area : area * 5 + footprint.MaskWork(rows);
    }

    internal static Matrix3x2 PageToDevice(PngPageReceipt receipt)
    {
        double left = DevicePixels(receipt.Region.X, receipt.Dpi), top = DevicePixels(receipt.Region.Y, receipt.Dpi);
        return Matrix3x2.CreateScale((float)(receipt.Dpi / 72)) *
            Matrix3x2.CreateTranslation(-(float)(left - Math.Floor(left)), -(float)(top - Math.Floor(top)));
    }
}
