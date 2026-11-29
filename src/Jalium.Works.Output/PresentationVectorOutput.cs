using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static RasterAsset? CreateSlideSvgPoster(SlideSvgDrawing svg)
    {
        if (svg.Limited) return null;
        double ratio = Math.Min(4, 1_200 / Math.Max(svg.Width, svg.Height));
        int width = Math.Max(1, (int)Math.Round(svg.Width * ratio)), height = Math.Max(1, (int)Math.Round(svg.Height * ratio));
        var surface = new FixedRasterSurface(width, height);
        var projection = svg.Project(new(0, 0, width, height), null);
        try
        {
            foreach (var item in svg.Paths)
            {
                if (FixedSvgPath.Parse(item.Data) is not { } path) return null;
                surface.DrawPath(path, item.Transform * projection, item.Fill, item.Stroke, item.EvenOdd);
            }
            return RasterAsset.Read(PngPageWriter.EncodeRgba(width, height, surface.Pixels));
        }
        catch (InvalidDataException) { return null; }
    }

    private static bool DrawSlideSvg(FixedPageCanvas canvas, SlideSvgDrawing svg, LogicalBounds bounds, ImageCrop? crop, byte opacity)
    {
        if (svg.Limited) return false;
        var projection = svg.Project(bounds, crop);
        var paths = new GraphicsSlidePath[svg.Paths.Length];
        for (int index = 0; index < paths.Length; index++)
        {
            var item = svg.Paths[index];
            if (FixedSvgPath.Parse(item.Data) is not { } path) return false;
            paths[index] = new(path, item.Transform * projection, item.Fill, item.Stroke, item.EvenOdd);
        }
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
                if (DrawSlideSvg(canvas, drawing, item.Bounds, item.Crop, opacity)) return;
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
