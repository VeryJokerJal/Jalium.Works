using System.Numerics;
using System.Runtime.CompilerServices;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal sealed class FixedRasterSurface
{
    private const int VerticalSamples = 4;
    private const int MaximumEdges = 300_000;
    internal const int MaximumWork = 50_000_000;
    private const int MaximumCachedPaths = 4_096;
    private int _remainingWork = MaximumWork;
    private readonly byte[] _pixels;
    private readonly int _width, _height;
    private readonly ConditionalWeakTable<FixedPathSegment[], LocalPathBounds> _pathBounds = new();
    private FixedRasterSurface? _pictureLayer;
    private int _cachedPaths;
    private int _left, _top, _right, _bottom;

    // Device coordinates are global. The origin controls only which pixels this surface stores.
    internal FixedRasterSurface(int width, int height, int originX = 0, int originY = 0)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "光栅图块尺寸无效。");
        _width = width;
        _height = height;
        MoveTo(originX, originY);
        _pixels = new byte[checked(width * height * 4)];
    }

    internal ReadOnlySpan<byte> Pixels => _pixels;

    // Borrowed only until the next draw; never publish the frame buffer as an immutable asset.
    internal DecodedRaster BorrowImage() => new(_width, _height, _pixels, true);

    internal void CompositeLayer(FixedRasterSurface layer, double opacity, CancellationToken token)
    {
        if (_width != layer._width || _height != layer._height) throw new ArgumentException(nameof(layer));
        int amount = Math.Clamp((int)Math.Round(opacity * 255), 0, 255);
        if (amount == 0) return;
        var source = layer._pixels;
        for (int i = 0; i < source.Length; i += 4)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int alpha = (source[i + 3] * amount + 127) / 255;
            if (alpha > 0)
                Blend(i, (uint)(source[i] << 16 | source[i + 1] << 8 | source[i + 2]), alpha);
        }
    }

    internal void MoveTo(int originX, int originY)
    {
        if ((long)originX + _width > int.MaxValue || (long)originY + _height > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(originX), "光栅图块像素坐标无效。");
        _left = originX;
        _top = originY;
        _right = originX + _width;
        _bottom = originY + _height;
    }

    internal void Clear(uint argb)
    {
        _remainingWork = MaximumWork;
        if (argb == 0)
        {
            Array.Clear(_pixels);
            return;
        }
        byte red = (byte)(argb >> 16), green = (byte)(argb >> 8), blue = (byte)argb, alpha = (byte)(argb >> 24);
        for (int offset = 0; offset < _pixels.Length; offset += 4)
        {
            _pixels[offset] = red;
            _pixels[offset + 1] = green;
            _pixels[offset + 2] = blue;
            _pixels[offset + 3] = alpha;
        }
    }

    internal void DrawPath(ReadOnlySpan<FixedPathSegment> path, Matrix3x2 transform, uint? fill, SlideSvgStroke? stroke,
        bool evenOdd, RasterClip clip = default)
    {
        if (path.IsEmpty || clip.IsEmpty || fill is null && stroke is null) return;
        DrawPath(path, LocalPathBounds.Read(path), transform, fill, stroke, evenOdd, clip);
    }

    // Retained scenes treat the parsed arrays as immutable and submit the same arrays for every tile.
    internal void DrawPath(FixedPathSegment[] path, Matrix3x2 transform, uint? fill, SlideSvgStroke? stroke,
        bool evenOdd, RasterClip clip = default)
    {
        if (path is null or { Length: 0 } || clip.IsEmpty || fill is null && stroke is null) return;
        if (!_pathBounds.TryGetValue(path, out var bounds))
        {
            bounds = LocalPathBounds.Read(path);
            if (_cachedPaths < MaximumCachedPaths)
            {
                _pathBounds.Add(path, bounds);
                _cachedPaths++;
            }
        }
        DrawPath(path, bounds, transform, fill, stroke, evenOdd, clip);
    }

    internal void DrawPaths(GraphicsSlidePath[] paths, Matrix3x2 transform, RasterClip clip, byte opacity)
    {
        if (paths.Length == 0 || opacity == 0 || clip.IsEmpty) return;
        var bounds = clip.Bounds;
        if (_left >= bounds.Right || _top >= bounds.Bottom || _right <= bounds.Left || _bottom <= bounds.Top) return;

        var target = this;
        var pathClip = clip;
        if (opacity < 255)
        {
            // The tile-sized layer composites overlapping SVG paths before the picture's opacity and mask are applied.
            target = _pictureLayer ??= new(_width, _height);
            target.MoveTo(_left, _top);
            target.Clear(0);
            target._remainingWork = _remainingWork;
            pathClip = clip.EnclosingPixels();
        }
        foreach (var path in paths)
            target.DrawPath(path.Segments, path.Transform * transform, path.Fill, path.Stroke, path.EvenOdd, pathClip);
        if (opacity == 255) return;

        _remainingWork = target._remainingWork;
        DrawImage(new(_width, _height, target._pixels, HasAlpha: true), Matrix3x2.CreateTranslation(_left, _top), clip, opacity);
    }

    private void DrawPath(ReadOnlySpan<FixedPathSegment> path, LocalPathBounds bounds, Matrix3x2 transform, uint? fill,
        SlideSvgStroke? stroke, bool evenOdd, RasterClip clip)
    {
        RasterPoint.CheckTransform(transform);
        var region = clip.Bounds;
        if (!bounds.CouldDraw(transform, stroke, Math.Max(_left, region.Left), Math.Max(_top, region.Top),
                Math.Min(_right, region.Right), Math.Min(_bottom, region.Bottom))) return;
        if (stroke is null && fill is { } rectangleColor && TryPixelRectangle(path, transform, clip, out var rectangle))
        {
            FillPixelRectangle(rectangle, rectangleColor);
            return;
        }
        var contours = FixedDrawingPath.Flatten(path, transform, MaximumEdges);
        if (fill is { } color) Fill(contours, transform, color, evenOdd, clip);
        if (stroke is { Width: > 0 } line) Fill(Stroke(contours, transform, line), transform, line.Argb, false, clip);
    }

    /// <summary>Bounds the work of drawing the path in any tile up to the given size.</summary>
    internal static long EstimatePathTileWork(ReadOnlySpan<FixedPathSegment> path, Matrix3x2 transform, uint? fill,
        SlideSvgStroke? stroke, int maxTileWidth, int maxTileHeight, RasterClip clip = default)
    {
        if (maxTileWidth < 1 || maxTileHeight < 1) throw new ArgumentOutOfRangeException(nameof(maxTileWidth));
        bool filled = (fill.GetValueOrDefault() >> 24) != 0;
        bool stroked = stroke is { Width: > 0 } line && (line.Argb >> 24) != 0;
        if (path.IsEmpty || clip.IsEmpty || !filled && !stroked) return 0;
        RasterPoint.CheckTransform(transform);
        if (!stroked && TryPixelRectangle(path, transform, clip, out var rectangle))
            return (long)(Math.Min(maxTileWidth, Math.Max(0, rectangle.Right - rectangle.Left)) *
                Math.Min(maxTileHeight, Math.Max(0, rectangle.Bottom - rectangle.Top)));
        try
        {
            var region = clip.Bounds;
            if (!LocalPathBounds.Read(path).CouldDraw(transform, stroke, region.Left, region.Top, region.Right, region.Bottom)) return 0;
            var contours = FixedDrawingPath.Flatten(path, transform, MaximumEdges);
            long work = contours.Sum(contour => (long)contour.Points.Count) + clip.MaskWork(maxTileHeight);
            if (filled) work += EstimateFillTileWork(contours, transform, region, maxTileWidth, maxTileHeight);
            if (stroked && work <= MaximumWork)
                work += EstimateFillTileWork(Stroke(contours, transform, stroke!), transform, region, maxTileWidth, maxTileHeight);
            return Math.Min(MaximumWork + 1L, work);
        }
        catch (InvalidDataException)
        {
            return MaximumWork + 1L;
        }
    }

    private static bool TryPixelRectangle(ReadOnlySpan<FixedPathSegment> path, Matrix3x2 transform, RasterClip clip,
        out RasterBounds bounds)
    {
        bounds = default;
        if (transform.M12 != 0 || transform.M21 != 0 || !clip.IsAxisAlignedRectangle ||
            path.Length != 5 || path[0].Verb != FixedPathVerb.Move || path[1].Verb != FixedPathVerb.Line ||
            path[2].Verb != FixedPathVerb.Line || path[3].Verb != FixedPathVerb.Line || path[4].Verb != FixedPathVerb.Close)
            return false;
        var first = path[0].End;
        var opposite = path[2].End;
        if (path[1].End != new Vector2(opposite.X, first.Y) || path[3].End != new Vector2(first.X, opposite.Y))
            return false;
        var start = RasterPoint.Transform(first, transform);
        var end = RasterPoint.Transform(opposite, transform);
        var region = clip.Bounds;
        bounds = new(Math.Max(region.Left, Math.Min(start.X, end.X)), Math.Max(region.Top, Math.Min(start.Y, end.Y)),
            Math.Min(region.Right, Math.Max(start.X, end.X)), Math.Min(region.Bottom, Math.Max(start.Y, end.Y)));
        return IsInteger(bounds.Left) && IsInteger(bounds.Top) && IsInteger(bounds.Right) && IsInteger(bounds.Bottom);

        static bool IsInteger(double value) => double.IsFinite(value) && value == Math.Truncate(value);
    }

    private void FillPixelRectangle(RasterBounds bounds, uint color)
    {
        int alpha = (byte)(color >> 24);
        if (alpha == 0) return;
        int left = FloorX(bounds.Left), right = CeilingX(bounds.Right);
        int top = FloorY(bounds.Top), bottom = CeilingY(bounds.Bottom);
        if (left >= right || top >= bottom) return;
        Spend((right - left) * (bottom - top));
        uint rgba = color & 0xff00ff00u | (color & 0xff) << 16 | (color >> 16 & 0xff);
        if (!BitConverter.IsLittleEndian) rgba = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(rgba);
        for (int row = top; row < bottom; row++)
        {
            int start = PixelOffset(left, row), length = 4 * (right - left);
            if (alpha == 255)
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(_pixels.AsSpan(start, length)).Fill(rgba);
            else
                for (int at = start; at < start + length; at += 4) Blend(at, color, alpha);
        }
    }

    private static long EstimateFillTileWork(List<FixedPathContour> contours, Matrix3x2 transform, RasterBounds region,
        int maxTileWidth, int maxTileHeight)
    {
        double left = double.PositiveInfinity, top = double.PositiveInfinity;
        double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
        int vertices = 0, edges = 0;
        long activeVisits = 0, maximumRows = (long)maxTileHeight * VerticalSamples;
        foreach (var contour in contours)
        {
            var previous = RasterPoint.Transform(contour.Points[^1], transform);
            foreach (var point in contour.Points)
            {
                var current = RasterPoint.Transform(point, transform);
                if (!current.IsFinite) return MaximumWork + 1L;
                vertices++;
                left = Math.Min(left, current.X); top = Math.Min(top, current.Y);
                right = Math.Max(right, current.X); bottom = Math.Max(bottom, current.Y);
                if (previous.Y != current.Y)
                {
                    edges++;
                    double lower = Math.Max(region.Top, Math.Min(previous.Y, current.Y));
                    double upper = Math.Min(region.Bottom, Math.Max(previous.Y, current.Y));
                    if (upper > lower)
                        activeVisits += (long)Math.Min(maximumRows, Math.Ceiling((upper - lower) * VerticalSamples) + 1);
                }
                previous = current;
            }
        }
        left = Math.Max(left, region.Left); top = Math.Max(top, region.Top);
        right = Math.Min(right, region.Right); bottom = Math.Min(bottom, region.Bottom);
        if (edges == 0 || left >= right || top >= bottom) return vertices;
        long width = (long)Math.Min(maxTileWidth, Math.Ceiling(right) - Math.Floor(left));
        long height = (long)Math.Min(maxTileHeight, Math.Ceiling(bottom) - Math.Floor(top));
        long area = width * height;
        // In each subrow the disjoint intervals cover at most one row of pixels, plus one rounded pixel per interval.
        // There are at most as many intervals as active edges, which are also visited to create the crossings.
        return area > MaximumWork ? MaximumWork + 1L : Math.Min(MaximumWork + 1L,
            vertices + edges + activeVisits * 2 + area * (VerticalSamples + 1));
    }

    internal void DrawImage(DecodedRaster image, Matrix3x2 pixelToDevice, RasterClip clip = default, byte opacity = 255)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Width < 1 || image.Height < 1 || (long)image.Width * image.Height != image.Pixels.Length / 4 ||
            image.Pixels.Length % 4 != 0)
            throw new ArgumentException("光栅图像的像素缓冲区无效。", nameof(image));
        RasterPoint.CheckTransform(pixelToDevice);
        if (opacity == 0 || clip.IsEmpty || !ImageSampler.TryCreate(image, pixelToDevice, out var sampler)) return;
        var footprint = RasterClip.Rectangle(0, 0, image.Width, image.Height, pixelToDevice).Intersect(clip);
        if (footprint.IsEmpty) return;
        var bounds = footprint.Bounds;
        int firstX = FloorX(bounds.Left), lastX = CeilingX(bounds.Right);
        int firstY = FloorY(bounds.Top), lastY = CeilingY(bounds.Bottom);
        if (firstX >= lastX || firstY >= lastY) return;

        double alpha = opacity / 255d;
        if (footprint.MaskEdges > 0)
        {
            DrawClippedImage(sampler, footprint, firstX, lastX, firstY, lastY, alpha);
            return;
        }
        Span<(double Left, double Right)> subrows = stackalloc (double, double)[VerticalSamples];
        for (int y = firstY; y < lastY; y++)
        {
            double solidLeft = double.NegativeInfinity, solidRight = double.PositiveInfinity;
            for (int sub = 0; sub < VerticalSamples; sub++)
            {
                var interval = footprint.TryInterval(SubrowY(y, sub), out double left, out double right)
                    ? (left, right) : (double.PositiveInfinity, double.NegativeInfinity);
                subrows[sub] = interval;
                solidLeft = Math.Max(solidLeft, interval.Item1);
                solidRight = Math.Min(solidRight, interval.Item2);
            }
            Spend(lastX - firstX);
            for (int x = firstX; x < lastX; x++)
            {
                int offset = PixelOffset(x, y);
                if (x >= solidLeft && (double)x + 1 <= solidRight)
                {
                    Composite(offset, sampler.Sample(x + .5, y + .5), alpha);
                    continue;
                }
                double area = 0, centerX = 0, centerY = 0;
                for (int sub = 0; sub < VerticalSamples; sub++)
                {
                    var interval = subrows[sub];
                    double left = Math.Max(x, interval.Left), right = Math.Min((double)x + 1, interval.Right);
                    double amount = right - left;
                    if (amount <= 0) continue;
                    area += amount;
                    centerX += amount * (left + right) * .5;
                    centerY += amount * SubrowY(y, sub);
                }
                if (area > 0) Composite(offset, sampler.Sample(centerX / area, centerY / area), alpha * area / VerticalSamples);
            }
        }
    }

    private void DrawClippedImage(ImageSampler sampler, RasterClip clip,
        int firstX, int lastX, int firstY, int lastY, double alpha)
    {
        var rows = new RasterClip.MaskRows(clip);
        var coverage = new PixelCoverage[lastX - firstX];
        for (int y = firstY; y < lastY; y++)
        {
            for (int sample = 0; sample < VerticalSamples; sample++)
            {
                double sampleY = SubrowY(y, sample);
                if (!clip.TryInterval(sampleY, out double left, out double right)) continue;
                Spend(clip.MaskEdges);
                foreach (var span in rows.At(sampleY, left, right))
                {
                    int from = Math.Max(firstX, FloorX(span.Left)), to = Math.Min(lastX, CeilingX(span.Right));
                    if (from >= to) continue;
                    Spend(to - from);
                    for (int x = from; x < to; x++)
                    {
                        double start = Math.Max(x, span.Left), end = Math.Min(x + 1d, span.Right);
                        double amount = end - start;
                        ref var pixel = ref coverage[x - firstX];
                        pixel.Area += amount;
                        pixel.X += amount * (start + end) / 2;
                        pixel.Y += amount * sampleY;
                    }
                }
            }
            Spend(coverage.Length);
            for (int index = 0; index < coverage.Length; index++)
            {
                var pixel = coverage[index];
                if (pixel.Area > 0)
                    Composite(PixelOffset(firstX + index, y), sampler.Sample(pixel.X / pixel.Area, pixel.Y / pixel.Area),
                        alpha * pixel.Area / VerticalSamples);
            }
            Array.Clear(coverage);
        }
    }

    private static List<FixedPathContour> Stroke(List<FixedPathContour> contours, Matrix3x2 transform, SlideSvgStroke stroke)
    {
        var regions = new List<FixedPathContour>();
        float radius = stroke.Width * .5f;
        float scale = MathF.Max(new Vector2(transform.M11, transform.M12).Length(), new Vector2(transform.M21, transform.M22).Length());
        int edges = 0;
        foreach (var contour in contours)
        {
            var points = contour.Points;
            int count = 1;
            for (int i = 1; i < points.Count; i++)
                if (points[i] != points[count - 1]) points[count++] = points[i];
            if (contour.Closed && count > 1 && points[0] == points[count - 1]) count--;
            if (count == 1)
            {
                if (stroke.Cap == SlideSvgLineCap.Round) Round(points[0]);
                else if (stroke.Cap == SlideSvgLineCap.Square)
                    Add([points[0] + new Vector2(-radius, -radius), points[0] + new Vector2(radius, -radius),
                        points[0] + new Vector2(radius, radius), points[0] + new Vector2(-radius, radius)]);
                continue;
            }
            int segments = contour.Closed ? count : count - 1;
            var normals = new Vector2[segments];
            for (int i = 0; i < segments; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % count];
                var unit = Vector2.Normalize(b - a);
                var normal = new Vector2(-unit.Y, unit.X) * radius;
                normals[i] = normal;
                if (!contour.Closed && stroke.Cap == SlideSvgLineCap.Square)
                {
                    if (i == 0) a -= unit * radius;
                    if (i == segments - 1) b += unit * radius;
                }
                Add([a - normal, b - normal, b + normal, a + normal]);
            }
            for (int i = contour.Closed ? 0 : 1; i < segments; i++)
            {
                var n0 = normals[(i + segments - 1) % segments];
                var n1 = normals[i];
                var joint = points[i];
                float turn = Cross(n0, n1);
                if (MathF.Abs(turn) <= radius * radius * 1e-6f)
                {
                    if (stroke.Join == SlideSvgLineJoin.Round && Vector2.Dot(n0, n1) < 0) Round(joint);
                    continue;
                }
                if (stroke.Join == SlideSvgLineJoin.Round)
                {
                    Round(joint);
                    continue;
                }
                float side = turn > 0 ? -1 : 1;
                var a = joint + side * n0;
                var b = joint + side * n1;
                float denominator = radius * radius + Vector2.Dot(n0, n1);
                if (stroke.Join == SlideSvgLineJoin.Miter && denominator > 0)
                {
                    var miter = (n0 + n1) * (side * radius * radius / denominator);
                    float limit = stroke.Miter * radius;
                    if (miter.LengthSquared() <= limit * limit)
                    {
                        Add([joint, a, joint + miter, b]);
                        continue;
                    }
                }
                Add([joint, a, b]);
            }
            if (!contour.Closed && stroke.Cap == SlideSvgLineCap.Round)
            {
                Round(points[0]);
                Round(points[count - 1]);
            }
        }
        return regions;

        void Add(List<Vector2> points)
        {
            edges += points.Count;
            if (edges > MaximumEdges) throw new InvalidDataException("描边轮廓超出绘图预算。");
            if (Cross(points[1] - points[0], points[2] - points[0]) < 0) points.Reverse();
            regions.Add(new(points, true));
        }

        void Round(Vector2 center)
        {
            // Bound the sagitta of the circle in device pixels.
            int count = (int)Math.Clamp(Math.Ceiling(Math.PI * Math.Sqrt(Math.Max(0, radius * scale / .24f))), 12, 256);
            var points = new List<Vector2>(count);
            for (int i = 0; i < count; i++)
            {
                float angle = i * MathF.Tau / count;
                points.Add(center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius);
            }
            Add(points);
        }
    }

    private void Fill(List<FixedPathContour> contours, Matrix3x2 transform, uint color, bool evenOdd, RasterClip clip)
    {
        byte alpha = (byte)(color >> 24);
        if (alpha == 0) return;
        var edges = new List<Edge>();
        double left = double.PositiveInfinity, right = double.NegativeInfinity;
        foreach (var contour in contours)
        {
            var from = RasterPoint.Transform(contour.Points[^1], transform);
            foreach (var point in contour.Points)
            {
                var to = RasterPoint.Transform(point, transform);
                if (!to.IsFinite) throw new InvalidDataException("绘图坐标无效。");
                left = Math.Min(left, to.X);
                right = Math.Max(right, to.X);
                if (from.Y != to.Y)
                {
                    var low = from.Y < to.Y ? from : to;
                    var high = from.Y < to.Y ? to : from;
                    if (high.Y > _top && low.Y < _bottom)
                        edges.Add(new(low.X, low.Y, high.Y, (high.X - low.X) / (high.Y - low.Y), from.Y < to.Y ? 1 : -1));
                }
                from = to;
            }
        }
        if (edges.Count == 0 || left >= _right || right <= _left) return;
        Spend(edges.Count);
        edges.Sort(static (a, b) => a.StartY.CompareTo(b.StartY));
        var bounds = clip.Bounds;
        int x0 = FloorX(Math.Max(left, bounds.Left)), x1 = CeilingX(Math.Min(right, bounds.Right));
        int firstRow = FloorY(Math.Max(edges[0].StartY, bounds.Top));
        int lastRow = CeilingY(Math.Min(edges.Max(edge => edge.EndY), bounds.Bottom));
        if (x0 >= x1 || firstRow >= lastRow) return;
        var active = new List<Edge>();
        var hits = new List<Crossing>();
        var coverage = new float[x1 - x0];
        var rows = clip.MaskEdges > 0 ? new RasterClip.MaskRows(clip) : null;
        int next = 0;
        for (int y = firstRow; y < lastRow; y++)
        {
            for (int sub = 0; sub < VerticalSamples; sub++)
            {
                double sampleY = SubrowY(y, sub);
                if (!clip.TryInterval(sampleY, out double clipLeft, out double clipRight)) continue;
                Spend(clip.MaskEdges);
                var spans = rows?.At(sampleY, clipLeft, clipRight);
                if (spans is { Count: 0 }) continue;
                while (next < edges.Count && edges[next].StartY <= sampleY) active.Add(edges[next++]);
                active.RemoveAll(edge => edge.EndY <= sampleY);
                Spend(active.Count);
                hits.Clear();
                foreach (var edge in active)
                    hits.Add(new(edge.StartX + (sampleY - edge.StartY) * edge.Slope, edge.Direction));
                hits.Sort(static (a, b) => a.X.CompareTo(b.X));
                int winding = 0;
                double start = 0;
                foreach (var hit in hits)
                {
                    if (Inside(winding))
                    {
                        if (spans is null) AddSpan(Math.Max(start, clipLeft), Math.Min(hit.X, clipRight));
                        else
                            foreach (var span in spans) AddSpan(Math.Max(start, span.Left), Math.Min(hit.X, span.Right));
                    }
                    start = hit.X;
                    winding += hit.Direction;
                }
            }
            Spend(coverage.Length);
            for (int x = x0; x < x1; x++)
            {
                int opacity = (int)MathF.Round(alpha * coverage[x - x0] / VerticalSamples);
                if (opacity != 0) Blend(PixelOffset(x, y), color, opacity);
            }
            Array.Clear(coverage);
        }

        bool Inside(int winding) => evenOdd ? (winding & 1) != 0 : winding != 0;

        void AddSpan(double start, double end)
        {
            start = Math.Clamp(start, x0, x1);
            end = Math.Clamp(end, x0, x1);
            if (start >= end) return;
            int first = (int)Math.Floor(start), last = (int)Math.Ceiling(end);
            Spend(last - first);
            for (int x = first; x < last; x++)
                coverage[x - x0] += (float)(Math.Min(x + 1, end) - Math.Max(x, start));
        }
    }

    private static double SubrowY(int fullPageRow, int subrow) => fullPageRow + (subrow + .5) / VerticalSamples;
    private int PixelOffset(int x, int y) => ((y - _top) * _width + (x - _left)) * 4;
    private int FloorX(double x) => (int)Math.Floor(Math.Clamp(x, _left, _right));
    private int CeilingX(double x) => (int)Math.Ceiling(Math.Clamp(x, _left, _right));
    private int FloorY(double y) => (int)Math.Floor(Math.Clamp(y, _top, _bottom));
    private int CeilingY(double y) => (int)Math.Ceiling(Math.Clamp(y, _top, _bottom));

    private void Spend(int operations)
    {
        _remainingWork -= operations;
        if (_remainingWork < 0) throw new InvalidDataException("页面超出光栅绘图预算。");
    }

    private void Blend(int offset, uint color, int alpha)
    {
        int dstFactor = _pixels[offset + 3] * (255 - alpha);
        int combined = alpha * 255 + dstFactor;
        _pixels[offset] = Channel((byte)(color >> 16), _pixels[offset]);
        _pixels[offset + 1] = Channel((byte)(color >> 8), _pixels[offset + 1]);
        _pixels[offset + 2] = Channel((byte)color, _pixels[offset + 2]);
        _pixels[offset + 3] = (byte)((combined + 127) / 255);

        byte Channel(byte source, byte dest) => (byte)((source * alpha * 255 + dest * dstFactor + combined / 2) / combined);
    }

    private void Composite(int offset, PremultipliedPixel source, double coverage)
    {
        double alpha = source.Alpha * coverage;
        if (alpha <= 0) return;
        double destinationAlpha = _pixels[offset + 3] * (1 - alpha / 255);
        double combined = alpha + destinationAlpha;
        byte resultAlpha = ColorByte(combined);
        if (resultAlpha == 0) return;
        _pixels[offset] = Channel(source.Red, _pixels[offset]);
        _pixels[offset + 1] = Channel(source.Green, _pixels[offset + 1]);
        _pixels[offset + 2] = Channel(source.Blue, _pixels[offset + 2]);
        _pixels[offset + 3] = resultAlpha;

        byte Channel(double color, byte destination) => ColorByte((color * coverage + destination * destinationAlpha) / combined);
    }

    private static byte ColorByte(double channel) => (byte)Math.Clamp(Math.Floor(channel + .5), 0, 255);

    private readonly record struct PremultipliedPixel(double Red, double Green, double Blue, double Alpha)
    {
        internal static PremultipliedPixel Read(byte[] pixels, int offset)
        {
            int opacity = pixels[offset + 3];
            return new(pixels[offset] * opacity, pixels[offset + 1] * opacity, pixels[offset + 2] * opacity, opacity);
        }

        internal static PremultipliedPixel Interpolate(PremultipliedPixel a, PremultipliedPixel b, double fraction) =>
            new(a.Red + (b.Red - a.Red) * fraction, a.Green + (b.Green - a.Green) * fraction,
                a.Blue + (b.Blue - a.Blue) * fraction, a.Alpha + (b.Alpha - a.Alpha) * fraction);
    }

    private readonly record struct ImageSampler(DecodedRaster Image, double Tx, double Ty, double Ux, double Uy, double Vx, double Vy)
    {
        internal static bool TryCreate(DecodedRaster image, Matrix3x2 transform, out ImageSampler sampler)
        {
            double determinant = (double)transform.M11 * transform.M22 - (double)transform.M12 * transform.M21;
            if (determinant == 0)
            {
                sampler = default;
                return false;
            }
            sampler = new(image, transform.M31, transform.M32, transform.M22 / determinant, -transform.M21 / determinant,
                -transform.M12 / determinant, transform.M11 / determinant);
            return true;
        }

        internal PremultipliedPixel Sample(double globalX, double globalY)
        {
            double dx = globalX - Tx, dy = globalY - Ty;
            double u = Math.Clamp(dx * Ux + dy * Uy - .5, 0, Image.Width - 1);
            double v = Math.Clamp(dx * Vx + dy * Vy - .5, 0, Image.Height - 1);
            int x = (int)u, y = (int)v;
            double fx = u - x, fy = v - y;
            int offset = (y * Image.Width + x) * 4;
            var first = PremultipliedPixel.Read(Image.Pixels, offset);
            if (fx == 0 && fy == 0) return first;
            int nextX = x + 1 < Image.Width ? 4 : 0;
            int nextY = y + 1 < Image.Height ? Image.Width * 4 : 0;
            var right = PremultipliedPixel.Read(Image.Pixels, offset + nextX);
            var below = PremultipliedPixel.Read(Image.Pixels, offset + nextY);
            var diagonal = PremultipliedPixel.Read(Image.Pixels, offset + nextX + nextY);
            return PremultipliedPixel.Interpolate(PremultipliedPixel.Interpolate(first, right, fx),
                PremultipliedPixel.Interpolate(below, diagonal, fx), fy);
        }
    }

    private sealed record LocalPathBounds(double Left, double Top, double Right, double Bottom)
    {
        internal static LocalPathBounds Read(ReadOnlySpan<FixedPathSegment> path)
        {
            double left = double.PositiveInfinity, top = double.PositiveInfinity;
            double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
            foreach (var segment in path)
            {
                Add(segment.End);
                if (segment.Verb == FixedPathVerb.Cubic)
                {
                    Add(segment.Control1);
                    Add(segment.Control2);
                }
            }
            return new(left, top, right, bottom);

            void Add(Vector2 point)
            {
                if (!float.IsFinite(point.X) || !float.IsFinite(point.Y))
                    throw new InvalidDataException("绘图坐标无效。");
                left = Math.Min(left, point.X); top = Math.Min(top, point.Y);
                right = Math.Max(right, point.X); bottom = Math.Max(bottom, point.Y);
            }
        }

        internal bool CouldDraw(Matrix3x2 transform, SlideSvgStroke? stroke, double minX, double minY, double maxX, double maxY)
        {
            if (!(minX < maxX && minY < maxY)) return false;
            // Each curve is contained by its control-point box. Expand for round and square caps and miter extensions.
            double padding = stroke is { Width: > 0 } line ? line.Width / 2d * Math.Max(2, line.Miter) : 0;
            double xScaleMin = Math.Min((Left - padding) * transform.M11, (Right + padding) * transform.M11);
            double xScaleMax = Math.Max((Left - padding) * transform.M11, (Right + padding) * transform.M11);
            double xSkewMin = Math.Min((Top - padding) * transform.M21, (Bottom + padding) * transform.M21);
            double xSkewMax = Math.Max((Top - padding) * transform.M21, (Bottom + padding) * transform.M21);
            double ySkewMin = Math.Min((Left - padding) * transform.M12, (Right + padding) * transform.M12);
            double ySkewMax = Math.Max((Left - padding) * transform.M12, (Right + padding) * transform.M12);
            double yScaleMin = Math.Min((Top - padding) * transform.M22, (Bottom + padding) * transform.M22);
            double yScaleMax = Math.Max((Top - padding) * transform.M22, (Bottom + padding) * transform.M22);
            return xScaleMin + xSkewMin + transform.M31 < maxX && xScaleMax + xSkewMax + transform.M31 > minX &&
                ySkewMin + yScaleMin + transform.M32 < maxY && ySkewMax + yScaleMax + transform.M32 > minY;
        }
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private struct PixelCoverage { internal double Area, X, Y; }
    private readonly record struct Edge(double StartX, double StartY, double EndY, double Slope, int Direction);
    private readonly record struct Crossing(double X, int Direction);
}

