using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

internal readonly record struct NativePdfColor(byte Red, byte Green, byte Blue, byte Alpha = 255);
internal readonly record struct NativePdfRect(double Left, double Top, double Width, double Height);
internal readonly record struct NativePdfGlyph(ushort Id, double X, double Y, string? LogicalText);

internal sealed class NativePdfPath
{
    private readonly StringBuilder _commands = new();
    private bool _open;

    internal static NativePdfPath FromSegments(ReadOnlySpan<FixedPathSegment> segments)
    {
        var path = new NativePdfPath();
        foreach (var segment in segments)
        {
            switch (segment.Verb)
            {
                case FixedPathVerb.Move: path.MoveTo(segment.End.X, segment.End.Y); break;
                case FixedPathVerb.Line: path.LineTo(segment.End.X, segment.End.Y); break;
                case FixedPathVerb.Cubic:
                    path.CurveTo(segment.Control1.X, segment.Control1.Y, segment.Control2.X, segment.Control2.Y, segment.End.X, segment.End.Y);
                    break;
                case FixedPathVerb.Close: path.Close(); break;
            }
        }
        return path;
    }

    internal NativePdfPath MoveTo(double x, double y)
    {
        _commands.Append(NativePdfSyntax.Number(x)).Append(' ').Append(NativePdfSyntax.Number(y)).Append(" m\n");
        _open = true;
        return this;
    }

    internal NativePdfPath LineTo(double x, double y)
    {
        RequireSegment();
        _commands.Append(NativePdfSyntax.Number(x)).Append(' ').Append(NativePdfSyntax.Number(y)).Append(" l\n");
        return this;
    }

    internal NativePdfPath CurveTo(double x1, double y1, double x2, double y2, double x, double y)
    {
        RequireSegment();
        foreach (double value in new[] { x1, y1, x2, y2, x, y })
            _commands.Append(NativePdfSyntax.Number(value)).Append(' ');
        _commands.Append("c\n");
        return this;
    }

    internal NativePdfPath Close()
    {
        RequireSegment();
        _commands.Append("h\n");
        _open = false;
        return this;
    }

    internal void AppendTo(StringBuilder output)
    {
        if (_commands.Length == 0) throw new ArgumentException("The path must contain a point.");
        output.Append(_commands);
    }

    private void RequireSegment()
    {
        if (!_open) throw new InvalidOperationException("Begin a new path contour before drawing a segment.");
    }
}

/// <summary>Saves straight-alpha pixels as a PDF image and optional soft mask.</summary>
internal sealed class NativePdfImage
{
    internal NativePdfImage(int width, int height, ReadOnlySpan<byte> rgba)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 20_000_000 ||
            rgba.Length != 4 * (long)width * height)
            throw new ArgumentException("Invalid PDF image dimensions or pixel length.");
        Width = width;
        Height = height;
        int pixels = width * height;
        Colors = new byte[pixels * 3];
        var alpha = new byte[pixels];
        bool opaque = true;
        for (int i = 0; i < pixels; i++)
        {
            int offset = i * 4;
            rgba.Slice(offset, 3).CopyTo(Colors.AsSpan(i * 3, 3));
            opaque &= (alpha[i] = rgba[offset + 3]) == 255;
        }
        Alpha = opaque ? null : alpha;
    }

    internal int Width { get; }
    internal int Height { get; }
    internal byte[] Colors { get; }
    internal byte[]? Alpha { get; }
    internal int? JpegColorTransform { get; }

    internal NativePdfImage(int width, int height, ReadOnlySpan<byte> jpeg, int colorTransform)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 20_000_000 || colorTransform is not (0 or 1) ||
            jpeg.Length is < 4 or > 16 * 1024 * 1024 || jpeg[0] != 0xff || jpeg[1] != 0xd8)
            throw new ArgumentException("Invalid PDF JPEG image.");
        Width = width;
        Height = height;
        Colors = jpeg.ToArray();
        JpegColorTransform = colorTransform;
    }
}

/// <summary>Records PDF point coordinates with a top-left origin.</summary>
internal sealed class NativePdfPage
{
    private readonly NativePdfWriter _owner;
    private readonly StringBuilder _commands = new();
    private readonly List<NativePdfLink> _links = [];
    private int _depth;

