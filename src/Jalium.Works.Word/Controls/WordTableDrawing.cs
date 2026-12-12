using System.Numerics;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Word;

internal sealed class WordTableDrawingCache
{
    private readonly RenderCache<WordInlineTableBand, BandDrawing> _bands = new(new(48, 24_000_000),
        static band => Release(band.Bitmap), ReferenceEqualityComparer.Instance);
    private readonly RenderCache<(ManagedOpenTypeFace, ushort), FixedPathSegment[]> _glyphs = new(new(4096, 4L << 20));
    private readonly RenderCache<DecodedRaster, BitmapImage> _images = new(new(16, 16L << 20), Release, ReferenceEqualityComparer.Instance);
    private readonly Dictionary<uint, Brush> _brushes = [];

    internal (RenderCacheStatistics Bands, RenderCacheStatistics Images, RenderCacheStatistics Glyphs) Statistics =>
        (_bands.Statistics, _images.Statistics, _glyphs.Statistics);

    internal void Configure(RenderCacheBudget bands, RenderCacheBudget images, RenderCacheBudget glyphs)
    {
        _bands.Configure(bands);
        _images.Configure(images);
        _glyphs.Configure(glyphs);
    }

    internal DrawingGroup Get(WordInlineTableBand band, double width)
    {
        if (_bands.TryGet(band, out var existing, entry => entry.Width == width)) return existing.Drawing;
        var drawing = new DrawingGroup();
        BitmapImage? bitmap = null;
        long bytes = band.Drawing.EstimatedCommandBytes + band.Drawing.ImageBytes;
        // At text sizes the Linux vector backend can leave gaps along intersecting glyph contours.
        if (OperatingSystem.IsLinux() && DocumentOutput.RasterizeWordInlineTableBand(band, width) is { } pixels)
        {
            bitmap = ToBitmap(pixels);
            drawing.Children.Add(new ImageDrawing(bitmap, new Rect(0, 0, width, band.Height)));
            bytes = pixels.Pixels.Length;
        }
        else band.Drawing.Replay(new TableDrawing(this, drawing), CancellationToken.None);
        _bands.Store(band, new(drawing, bitmap, width), bytes);
        return drawing;
    }

    private static void Release(BitmapImage? bitmap)
    {
        bitmap?.ReclaimIdleResources();
        bitmap?.Dispose();
    }

    internal void Clear(bool invalidated = false)
    {
        if (invalidated)
        {
            _bands.InvalidateWhere(static _ => true);
            _glyphs.InvalidateWhere(static _ => true);
            _images.InvalidateWhere(static _ => true);
        }
        else
        {
            _bands.Clear();
            _glyphs.Clear();
            _images.Clear();
        }
        _brushes.Clear();
    }

    private FixedPathSegment[] Outline(ManagedOpenTypeFace font, ushort id)
    {
        if (_glyphs.TryGet((font, id), out var path)) return path;
        if (!WordGlyphPath.TryCreate(font, id, 65_536, out path)) return [];
        _glyphs.Store((font, id), path, 96L + path.Length * 32L);
        return path;
    }

    private BitmapImage Image(DecodedRaster image)
    {
        if (!_images.TryGet(image, out var bitmap))
        {
            bitmap = ToBitmap(image);
            _images.Store(image, bitmap, image.Pixels.LongLength);
        }
        return bitmap;
    }

    private static BitmapImage ToBitmap(DecodedRaster image) => BitmapImage.FromDecodedImage(new DecodedImage(
        image.Pixels, image.Width, image.Height, image.Width * 4, NativePixelFormat.Rgba8));

    private sealed record BandDrawing(DrawingGroup Drawing, BitmapImage? Bitmap, double Width);

    private Brush ColorBrush(uint argb)
    {
        if (_brushes.TryGetValue(argb, out var brush)) return brush;
        brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        if (_brushes.Count < 256) _brushes.Add(argb, brush);
        return brush;
    }

    private sealed class TableDrawing(WordTableDrawingCache cache, DrawingGroup root) : FixedPageCanvas
    {
        private readonly Stack<DrawingGroup> _saves = new();
        private DrawingGroup _target = root;

        internal override void Save() => _saves.Push(_target);

        internal override void Restore() => _target = _saves.Pop();

        internal override void ClipRect(FixedPageRect bounds)
            => Enter(new DrawingGroup { ClipGeometry = new RectangleGeometry(Rectangle(bounds)) });

        internal override void ClipEllipse(FixedPageRect bounds)
            => Enter(new DrawingGroup { ClipGeometry = PathGeometry.CreateFromGeometry(new EllipseGeometry(Rectangle(bounds))) });

