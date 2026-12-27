using System.Buffers.Binary;

namespace Jalium.Works.Output;

internal readonly record struct NativePdfTextPoint(double X, double Y);

internal readonly record struct NativePdfTextGlyph(string Value, NativePdfTextPoint Start, NativePdfTextPoint End,
    double PointSize, NativePdfBox? Ink, int FontResourceOffset = 0)
{
    internal bool IsVertical { get; init; }
    internal bool IsRotated => Math.Abs(End.Y - Start.Y) > .01 || End.X < Start.X - .01;
}

internal sealed record NativePdfTextSearchPage(NativePdfPageMetadata Frame, IEnumerable<NativePdfTextGlyph> Glyphs);

internal sealed record NativePdfTextResources(Func<string, NativePdfTextFont> Font,
    Func<string, NativePdfTextForm?> XObject, Func<string, bool?> VerifyPaint, Action<string> VerifyShading,
    Func<string, ReadOnlyMemory<byte>> MarkedProperties, Action<string> VerifySeparation);

internal sealed record NativePdfTextForm(NativePdfReference Reference, byte[] Content, NativePdfBox Bounds,
    NativePdfTextMatrix Matrix, NativePdfTextResources? Resources);

internal sealed record NativePdfTextFont(NativePdfUnicodeMap Unicode, NativePdfTextFontGeometry? Geometry = null,
    NativePdfSimpleFont? Simple = null, NativePdfCidFont? Cid = null, bool IsOcrLayerFont = false)
{
    internal bool UsesTextAdvances => Simple is not null || Cid is not null;
    internal bool IsVertical => Cid?.Encoding.IsVertical == true;

    internal NativePdfCharacterCode ReadCode(ReadOnlySpan<byte> bytes, NativePdfReadBudget budget) => Simple is not null
        ? new(bytes[0], 1) : Cid?.Encoding.ReadCode(bytes, budget) ?? NativePdfCidCMap.ReadTwoByteCode(bytes);
}

internal abstract class NativePdfEmbeddedFontGeometry(int resourceOffset)
{
    protected int ResourceOffset { get; } = resourceOffset;
    internal abstract NativePdfTextGlyph Place(ushort code, string value, double width, double points, double size,
        NativePdfTextMatrix matrix);

    internal NativePdfTextGlyph PlaceVertical(ushort code, string value, NativePdfVerticalMetrics metrics,
        double advance, double points, double size, NativePdfTextMatrix matrix)
    {
        // W2 gives the vertical origin relative to the horizontal outline origin.
        double x = -metrics.OriginX * points / 1000, y = -metrics.OriginY * points / 1000;
        var outline = new NativePdfTextMatrix(1, 0, 0, 1, x, y).Then(matrix);
        return Place(code, value, 0, points, size, outline) with
        {
            Start = matrix.Point(0, 0),
            End = matrix.Point(0, advance),
            IsVertical = true
        };
    }
}

internal sealed class NativePdfTextFontGeometry(double[] widths, int fontResourceOffset)
{
    private readonly ManagedOpenTypeFace? _trueType;
    private readonly byte[]? _cidToGid;
    private readonly CffFont? _cff;

    internal NativePdfTextFontGeometry(ManagedOpenTypeFace trueType, byte[] cidToGid, double[] widths, int fontResourceOffset)
        : this(widths, fontResourceOffset) => (_trueType, _cidToGid) = (trueType, cidToGid);

    internal NativePdfTextFontGeometry(CffFont cff, double[] widths, int fontResourceOffset)
        : this(widths, fontResourceOffset) => _cff = cff;

    internal NativePdfTextGlyph Place(ushort cid, string value, double points, NativePdfTextMatrix matrix,
        bool allowEmptyInk = false)
    {
        if (cid == 0 || cid > widths.Length) throw NativePdfStructure.Invalid();
        double width = widths[cid - 1] * points / 1000d, size = matrix.SimilarityScale() * points;
        if (_cff is { } cff)
            return NativePdfCffGeometry.PlaceGlyph(cff, cff.GlyphForCid(cid), value, width, points, size,
                matrix, fontResourceOffset, allowEmptyInk);
        ushort glyph = BinaryPrimitives.ReadUInt16BigEndian(_cidToGid.AsSpan(cid * 2, 2));
        return PlaceGlyph(_trueType!, glyph, value, width, points, size, matrix, fontResourceOffset, allowEmptyInk);
    }

