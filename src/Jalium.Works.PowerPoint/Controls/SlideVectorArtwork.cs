using System.Numerics;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public sealed partial class SlideArtwork
{
    public static readonly DependencyProperty VisualAssetsProperty = VisualProperty(nameof(VisualAssets), typeof(IReadOnlyDictionary<Guid, SlideVisualAsset>), null);
    public IReadOnlyDictionary<Guid, SlideVisualAsset>? VisualAssets
    {
        get => GetValue(VisualAssetsProperty) as IReadOnlyDictionary<Guid, SlideVisualAsset>;
        set => SetValue(VisualAssetsProperty, value);
    }

    private readonly Dictionary<Guid, VectorArtwork?> _vectors = [];

    private bool DrawVector(DrawingContext context, SlideObject item, Rect bounds)
    {
        if (item.Visual is not { Kind: SlideVisualKind.Svg } visual || VisualAssets is not { } assets ||
            !assets.TryGetValue(visual.AssetId, out var asset))
            return false;
        if (!_vectors.TryGetValue(visual.AssetId, out var artwork))
        {
            if (_vectors.Count >= 16) _vectors.Clear();
            artwork = PrepareVector(SlideSvgDrawing.Read(asset.Bytes.AsSpan()));
            _vectors.Add(visual.AssetId, artwork);
        }
        if (artwork is null) return false;
        var projection = artwork.Source.Project(new(bounds.X, bounds.Y, bounds.Width, bounds.Height), item.Crop);
        context.PushClip(new RectangleGeometry(bounds));
        foreach (var path in artwork.Paths)
        {
            var transform = path.Transform * projection;
            context.PushTransform(new MatrixTransform(new Matrix(transform.M11, transform.M12, transform.M21,
                transform.M22, transform.M31, transform.M32)));
            context.DrawGeometry(path.Fill, path.Stroke, path.Geometry);
            context.Pop();
        }
        context.Pop();
        return true;
    }

    private static VectorArtwork? PrepareVector(SlideSvgDrawing drawing)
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

    private sealed record VectorArtwork(SlideSvgDrawing Source, List<VectorPath> Paths);
    private sealed record VectorPath(Geometry Geometry, Matrix3x2 Transform, Brush? Fill, Pen? Stroke);
}