    internal NativePdfPage(NativePdfWriter owner, double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width is <= 0 or > 14_400 || height is <= 0 or > 14_400)
            throw new ArgumentOutOfRangeException(nameof(width), "PDF page dimensions must be in 0–14,400 points.");
        _owner = owner;
        Width = width;
        Height = height;
        _commands.Append("q\n1 0 0 -1 0 ").Append(NativePdfSyntax.Number(height)).Append(" cm\n");
    }

    internal double Width { get; }
    internal double Height { get; }
    internal IReadOnlyList<NativePdfLink> Links => _links;
    internal int CommandOffset => _commands.Length;

    internal void MoveTrailingLayer(int start, int destination)
    {
        VerifyState();
        if (destination < 0 || destination > start || start > _commands.Length)
            throw new ArgumentOutOfRangeException(nameof(destination));
        if (destination == start || start == _commands.Length) return;
        int length = _commands.Length - start;
        var layer = _commands.ToString(start, length);
        _commands.Remove(start, length);
        _commands.Insert(destination, layer);
    }

    internal void VerifyState()
    {
        if (_depth != 0) throw new InvalidOperationException("PDF graphics states are unbalanced.");
    }

    internal byte[] Content() => Encoding.ASCII.GetBytes(_commands.ToString() + "Q\n");

    internal void Save()
    {
        _commands.Append("q\n");
        _depth++;
    }

    internal void Restore()
    {
        if (_depth == 0) throw new InvalidOperationException("No PDF graphics state to restore.");
        _commands.Append("Q\n");
        _depth--;
    }

    internal void Transform(Matrix3x2 value)
    {
        foreach (float component in new[] { value.M11, value.M12, value.M21, value.M22, value.M31, value.M32 })
            _commands.Append(NativePdfSyntax.Number(component)).Append(' ');
        _commands.Append("cm\n");
    }

    internal void Clip(NativePdfPath path, bool evenOdd = false)
    {
        path.AppendTo(_commands);
        _commands.Append(evenOdd ? "W* n\n" : "W n\n");
    }

    internal void Fill(NativePdfPath path, NativePdfColor color, bool evenOdd = false)
    {
        SetColor(color, stroke: false);
        path.AppendTo(_commands);
        _commands.Append(evenOdd ? "f*\n" : "f\n");
    }

    internal void Stroke(NativePdfPath path, NativePdfColor color, double width, int lineCap = 0, int lineJoin = 0,
        double miterLimit = 4)
    {
        if (width < 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (lineCap is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(lineCap));
        if (lineJoin is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(lineJoin));
        if (miterLimit < 1) throw new ArgumentOutOfRangeException(nameof(miterLimit));
        string lineWidth = NativePdfSyntax.Number(width), miter = NativePdfSyntax.Number(miterLimit);
        SetColor(color, stroke: true);
        _commands.Append(lineWidth).Append(" w\n").Append(lineCap).Append(" J\n").Append(lineJoin).Append(" j\n")
            .Append(miter).Append(" M\n");
        path.AppendTo(_commands);
        _commands.Append("S\n");
    }

    internal void FillRectangle(NativePdfRect bounds, NativePdfColor color)
    {
        NativePdfSyntax.ValidateRectangle(bounds);
        SetColor(color, stroke: false);
        foreach (double value in new[] { bounds.Left, bounds.Top, bounds.Width, bounds.Height })
            _commands.Append(NativePdfSyntax.Number(value)).Append(' ');
        _commands.Append("re f\n");
    }

    internal void FillHorizontalGradient(NativePdfRect bounds, uint left, uint right)
    {
        NativePdfSyntax.ValidateRectangle(bounds);
        _owner.RegisterAlpha(255);
        int resource = _owner.RegisterHorizontalGradient(left, right);
        Save();
        _commands.Append("/G255 gs\n");
        foreach (double value in new[] { bounds.Left, bounds.Top, bounds.Width, bounds.Height })
            _commands.Append(NativePdfSyntax.Number(value)).Append(' ');
        _commands.Append("re W n\n").Append(NativePdfSyntax.Number(bounds.Width)).Append(" 0 0 1 ")
            .Append(NativePdfSyntax.Number(bounds.Left)).Append(" 0 cm\n/Sh").Append(resource).Append(" sh\n");
        Restore();
    }

    internal void DrawImage(NativePdfImage image, NativePdfRect bounds, byte opacity = 255)
    {
        ArgumentNullException.ThrowIfNull(image);
        NativePdfSyntax.ValidateRectangle(bounds);
        _commands.Append("q\n/G").Append(opacity).Append(" gs\n").Append(NativePdfSyntax.Number(bounds.Width)).Append(" 0 0 ")
            .Append(NativePdfSyntax.Number(-bounds.Height)).Append(' ').Append(NativePdfSyntax.Number(bounds.Left))
            .Append(' ').Append(NativePdfSyntax.Number(bounds.Top + bounds.Height)).Append(" cm\n/I")
            .Append(_owner.RegisterImage(image)).Append(" Do\nQ\n");
        _owner.RegisterAlpha(opacity);
    }

    internal void DrawGlyphRun(NativePdfFont font, double points, ReadOnlySpan<NativePdfGlyph> glyphs,
        NativePdfColor color, string? actualText = null, double? baseline = null, bool invisible = false)
    {
        ArgumentNullException.ThrowIfNull(font);
        if (glyphs.IsEmpty) return;
        if (!double.IsFinite(points) || points <= 0) throw new ArgumentOutOfRangeException(nameof(points));
        var use = _owner.RegisterFont(font);
        SetColor(color, stroke: false);
        if (actualText is not null)
            _commands.Append("/Span << /ActualText ").Append(NativePdfSyntax.UnicodeString(actualText)).Append(" >> BDC\n");
        _commands.Append("BT\n/F").Append(use.Resource).Append(' ').Append(NativePdfSyntax.Number(points)).Append(" Tf\n");
        if (invisible) _commands.Append("3 Tr\n");
        double rise = 0;
        foreach (var glyph in glyphs)
        {
            ushort cid = use.CharacterId(glyph);
            double y = baseline ?? glyph.Y;
            double nextRise = y - glyph.Y;
            if (nextRise != rise)
                _commands.Append(NativePdfSyntax.Number(rise = nextRise)).Append(" Ts\n");
            _commands.Append("1 0 0 -1 ").Append(NativePdfSyntax.Number(glyph.X)).Append(' ')
                .Append(NativePdfSyntax.Number(y)).Append(" Tm <")
                .Append(cid.ToString("X4", CultureInfo.InvariantCulture)).Append("> Tj\n");
        }
        if (rise != 0) _commands.Append("0 Ts\n");
        if (invisible) _commands.Append("0 Tr\n");
        _commands.Append("ET\n");
        if (actualText is not null) _commands.Append("EMC\n");
    }

    internal void AddNamedLink(NativePdfRect bounds, string destination, string? description = null,
        ImmutableArray<NativePdfRect> quads = default)
    {
        NativePdfSyntax.ValidateRectangle(bounds);
        NativePdfSyntax.ValidateName(destination);
        _links.Add(new(bounds, destination, null, description, quads));
    }

    internal void FinishTaggedContent(int start)
    {
        var contents = _commands.ToString(start, _commands.Length - start);
        int form = _owner.RegisterForm(new(0, 0, Width, Height), contents);
        _commands.Length = start;
        _commands.Append("/T").Append(form).Append(" Do\n");
    }

    internal void FinishOpacityGroup(int start, NativePdfRect bounds, byte opacity)
    {
        if (_commands.Length == start) return;
        NativePdfSyntax.ValidateRectangle(bounds);
        int form = _owner.RegisterForm(bounds, _commands.ToString(start, _commands.Length - start), isolated: true);
        _commands.Length = start;
        _owner.RegisterAlpha(opacity);
        _commands.Append("q\n/G").Append(opacity).Append(" gs\n/T").Append(form).Append(" Do\nQ\n");
    }

    internal void AddWebLink(NativePdfRect bounds, Uri target, string? description = null,
        ImmutableArray<NativePdfRect> quads = default)
    {
        NativePdfSyntax.ValidateRectangle(bounds);
        ArgumentNullException.ThrowIfNull(target);
        if (!TextNavigation.IsBrowserAddress(target))
            throw new ArgumentException("Only HTTP, HTTPS or mail links are supported.", nameof(target));
        _links.Add(new(bounds, null, target, description, quads));
    }

    private void SetColor(NativePdfColor color, bool stroke)
    {
        _owner.RegisterAlpha(color.Alpha);
        _commands.Append("/G").Append(color.Alpha).Append(" gs\n");
        if (_owner.Press is { } job)
        {
            if (job.WriteInk(_commands, color, stroke)) return;
            if (job.Options.Grayscale)
            {
                var gray = new SrgbColor(color.Red, color.Green, color.Blue).Grayscale().Red;
                _commands.Append(NativePdfSyntax.Number(gray / 255d)).Append(stroke ? " G\n" : " g\n");
                return;
            }
        }
        _commands.Append(NativePdfSyntax.Number(color.Red / 255d)).Append(' ')
            .Append(NativePdfSyntax.Number(color.Green / 255d)).Append(' ')
            .Append(NativePdfSyntax.Number(color.Blue / 255d)).Append(stroke ? " RG\n" : " rg\n");
    }
}