    internal NativePdfTextGlyph PlaceForReplay(ushort cid, string value, double points, double rise, NativePdfTextMatrix text,
        NativePdfTextMatrix graphics)
    {
        if (cid == 0 || cid > widths.Length) throw NativePdfStructure.Invalid();
        // The existing replay digest stores double coordinates after applying each PDF matrix separately.
        var origin = text.Point(0, rise);
        var advance = text.Point(widths[cid - 1] / 1000d * points, rise);
        return new(value, graphics.Point(origin.X, origin.Y), graphics.Point(advance.X, advance.Y), points, null);
    }

    internal static NativePdfTextGlyph PlaceGlyph(ManagedOpenTypeFace face, ushort glyph, string value, double width,
        double points, double size, NativePdfTextMatrix matrix, int fontResourceOffset, bool allowEmptyInk = false)
    {
        if (glyph >= face.GlyphCount) throw NativePdfStructure.Invalid();
        var start = matrix.Point(0, 0);
        var end = matrix.Point(width, 0);
        if (!double.IsFinite(size) || size is <= 0 or > 1_000_000) throw NativePdfStructure.Invalid();
        NativePdfBox? ink = null;
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (face.GetGlyphBounds(glyph) is { } box && box.XMax > box.XMin && box.YMax > box.YMin)
            {
                double scale = points / face.UnitsPerEm;
                ink = NativePdfTextMatrix.Enclose(matrix.Point(box.XMin * scale, box.YMin * scale),
                    matrix.Point(box.XMax * scale, box.YMin * scale), matrix.Point(box.XMax * scale, box.YMax * scale),
                    matrix.Point(box.XMin * scale, box.YMax * scale));
            }
            else if (!allowEmptyInk) throw NativePdfStructure.Invalid();
        }
        return new(value, start, end, size, ink, fontResourceOffset);
    }
}

internal readonly record struct NativePdfTextMatrix(double A, double B, double C, double D, double X, double Y)
{
    internal static NativePdfTextMatrix Identity => new(1, 0, 0, 1, 0, 0);

    internal NativePdfTextMatrix Then(NativePdfTextMatrix next) => new(A * next.A + B * next.C, A * next.B + B * next.D,
        C * next.A + D * next.C, C * next.B + D * next.D, X * next.A + Y * next.C + next.X, X * next.B + Y * next.D + next.Y);

    internal NativePdfTextPoint Point(double x, double y)
    {
        double px = x * A + y * C + X, py = x * B + y * D + Y;
        if (!double.IsFinite(px) || !double.IsFinite(py) || Math.Abs(px) > 10_000_000 || Math.Abs(py) > 10_000_000)
            throw NativePdfStructure.Invalid();
        return new(px, py);
    }

    internal double SimilarityScale()
    {
        double horizontal = A * A + B * B, vertical = C * C + D * D;
        if (!(horizontal > 0) || !double.IsFinite(horizontal) || !double.IsFinite(vertical) ||
            Math.Abs(horizontal - vertical) > 0.0001 * horizontal ||
            Math.Abs(A * C + B * D) > 0.0001 * horizontal)
            throw NativePdfStructure.Invalid();
        return Math.Sqrt(horizontal);
    }

    internal double AdvancingPointSize(double points)
    {
        double determinant = A * D - B * C;
        if (!double.IsFinite(determinant) || determinant == 0) throw NativePdfStructure.Invalid();
        double result = Math.Round(double.Hypot(C, D) * points, 2);
        return result is > 0 and <= 1_000_000 ? result : throw NativePdfStructure.Invalid();
    }

    internal static NativePdfBox Enclose(NativePdfTextPoint a, NativePdfTextPoint b, NativePdfTextPoint c, NativePdfTextPoint d) =>
        new(Math.Min(Math.Min(a.X, b.X), Math.Min(c.X, d.X)), Math.Min(Math.Min(a.Y, b.Y), Math.Min(c.Y, d.Y)),
            Math.Max(Math.Max(a.X, b.X), Math.Max(c.X, d.X)), Math.Max(Math.Max(a.Y, b.Y), Math.Max(c.Y, d.Y)));
}

internal enum NativePdfTextClipMode
{
    Search,
    Layout,
    Selection,
    Ignore
}

/// <summary>Validates rectangular clips and requires every reported glyph to have visible ink.</summary>
internal sealed class NativePdfTextClip(NativePdfBox viewport, NativePdfTextClipMode mode)
{
    private readonly Stack<(NativePdfBox Bounds, bool Unproven)> _saved = new();
    private readonly List<NativePdfTextPoint> _path = new(4);
    private NativePdfBox _bounds = viewport;
    private bool _complex, _closed, _pending, _unproven;

    internal NativePdfTextClipMode Mode => mode;

    internal void Save() => _saved.Push((_bounds, _unproven));
    internal void Restore() => (_bounds, _unproven) = _saved.Pop();

