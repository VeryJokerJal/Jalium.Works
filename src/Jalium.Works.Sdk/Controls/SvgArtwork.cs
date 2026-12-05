using System.Numerics;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Sdk.UI;

internal sealed class SvgArtwork(SlideSvgDrawing source, List<SvgArtwork.VectorPath> paths)
{
    private (int Width, int Height, ImageCrop? Crop, BitmapSource Image)? _composite;

    internal bool Draw(DrawingContext context, Rect bounds, ImageCrop? crop, double opacity = 1)
    {
        if (opacity == 0) return true;
        if (opacity < 1)
        {
            // Compose paths before applying opacity so an overlap is not attenuated twice.
            if (Composite(bounds, crop) is not { } image) return false;
            context.PushOpacity(opacity);
            try { context.DrawImage(image, bounds, BitmapScalingMode.HighQuality); }
            finally { context.Pop(); }
            return true;
        }

        var projection = source.Project(new(bounds.X, bounds.Y, bounds.Width, bounds.Height), crop);
        context.PushClip(new RectangleGeometry(bounds));
        try { DrawPaths(context, projection); }
        finally { context.Pop(); }
        return true;
    }

    private void DrawPaths(DrawingContext context, Matrix3x2 projection)
    {
        foreach (var path in paths)
        {
            var transform = path.Transform * projection;
            context.PushTransform(new MatrixTransform(new Matrix(transform.M11, transform.M12, transform.M21,
                transform.M22, transform.M31, transform.M32)));
            try { context.DrawGeometry(path.Fill, path.Stroke, path.Geometry); }
            finally { context.Pop(); }
        }
    }

    private BitmapSource? Composite(Rect bounds, ImageCrop? crop)
    {
        double scale = Math.Min(2, 1_200 / Math.Max(bounds.Width, bounds.Height));
        int width = Math.Max(1, (int)Math.Ceiling(bounds.Width * scale));
        int height = Math.Max(1, (int)Math.Ceiling(bounds.Height * scale));
        if (_composite is { } current && current.Width == width && current.Height == height && current.Crop == crop)
            return current.Image;

        if (DocumentOutput.RenderSvgPixels(source, width, height, crop) is not { } pixels) return null;
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormat.Bgra32, null, pixels, width * 4);
        _composite = (width, height, crop, image);
        return image;
    }

    internal static SvgArtwork? Prepare(SlideSvgDrawing drawing)
    {
        if (drawing.Limited) return null;
        var paths = new List<VectorPath>(drawing.Paths.Length);
        try
        {
            foreach (var item in drawing.Paths)
            {
                var geometry = Geometry.Parse(item.Data);
                if (geometry is PathGeometry path) path.FillRule = item.EvenOdd ? FillRule.EvenOdd : FillRule.Nonzero;
                Pen? stroke = null;
                if (item.Stroke is { } line)
                {
                    var cap = line.Cap switch { SlideSvgLineCap.Round => PenLineCap.Round, SlideSvgLineCap.Square => PenLineCap.Square, _ => PenLineCap.Flat };
                    stroke = new(ToBrush(line.Argb), line.Width)
                    {
                        StartLineCap = cap, EndLineCap = cap, MiterLimit = line.Miter,
                        LineJoin = line.Join switch { SlideSvgLineJoin.Round => PenLineJoin.Round, SlideSvgLineJoin.Bevel => PenLineJoin.Bevel, _ => PenLineJoin.Miter }
                    };
                }
                paths.Add(new(geometry, item.Transform, item.Fill is { } fill ? ToBrush(fill) : null, stroke));
            }
            return new(drawing, paths);
        }
        catch (Exception error) when (error is FormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }

        static Brush ToBrush(uint ink) => new SolidColorBrush(Color.FromArgb((byte)(ink >> 24), (byte)(ink >> 16), (byte)(ink >> 8), (byte)ink));
    }

    internal sealed record VectorPath(Geometry Geometry, Matrix3x2 Transform, Brush? Fill, Pen? Stroke);
}
