using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static RasterAsset? CreateSvgPreview(SlideSvgDrawing svg)
    {
        double ratio = Math.Min(4, 1_200 / Math.Max(svg.Width, svg.Height));
        int width = Math.Max(1, (int)Math.Round(svg.Width * ratio)), height = Math.Max(1, (int)Math.Round(svg.Height * ratio));
        return RasterizeSvg(svg, width, height, null) is { } surface
            ? RasterAsset.Read(PngPageWriter.EncodeRgba(width, height, surface.Pixels)) : null;
    }

    internal static byte[]? RenderSvgPixels(SlideSvgDrawing svg, int width, int height, ImageCrop? crop)
    {
        if (RasterizeSvg(svg, width, height, crop) is not { } surface) return null;
        var pixels = surface.Pixels.ToArray();
        for (int offset = 0; offset < pixels.Length; offset += 4)
            (pixels[offset], pixels[offset + 2]) = (pixels[offset + 2], pixels[offset]);
        return pixels;
    }

    private static FixedRasterSurface? RasterizeSvg(SlideSvgDrawing svg, int width, int height, ImageCrop? crop)
    {
        if (PicturePaths(svg, new(0, 0, width, height), crop) is not { } paths) return null;
        var surface = new FixedRasterSurface(width, height);
        try
        {
            surface.DrawPaths(paths, System.Numerics.Matrix3x2.Identity,
                RasterClip.Rectangle(0, 0, width, height, System.Numerics.Matrix3x2.Identity), 255);
            return surface;
        }
        catch (InvalidDataException) { return null; }
    }

    private static GraphicsSlidePath[]? PicturePaths(SlideSvgDrawing svg, LogicalBounds bounds, ImageCrop? crop,
        PictureColorAdjustments colors = default)
    {
        if (svg.Limited) return null;
        if (!colors.IsIdentity) svg = new PictureColorTransform(colors).Apply(svg);
        var projection = svg.Project(bounds, crop);
        var paths = new GraphicsSlidePath[svg.Paths.Length];
        for (int index = 0; index < paths.Length; index++)
        {
            var item = svg.Paths[index];
            if (FixedSvgPath.Parse(item.Data) is not { } path) return null;
            paths[index] = new(path, item.Transform * projection, item.Fill, item.Stroke, item.EvenOdd);
        }
        return paths;
    }

    private static bool DrawSvg(FixedPageCanvas canvas, SlideSvgDrawing svg, LogicalBounds bounds, ImageCrop? crop, byte opacity,
        PictureColorAdjustments colors = default)
    {
        if (PicturePaths(svg, bounds, crop, colors) is not { } paths) return false;
        var frame = FixedPageRect.Create((float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height);
        canvas.Save();
        canvas.ClipRect(frame);
        canvas.DrawPicturePaths(paths, frame, opacity);
        canvas.Restore();
        return true;
    }

    private sealed partial class PageRenderer
    {
        private readonly Dictionary<Guid, SlideSvgDrawing> _slideVectors = [];

        private void DrawSlideVisual(FixedPageCanvas canvas, PresentationDocument deck, SlideObject item, FixedPageRect bounds, bool includeImages)
        {
            byte opacity = GraphicsSlideReader.PictureAlpha(item);
            if (!includeImages || opacity == 0) return;
            if (item.Visual is { Kind: SlideVisualKind.Svg } visual)
            {
                if (!_slideVectors.TryGetValue(visual.AssetId, out var drawing))
                {
                    if (_slideVectors.Count >= 24) _slideVectors.Clear();
                    _slideVectors[visual.AssetId] = drawing = SlideSvgDrawing.Read(deck.VisualAssets[visual.AssetId].Bytes.AsSpan());
                }
                if (DrawSvg(canvas, drawing, item.Bounds, item.Crop, opacity)) return;
            }
            if (item.AssetId is { } poster)
            {
                DrawRaster(canvas, bounds, deck.Assets[poster], item.Crop, opacity: opacity);
                return;
            }
            Fill(canvas, bounds, FixedPageColor.Rgb(239, 245, 242, opacity));
            SetPaint(FixedPageColor.Rgb(172, 193, 183, opacity), .7f);
            canvas.DrawRect(bounds, _paint);
            canvas.DrawLine(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom, _paint);
        }
    }
}