/// <summary>A convex clip and optional outline masks in full-page device-pixel coordinates.</summary>
internal readonly struct RasterClip
{
    private static readonly RasterClip Empty = new([]);
    private readonly RasterPoint[]? _vertices;
    private readonly EllipseInterval[]? _ellipses;
    private readonly MaskEdge[][]? _masks;
    private readonly RasterBounds _bounds;

    private RasterClip(RasterPoint[] points, EllipseInterval[]? ellipses = null, MaskEdge[][]? masks = null)
    {
        _vertices = points;
        _ellipses = ellipses;
        _masks = masks;
        MaskEdges = masks?.Sum(edges => edges.Length) ?? 0;
        _bounds = points.Length == 0 ? default : new(points.Min(point => point.X), points.Min(point => point.Y),
            points.Max(point => point.X), points.Max(point => point.Y));
    }

    internal bool IsEmpty => _vertices is { Length: 0 };
    internal bool IsAxisAlignedRectangle
    {
        get
        {
            if (_vertices is null) return true;
            if (_ellipses is not null || _masks is not null || _vertices.Length != 4) return false;
            foreach (var point in _vertices)
                if (point.X != _bounds.Left && point.X != _bounds.Right || point.Y != _bounds.Top && point.Y != _bounds.Bottom)
                    return false;
            return true;
        }
    }
    internal RasterBounds Bounds => _vertices is null
        ? new(double.NegativeInfinity, double.NegativeInfinity, double.PositiveInfinity, double.PositiveInfinity)
        : _bounds;
    internal int MaskEdges { get; }
    internal long MaskWork(int rows) => (long)MaskEdges * rows * 4;

    internal RasterClip EnclosingPixels()
    {
        if (_vertices is null || IsEmpty) return this;
        double left = Math.Floor(_bounds.Left), top = Math.Floor(_bounds.Top);
        return Rectangle(left, top, Math.Ceiling(_bounds.Right) - left, Math.Ceiling(_bounds.Bottom) - top, Matrix3x2.Identity);
    }

    internal static RasterClip Rectangle(double left, double top, double width, double height, Matrix3x2 transform)
    {
        RasterPoint.CheckTransform(transform);
        if (!double.IsFinite(left) || !double.IsFinite(top) || !double.IsFinite(width) || !double.IsFinite(height))
            throw new ArgumentException("裁剪区域坐标无效。");
        if (width <= 0 || height <= 0) return Empty;
        double right = left + width, bottom = top + height;
        return Create([
            RasterPoint.Transform(left, top, transform), RasterPoint.Transform(right, top, transform),
            RasterPoint.Transform(right, bottom, transform), RasterPoint.Transform(left, bottom, transform)
        ]);
    }

    internal static RasterClip Ellipse(double left, double top, double width, double height, Matrix3x2 transform)
    {
        RasterPoint.CheckTransform(transform);
        if (width <= 0 || height <= 0) return Empty;
        var center = RasterPoint.Transform(left + width / 2, top + height / 2, transform);
        double ax = width / 2 * transform.M11, ay = width / 2 * transform.M12;
        double bx = height / 2 * transform.M21, by = height / 2 * transform.M22;
        double radiusX = Math.Sqrt(ax * ax + bx * bx), radiusY = Math.Sqrt(ay * ay + by * by);
        if (radiusY == 0) return Empty;
        double halfWidth = Math.Abs(ax * by - ay * bx) / radiusY;
        if (halfWidth == 0) return Empty;
        var box = Rectangle(center.X - radiusX, center.Y - radiusY, radiusX * 2, radiusY * 2, Matrix3x2.Identity);
        // The interval of an affine ellipse at a fixed Y is itself centered on an affine function of Y.
        return new(box._vertices!, [new(center, radiusY, halfWidth, (ax * ay + bx * by) / radiusY)]);
    }

    internal static RasterClip Outline(FixedPathSegment[] segments, Matrix3x2 transform)
    {
        RasterPoint.CheckTransform(transform);
        var edges = new List<MaskEdge>();
        double left = double.PositiveInfinity, top = double.PositiveInfinity;
        double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
        foreach (var contour in FixedDrawingPath.Flatten(segments, transform, 32_768))
        {
            var previous = RasterPoint.Transform(contour.Points[^1], transform);
            foreach (var point in contour.Points)
            {
                var current = RasterPoint.Transform(point, transform);
                if (!current.IsFinite) throw new InvalidDataException("裁剪轮廓坐标无效。");
                left = Math.Min(left, current.X);
                top = Math.Min(top, current.Y);
                right = Math.Max(right, current.X);
                bottom = Math.Max(bottom, current.Y);
                if (previous.Y != current.Y)
                {
                    bool down = previous.Y < current.Y;
                    var first = down ? previous : current;
                    var last = down ? current : previous;
                    edges.Add(new(first, last.Y, (last.X - first.X) / (last.Y - first.Y), down ? 1 : -1));
                }
                previous = current;
            }
        }
        if (edges.Count == 0 || left >= right || top >= bottom) return Empty;
        var box = Rectangle(left, top, right - left, bottom - top, Matrix3x2.Identity);
        return new(box._vertices!, masks: [edges.ToArray()]);
    }

    /// <summary>Creates a clip from convex polygon vertices ordered around its perimeter.</summary>
    internal static RasterClip Polygon(ReadOnlySpan<Vector2> vertices)
    {
        if (vertices.Length > 64) throw new ArgumentException("裁剪多边形顶点过多。", nameof(vertices));
        var points = new RasterPoint[vertices.Length];
        for (int index = 0; index < vertices.Length; index++) points[index] = new(vertices[index].X, vertices[index].Y);
        var clip = Create(points);
        if (clip.IsEmpty) return clip;
        for (int edge = 0; edge < points.Length; edge++)
        {
            var first = points[edge];
            var second = points[(edge + 1) % points.Length];
            foreach (var point in points)
                if (Side(first, second, point) < 0)
                    throw new ArgumentException("裁剪区域需要有序凸多边形。", nameof(vertices));
        }
        return clip;
    }

    internal RasterClip Intersect(RasterClip other)
    {
        if (_vertices is null) return other;
        if (other._vertices is null) return this;
        if (IsEmpty || other.IsEmpty) return Empty;
        var current = new List<RasterPoint>(_vertices);
        var next = new List<RasterPoint>(Math.Max(current.Count, other._vertices.Length));
        for (int edge = 0; edge < other._vertices.Length && current.Count > 0; edge++)
        {
            var first = other._vertices[edge];
            var second = other._vertices[(edge + 1) % other._vertices.Length];
            var previous = current[^1];
            double previousSide = Side(first, second, previous);
            foreach (var point in current)
            {
                double currentSide = Side(first, second, point);
                if ((currentSide < 0) != (previousSide < 0))
                {
                    double t = previousSide / (previousSide - currentSide);
                    Add(new(previous.X + (point.X - previous.X) * t, previous.Y + (point.Y - previous.Y) * t));
                }
                if (currentSide >= 0) Add(point);
                previous = point;
                previousSide = currentSide;
            }
            if (next.Count > 1 && next[0] == next[^1]) next.RemoveAt(next.Count - 1);
            (current, next) = (next, current);
            next.Clear();
        }
        var ellipses = _ellipses is null ? other._ellipses : other._ellipses is null ? _ellipses : [.. _ellipses, .. other._ellipses];
        var masks = _masks is null ? other._masks : other._masks is null ? _masks : [.. _masks, .. other._masks];
        return Create(current.ToArray(), ellipses, masks);

        void Add(RasterPoint point)
        {
            if (next.Count >= 256) throw new InvalidDataException("合并裁剪区域超出顶点预算。");
            if (next.Count == 0 || next[^1] != point) next.Add(point);
        }
    }

    internal bool TryInterval(double y, out double left, out double right)
    {
        if (_vertices is null)
        {
            left = double.NegativeInfinity;
            right = double.PositiveInfinity;
            return true;
        }
        left = double.PositiveInfinity;
        right = double.NegativeInfinity;
        if (IsEmpty || y < _bounds.Top || y >= _bounds.Bottom) return false;
        var previous = _vertices[^1];
        foreach (var point in _vertices)
        {
            if ((previous.Y <= y) != (point.Y <= y))
            {
                var lower = previous.Y < point.Y ? previous : point;
                var upper = previous.Y < point.Y ? point : previous;
                double x = lower.X + (y - lower.Y) * ((upper.X - lower.X) / (upper.Y - lower.Y));
                left = Math.Min(left, x);
                right = Math.Max(right, x);
            }
            previous = point;
        }
        if (_ellipses is not null)
            foreach (var ellipse in _ellipses)
            {
                double ordinate = (y - ellipse.Center.Y) / ellipse.RadiusY;
                if (ordinate is <= -1 or >= 1) return false;
                double center = ellipse.Center.X + ellipse.Slope * ordinate;
                double width = ellipse.HalfWidth * Math.Sqrt(1 - ordinate * ordinate);
                left = Math.Max(left, center - width);
                right = Math.Min(right, center + width);
            }
        return left < right;
    }

    private static RasterClip Create(RasterPoint[] points, EllipseInterval[]? ellipses = null, MaskEdge[][]? masks = null)
    {
        if (points.Any(point => !point.IsFinite)) throw new ArgumentException("裁剪区域坐标无效。");
        if (points.Length < 3) return Empty;
        double area = 0;
        for (int index = 1; index < points.Length - 1; index++)
            area += Side(points[0], points[index], points[index + 1]);
        if (area == 0) return Empty;
        if (!double.IsFinite(area)) throw new ArgumentException("裁剪区域超出绘图预算。");
        if (area < 0) Array.Reverse(points);
        return new(points, ellipses, masks);
    }

    internal readonly record struct MaskInterval(double Left, double Right);
    private readonly record struct MaskEdge(RasterPoint Start, double EndY, double Slope, int Winding);

    internal sealed class MaskRows(RasterClip clip)
    {
        private List<MaskInterval> _current = [];
        private List<MaskInterval> _next = [];
        private readonly List<(double X, int Winding)> _crossings = [];

        internal List<MaskInterval> At(double y, double left, double right)
        {
            _current.Clear();
            _current.Add(new(left, right));
            foreach (var edges in clip._masks!)
            {
                _crossings.Clear();
                foreach (var edge in edges)
                    if (edge.Start.Y <= y && y < edge.EndY)
                        _crossings.Add((edge.Start.X + (y - edge.Start.Y) * edge.Slope, edge.Winding));
                _crossings.Sort(static (a, b) => a.X.CompareTo(b.X));

                _next.Clear();
                int winding = 0, span = 0;
                double previous = 0;
                foreach (var (x, change) in _crossings)
                {
                    if (winding != 0 && x > previous)
                    {
                        while (span < _current.Count && _current[span].Right <= previous) span++;
                        for (int i = span; i < _current.Count && _current[i].Left < x; i++)
                        {
                            double start = Math.Max(previous, _current[i].Left), end = Math.Min(x, _current[i].Right);
                            if (start < end) _next.Add(new(start, end));
                        }
                    }
                    winding += change;
                    previous = x;
                }
                (_current, _next) = (_next, _current);
                if (_current.Count == 0) break;
            }
            return _current;
        }
    }

    private readonly record struct EllipseInterval(RasterPoint Center, double RadiusY, double HalfWidth, double Slope);

    private static double Side(RasterPoint a, RasterPoint b, RasterPoint point) =>
        (b.X - a.X) * (point.Y - a.Y) - (b.Y - a.Y) * (point.X - a.X);
}

internal readonly record struct RasterBounds(double Left, double Top, double Right, double Bottom);

internal readonly record struct RasterPoint(double X, double Y)
{
    internal bool IsFinite => double.IsFinite(X) && double.IsFinite(Y);
    internal static RasterPoint Transform(Vector2 point, Matrix3x2 transform) => Transform(point.X, point.Y, transform);
    internal static RasterPoint Transform(double x, double y, Matrix3x2 transform) =>
        new(x * transform.M11 + y * transform.M21 + transform.M31, x * transform.M12 + y * transform.M22 + transform.M32);

    internal static void CheckTransform(Matrix3x2 transform)
    {
        if (!float.IsFinite(transform.M11) || !float.IsFinite(transform.M12) || !float.IsFinite(transform.M21) ||
            !float.IsFinite(transform.M22) || !float.IsFinite(transform.M31) || !float.IsFinite(transform.M32))
            throw new ArgumentException("绘图坐标变换无效。", nameof(transform));
    }
}