        internal override void ClipOutline(FixedPathSegment[] outline)
        {
            var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var writer = geometry.Open()) AppendPath(writer, outline, Matrix3x2.Identity, true);
            Enter(new DrawingGroup { ClipGeometry = PathGeometry.CreateFromGeometry(geometry) });
        }

        internal override void Transform(Matrix3x2 matrix) => Enter(new DrawingGroup
        {
            Transform = new MatrixTransform(new Matrix(matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.M31, matrix.M32))
        });

        private void Enter(DrawingGroup group)
        {
            _target.Children.Add(group);
            _target = group;
        }

        internal override void DrawPath(FixedPathSegment[] path, uint? fill, SlideSvgStroke? stroke, bool evenOdd = false)
        {
            if (path.Length == 0) return;
            var geometry = new StreamGeometry { FillRule = evenOdd ? FillRule.EvenOdd : FillRule.Nonzero };
            using (var writer = geometry.Open()) AppendPath(writer, path, Matrix3x2.Identity, fill.HasValue);
            Pen? pen = null;
            if (stroke is { } line)
            {
                PenLineCap cap = line.Cap switch
                {
                    SlideSvgLineCap.Round => PenLineCap.Round,
                    SlideSvgLineCap.Square => PenLineCap.Square,
                    _ => PenLineCap.Flat
                };
                pen = new Pen(cache.ColorBrush(line.Argb), line.Width > 0 ? line.Width : .65)
                {
                    StartLineCap = cap, EndLineCap = cap, MiterLimit = line.Miter,
                    LineJoin = line.Join switch
                    {
                        SlideSvgLineJoin.Round => PenLineJoin.Round,
                        SlideSvgLineJoin.Bevel => PenLineJoin.Bevel,
                        _ => PenLineJoin.Miter
                    }
                };
            }
            _target.Children.Add(new GeometryDrawing(fill is { } color ? cache.ColorBrush(color) : null, pen, geometry));
        }

        internal override void DrawImage(DecodedRaster image, FixedPageRect bounds, byte opacity)
        {
            var drawing = new ImageDrawing(cache.Image(image), Rectangle(bounds));
            if (opacity == 255) _target.Children.Add(drawing);
            else
            {
                var group = new DrawingGroup { Opacity = opacity / 255d };
                group.Children.Add(drawing);
                _target.Children.Add(group);
            }
        }

        internal override void DrawGlyphs(ManagedOpenTypeFont font, NativePdfGlyph[] glyphs, uint color, string? actualText, float baseline)
        {
            var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
            bool hasOutlines = false;
            using (var writer = geometry.Open())
            {
                foreach (var glyph in glyphs)
                {
                    var placement = font.PlaceOutline(glyph.Id, (float)glyph.X, (float)glyph.Y);
                    if (font.Face.ReadColorLayers(glyph.Id, color) is { } layers)
                    {
                        foreach (var layer in layers)
                        {
                            var shape = new StreamGeometry { FillRule = FillRule.Nonzero };
                            using (var outline = shape.Open()) AppendPath(outline, cache.Outline(font.Face, layer.Id), placement, filled: true);
                            _target.Children.Add(new GeometryDrawing(cache.ColorBrush(layer.Color), null, shape));
                        }
                    }
                    else
                    {
                        var outline = cache.Outline(font.Face, glyph.Id);
                        AppendPath(writer, outline, placement, filled: true);
                        hasOutlines |= outline.Length > 0;
                    }
                }
            }
            if (hasOutlines) _target.Children.Add(new GeometryDrawing(cache.ColorBrush(color), null, geometry));
        }

        private static void AppendPath(StreamGeometryContext writer, FixedPathSegment[] path, Matrix3x2 transform, bool filled)
        {
            int first = 0;
            while (first < path.Length)
            {
                var start = path[first++];
                int end = first;
                while (end < path.Length && path[end].Verb != FixedPathVerb.Move) end++;
                writer.BeginFigure(Place(start.End), filled, path[end - 1].Verb == FixedPathVerb.Close);
                for (; first < end; first++)
                {
                    var segment = path[first];
                    if (segment.Verb == FixedPathVerb.Line) writer.LineTo(Place(segment.End), true, false);
                    else if (segment.Verb == FixedPathVerb.Cubic)
                        writer.BezierTo(Place(segment.Control1), Place(segment.Control2), Place(segment.End), true, false);
                }
            }
            Point Place(Vector2 point)
            {
                var moved = Vector2.Transform(point, transform);
                return new(moved.X, moved.Y);
            }
        }

        private static Rect Rectangle(FixedPageRect bounds) => new(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
    }
}