internal readonly record struct NativePdfLink(NativePdfRect Bounds, string? Destination, Uri? Uri, string? Description,
    ImmutableArray<NativePdfRect> Quads);

internal static class NativePdfSyntax
{
    internal static string Number(double value)
    {
        if (!double.IsFinite(value) || value is < -10_000_000 or > 10_000_000)
            throw new ArgumentOutOfRangeException(nameof(value), "PDF operands must be finite and within the coordinate budget.");
        return value.ToString("0.######", CultureInfo.InvariantCulture);
    }

    internal static string UnicodeString(string value) => "<FEFF" + Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(value)) + ">";

    internal static bool IsAsciiString(string value) => value.All(character => character is >= ' ' and <= '~');

    internal static string DestinationString(string value) => IsAsciiString(value)
        ? "(" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal) + ")"
        : UnicodeString(value);

    internal static string EncodeName(string value)
    {
        var output = new StringBuilder(value.Length);
        foreach (char character in value)
        {
            if (character is >= '!' and <= '~' && character is not ('#' or '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%'))
                output.Append(character);
            else output.Append('#').Append(((int)character).ToString("X2", CultureInfo.InvariantCulture));
        }
        return output.ToString();
    }

    internal static void ValidateName(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 200 || value.Any(char.IsControl))
            throw new ArgumentException("The PDF destination name exceeds the allowed bounds.", nameof(value));
    }

    internal static void ValidateRectangle(NativePdfRect bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) throw new ArgumentOutOfRangeException(nameof(bounds));
        _ = Number(bounds.Left + bounds.Width);
        _ = Number(bounds.Top + bounds.Height);
        _ = Number(bounds.Width);
        _ = Number(bounds.Height);
    }
}
