using System.Globalization;
using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal sealed record GraphicsSlidePath(FixedPathSegment[] Segments, Matrix3x2 Transform, uint? Fill, SlideSvgStroke? Stroke, bool EvenOdd = false);
internal sealed record GraphicsSlideRaster(RasterAsset Asset, int? JpegColorTransform);
internal sealed record GraphicsSlideItem(Matrix3x2 Transform, LogicalBounds? Clip, GraphicsSlidePath[] Paths,
    GraphicsSlideRaster? Raster = null, LogicalBounds? ImageBounds = null, SlideObject? Text = null,
    SlidePictureMask PictureMask = SlidePictureMask.Rectangle, byte Opacity = 255, FixedPathSegment[]? PictureOutline = null)
{
    internal RasterClip ClipRaster(RasterClip page, Matrix3x2 transform)
    {
        if (Clip is not { } frame) return page;
        var picture = PictureMask == SlidePictureMask.Ellipse
            ? RasterClip.Ellipse(frame.X, frame.Y, frame.Width, frame.Height, transform)
            : RasterClip.Rectangle(frame.X, frame.Y, frame.Width, frame.Height, transform);
        var clip = page.Intersect(picture);
        return PictureOutline is { } outline ? clip.Intersect(RasterClip.Outline(outline, transform)) : clip;
    }
}
internal sealed record GraphicsSlideScene(GraphicsSlideItem[] Items, int SegmentCount)
{
    internal bool HasText => Items.Any(item => item.Text is not null);
    internal long EstimatedDrawingBytes => SegmentCount * 32L + Items.Length * 192L + Items.Sum(item =>
        item.Text is { } text ? text.Text.Length * 2L + (text.RichText?.Paragraphs.Sum(paragraph => 96L +
            paragraph.Runs.Sum(run => 64L + run.Text.Length * 2L)) ?? 0) : 0);
}

internal sealed class GraphicsSlideReader(PresentationDocument deck)
{
    private const int MaximumSegments = 320_000;
    private const uint Black = 0xff000000;
    internal const uint White = 0xffffffff;
    private readonly Dictionary<Guid, (SlideSvgDrawing Drawing, FixedPathSegment[][] Paths)?> _vectors = [];
    private readonly Dictionary<Guid, GraphicsSlideRaster?> _images = [];