    internal void PushFormBounds(NativePdfTextPoint a, NativePdfTextPoint b, NativePdfTextPoint c, NativePdfTextPoint d)
    {
        if (mode == NativePdfTextClipMode.Ignore)
        {
            Save();
            return;
        }
        VerifyFormBoundary();
        if (!RectangleEdges(a, b, c, d)) throw NativePdfStructure.Invalid();
        Save();
        Intersect(NativePdfTextMatrix.Enclose(a, b, c, d));
    }

    internal void VerifyFormBoundary()
    {
        if (_pending || _complex || _closed || _path.Count != 0) throw NativePdfStructure.Invalid();
    }

    internal void Point(NativePdfTextPoint point, bool move)
    {
        if (_pending || _closed || _path.Count >= 4 || move != (_path.Count == 0)) _complex = true;
        else _path.Add(point);
    }

    internal void Rectangle(NativePdfTextPoint a, NativePdfTextPoint b, NativePdfTextPoint c, NativePdfTextPoint d)
    {
        if (_path.Count != 0 || _pending) _complex = true;
        else _path.AddRange([a, b, c, d]);
        _closed = true;
    }

    internal void Close() => _closed = true;
    internal void Curve() => _complex = true;

    internal void BeginClip()
    {
        if (_pending) throw NativePdfStructure.Invalid();
        _pending = true;
    }

    internal void EndPath()
    {
        if (_pending)
        {
            if (_complex || _path.Count != 4 || !RectangleEdges(_path[0], _path[1], _path[2], _path[3]))
            {
                if (mode != NativePdfTextClipMode.Layout && mode != NativePdfTextClipMode.Selection)
                    throw NativePdfStructure.Invalid();
                // A clip used only for artwork does not affect text. Any text
                // shown before graphics-state restoration still requires a known clip.
                _unproven = true;
            }
            else Intersect(NativePdfTextMatrix.Enclose(_path[0], _path[1], _path[2], _path[3]));
        }
        _path.Clear();
        _complex = _closed = _pending = false;
    }

    internal NativePdfBox? VisibleInk(NativePdfTextGlyph glyph, bool positioned, bool shapedCluster)
    {
        if (mode == NativePdfTextClipMode.Ignore) return glyph.Ink;
        if (_unproven && mode == NativePdfTextClipMode.Selection)
            throw new NotSupportedException("无法确认此 PDF 页面的文字在复杂裁剪路径内是否可见。");
        if (_pending || _unproven) throw NativePdfStructure.Invalid();
        if (glyph.Ink is not { } shape) return null;
        var visible = Intersection(shape, _bounds);
        if (mode == NativePdfTextClipMode.Selection)
            return visible.Right > visible.Left && visible.Top > visible.Bottom ? visible : null;
        if (visible.Right <= visible.Left || visible.Top <= visible.Bottom) throw NativePdfStructure.Invalid();
        // Word layout exposes the original glyph geometry even for ink extending past a clip.
        if (mode == NativePdfTextClipMode.Layout) return shape;
        if (shapedCluster) return visible;
        // For horizontal positioned text, a side bearing can cross the column edge while
        // the text position remains inside. Search returns only the visible rectangle.
        double tolerance = positioned ? 1d / 16 : 0;
        bool horizontal = positioned && glyph.Start.Y == glyph.End.Y && glyph.Start.X <= glyph.End.X;
        bool leftBearing = horizontal && glyph.Start.X + tolerance >= visible.Left;
        bool rightBearing = horizontal && glyph.End.X - tolerance <= visible.Right;
        if (visible.Left - shape.Left > tolerance && !leftBearing ||
            shape.Right - visible.Right > tolerance && !rightBearing ||
            visible.Bottom - shape.Bottom > tolerance || shape.Top - visible.Top > tolerance)
            throw NativePdfStructure.Invalid();
        return visible;
    }

    internal void VerifyComplete()
    {
        if (_pending) throw NativePdfStructure.Invalid();
    }

    private void Intersect(NativePdfBox clip) => _bounds = Intersection(_bounds, clip);

    private static NativePdfBox Intersection(NativePdfBox left, NativePdfBox right) => new(Math.Max(left.Left, right.Left),
        Math.Max(left.Bottom, right.Bottom), Math.Min(left.Right, right.Right), Math.Min(left.Top, right.Top));

    private static bool RectangleEdges(NativePdfTextPoint a, NativePdfTextPoint b, NativePdfTextPoint c, NativePdfTextPoint d)
    {
        if (a.X == b.X)
            return b.Y != a.Y && b.Y == c.Y && c.X != b.X && c.X == d.X && d.Y == a.Y;
        return a.Y == b.Y && b.X == c.X && c.Y != b.Y && c.Y == d.Y && d.X == a.X;
    }
}
