using System.Numerics;
using Jalium.Works.Engine;
using SkiaSharp;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static RasterAsset? CreateSlideSvgPoster(SlideSvgDrawing svg)
    {
        double ratio = Math.Min(4, 1_200 / Math.Max(svg.Width, svg.Height));
        int width = Math.Max(1, (int)Math.Round(svg.Width * ratio)), height = Math.Max(1, (int)Math.Round(svg.Height * ratio));
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        if (surface is null) return null;
        surface.Canvas.Clear(SKColors.Transparent);
        if (!DrawSlideSvg(surface.Canvas, svg, new(0, 0, width, height), null)) return null;
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return RasterAsset.Read(png.AsSpan());
    }

    private static bool DrawSlideSvg(SKCanvas canvas, SlideSvgDrawing svg, LogicalBounds bounds, ImageCrop? crop)
    {
        if (svg.Limited) return false;
        var paths = new List<SKPath>(svg.Paths.Length);
        try
        {
            foreach (var item in svg.Paths)
            {
                var path = SKPath.ParseSvgPathData(item.Data);
                if (path is null) return false;
                path.FillType = item.EvenOdd ? SKPathFillType.EvenOdd : SKPathFillType.Winding;
                paths.Add(path);
            }
            canvas.Save();
            canvas.ClipRect(SKRect.Create((float)bounds.X, (float)bounds.Y, (float)bounds.Width, (float)bounds.Height));
            var projection = svg.Project(bounds, crop);
            using var paint = new SKPaint { IsAntialias = true };
            for (int index = 0; index < paths.Count; index++)
            {
                var item = svg.Paths[index];
                var matrix = SvgMatrix(item.Transform * projection);
                canvas.Save();
                canvas.Concat(in matrix);
                if (item.Fill is { } fill)
                {
                    paint.Style = SKPaintStyle.Fill;
                    paint.Color = new SKColor(fill);
                    canvas.DrawPath(paths[index], paint);
                }
                if (item.Stroke is { } stroke)
                {
                    paint.Style = SKPaintStyle.Stroke;
                    paint.Color = new SKColor(stroke.Argb);
                    paint.StrokeWidth = stroke.Width;
                    paint.StrokeMiter = stroke.Miter;
                    paint.StrokeCap = (SKStrokeCap)stroke.Cap;
                    paint.StrokeJoin = (SKStrokeJoin)stroke.Join;
                    canvas.DrawPath(paths[index], paint);
                }
                canvas.Restore();
            }
            canvas.Restore();
            return true;
        }
        finally { foreach (var path in paths) path.Dispose(); }
    }

    private static SKMatrix SvgMatrix(Matrix3x2 matrix) => new()
    {
        ScaleX = matrix.M11, SkewX = matrix.M21, TransX = matrix.M31,
        SkewY = matrix.M12, ScaleY = matrix.M22, TransY = matrix.M32, Persp2 = 1
    };

    private sealed partial class PageRenderer
    {
        private readonly Dictionary<Guid, SlideSvgDrawing> _slideVectors = [];

        private void DrawSlideVisual(SKCanvas canvas, PresentationDocument deck, SlideObject item, SKRect bounds, bool includeImages)
        {
            if (!includeImages) return;
            if (item.Visual is { Kind: SlideVisualKind.Svg } visual)
            {
                if (!_slideVectors.TryGetValue(visual.AssetId, out var drawing))
                {
                    if (_slideVectors.Count >= 24) _slideVectors.Clear();
                    _slideVectors[visual.AssetId] = drawing = SlideSvgDrawing.Read(deck.VisualAssets[visual.AssetId].Bytes.AsSpan());
                }
                if (DrawSlideSvg(canvas, drawing, item.Bounds, item.Crop)) return;
            }
            if (item.AssetId is { } poster)
            {
                DrawRaster(canvas, bounds, deck.Assets[poster], item.Crop);
                return;
            }
            Fill(canvas, bounds, new SKColor(239, 245, 242));
            SetPaint(new SKColor(172, 193, 183), SKPaintStyle.Stroke, .7f);
            canvas.DrawRect(bounds, _paint);
            canvas.DrawLine(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom, _paint);
        }
    }
}