    internal GraphicsSlideScene? Read(Slide slide, CancellationToken token, bool includeText = false)
    {
        int segments = 0;
        var items = new List<GraphicsSlideItem>(slide.Objects.Length + slide.InheritedArtwork.Length);
        foreach (var source in slide.DrawingObjects)
        {
            token.ThrowIfCancellationRequested();
            var item = includeText ? DocumentOutput.FitSlideTextFrame(source) : source;
            var frame = item.Bounds;
            if (!Usable(frame, allowZero: item.Connector is not null)) return null;
            var center = Center(frame, includeText);
            var transform = Math.Abs(item.Rotation) > .001
                ? Matrix3x2.CreateRotation((float)(item.Rotation * Math.PI / 180), center)
                : Matrix3x2.Identity;
            if (SlideObjectTree.ReflectArtwork(item))
                transform = Matrix3x2.CreateScale(item.FlipHorizontal ? -1 : 1, item.FlipVertical ? -1 : 1, center) * transform;
            if (!Usable(transform)) return null;
            if (item.Kind == SlideObjectKind.Image || item.Kind == SlideObjectKind.Media && item.AssetId is not null)
            {
                byte opacity = PictureAlpha(item);
                if (opacity == 0) continue;
                var outline = item.HasPictureOutline && item.PictureMask != SlidePictureMask.Ellipse
                    ? SlidePictureGeometry.Outline(item, frame) : null;
                segments += outline?.Length ?? 0;
                if (segments > MaximumSegments) return null;
                if (item.Visual is { Kind: SlideVisualKind.Svg } svg && Vector(svg.AssetId) is { } vector)
                {
                    var projection = vector.Drawing.Project(frame, item.Crop);
                    var paths = new GraphicsSlidePath[vector.Paths.Length];
                    for (int index = 0; index < paths.Length; index++)
                    {
                        var appearance = vector.Drawing.Paths[index];
                        var path = vector.Paths[index];
                        var pathTransform = appearance.Transform * projection;
                        if (!Usable(pathTransform)) return null;
                        paths[index] = new(path, pathTransform, appearance.Fill, appearance.Stroke, appearance.EvenOdd);
                        segments += path.Length;
                        if (segments > MaximumSegments) return null;
                    }
                    items.Add(new(transform, frame, paths, PictureMask: item.PictureMask, Opacity: opacity, PictureOutline: outline));
                }
                else if (item.AssetId is { } id && Image(id) is { } image)
                {
                    var destination = frame;
                    if (item.Crop is { } crop)
                    {
                        double width = frame.Width / (1 - crop.Left - crop.Right), height = frame.Height / (1 - crop.Top - crop.Bottom);
                        destination = new(frame.X - width * crop.Left, frame.Y - height * crop.Top, width, height);
                    }
                    if (!Usable(destination)) return null;
                    items.Add(new(transform, frame, [], image, destination, PictureMask: item.PictureMask, Opacity: opacity, PictureOutline: outline));
                }
                else return null;
            }
            else
            {
                bool hasText = item.Text.Length != 0 || item.RichText is not null;
                if (hasText && !includeText || item.Kind is not
                    (SlideObjectKind.Rectangle or SlideObjectKind.Ellipse or SlideObjectKind.Line or SlideObjectKind.Text)) return null;
                if (!TryPrimitive(item, out var path)) return null;
                if (item.Effects?.Display is { } effects && SlideShapeEffects.SupportsSilhouette(item))
                {
                    foreach (var layer in effects.Layers(item))
                    {
                        if (!Usable(layer.Bounds) || layer.Clip is { } clip && !Usable(clip)) return null;
                        var contour = Contour(item, layer.Bounds);
                        segments += contour.Length;
                        if (segments > MaximumSegments) return null;
                        items.Add(new(transform, layer.Clip, [new(contour, Matrix3x2.Identity, layer.Color, null)]));
                    }
                    if (effects.SoftEdge is not null && path is not null)
                        path = path.Stroke is null ? null : path with { Fill = null };
                }
                if (path is null && !hasText) continue;
                segments += path?.Segments.Length ?? 0;
                if (segments > MaximumSegments) return null;
                items.Add(new(transform, null, path is null ? [] : [path], Text: hasText ? item : null));
            }
        }
        return new(items.ToArray(), segments);
    }

    private (SlideSvgDrawing Drawing, FixedPathSegment[][] Paths)? Vector(Guid id)
    {
        if (_vectors.TryGetValue(id, out var cached)) return cached;
        var drawing = SlideSvgDrawing.Read(deck.VisualAssets[id].Bytes.AsSpan());
        if (!drawing.Limited)
        {
            var paths = new FixedPathSegment[drawing.Paths.Length][];
            for (int index = 0; index < paths.Length; index++)
            {
                if (FixedSvgPath.Parse(drawing.Paths[index].Data) is not { } path)
                {
                    _vectors.Add(id, null);
                    return null;
                }
                paths[index] = path;
            }
            cached = (drawing, paths);
        }
        _vectors.Add(id, cached);
        return cached;
    }

    private GraphicsSlideRaster? Image(Guid id)
    {
        if (_images.TryGetValue(id, out var cached)) return cached;
        var asset = deck.Assets[id];
        if (RasterAssetDecoder.TryGetJpegColorTransform(asset, out int transform)) cached = new(asset, transform);
        else if (RasterAssetDecoder.CanDecodePngAsSrgb(asset)) cached = new(asset, null);
        _images.Add(id, cached);
        return cached;
    }

    internal static bool TryColor(string? input, uint fallback, out uint color)
    {
        color = fallback;
        if (input is null) return true;
        if (input.Length != 7 || input[0] != '#' || !uint.TryParse(input.AsSpan(1), NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture, out uint rgb)) return false;
        color = rgb | 0xff000000;
        return true;
    }

    internal static byte PictureAlpha(SlideObject item) => (byte)Math.Round((item.PictureOpacity ?? 1) * 255);

    private static bool TryPrimitive(SlideObject item, out GraphicsSlidePath? path)
    {
        path = null;
        bool line = item.Kind == SlideObjectKind.Line;
        if (!TryColor(item.Stroke ?? (line ? item.Color : null), Black, out uint outline) ||
            !TryColor(line ? null : item.Fill, Black, out uint interior)) return false;
        uint? fill = !line && item.Fill is not null ? interior : null;
        SlideSvgStroke? stroke = line || item.Stroke is not null
            ? new(outline, line ? 1.25f : 1, SlideSvgLineCap.Butt, SlideSvgLineJoin.Miter, 4) : null;
        if (stroke is null && fill is null) return true;

        path = new(Contour(item, item.Bounds), Matrix3x2.Identity, fill, stroke);
        return true;
    }

    private static FixedPathSegment[] Contour(SlideObject item, LogicalBounds bounds)
    {
        float left = (float)bounds.X, top = (float)bounds.Y, right = (float)(bounds.X + bounds.Width), bottom = (float)(bounds.Y + bounds.Height);
        return item.Kind switch
        {
            SlideObjectKind.Line => Line(item),
            SlideObjectKind.Ellipse => Ellipse(left, top, right, bottom),
            _ => [new(FixedPathVerb.Move, new(left, top)), new(FixedPathVerb.Line, new(right, top)),
                new(FixedPathVerb.Line, new(right, bottom)), new(FixedPathVerb.Line, new(left, bottom)), new(FixedPathVerb.Close, new(left, top))]
        };
    }

    internal static FixedPathSegment[] Line(SlideObject item) =>
        SlideConnectorGeometry.GetPath(item).Select((point, index) => new FixedPathSegment(
            index == 0 ? FixedPathVerb.Move : FixedPathVerb.Line,
            new((float)(item.Bounds.X + point.X), (float)(item.Bounds.Y + point.Y)))).ToArray();

    internal static FixedPathSegment[] Ellipse(float left, float top, float right, float bottom)
    {
        const float kappa = .55228475f;
        float x = (left + right) / 2, y = (top + bottom) / 2;
        float dx = (right - left) * (kappa / 2), dy = (bottom - top) * (kappa / 2);
        return [new(FixedPathVerb.Move, new(right, y)), new(FixedPathVerb.Cubic, new(x, bottom), new(right, y + dy), new(x + dx, bottom)),
            new(FixedPathVerb.Cubic, new(left, y), new(x - dx, bottom), new(left, y + dy)),
            new(FixedPathVerb.Cubic, new(x, top), new(left, y - dy), new(x - dx, top)),
            new(FixedPathVerb.Cubic, new(right, y), new(x + dx, top), new(right, y - dy)), new(FixedPathVerb.Close, new(right, y))];
    }

    private static Vector2 Center(LogicalBounds bounds, bool textLayout)
    {
        if (!textLayout) return new((float)(bounds.X + bounds.Width / 2), (float)(bounds.Y + bounds.Height / 2));
        float left = (float)bounds.X, top = (float)bounds.Y;
        return new((left + (left + (float)bounds.Width)) / 2, (top + (top + (float)bounds.Height)) / 2);
    }

    private static bool Usable(LogicalBounds bounds, bool allowZero = false) =>
        (allowZero ? bounds.Width >= 0 && bounds.Height >= 0 : bounds.Width > 0 && bounds.Height > 0) &&
        Valid(bounds.X) && Valid(bounds.Y) && Valid(bounds.Width) && Valid(bounds.Height) &&
        Valid(bounds.X + bounds.Width) && Valid(bounds.Y + bounds.Height);

    private static bool Usable(Matrix3x2 matrix) => Valid(matrix.M11) && Valid(matrix.M12) && Valid(matrix.M21) &&
        Valid(matrix.M22) && Valid(matrix.M31) && Valid(matrix.M32);

    private static bool Valid(double coordinate) => coordinate is >= -10_000_000 and <= 10_000_000;
}
