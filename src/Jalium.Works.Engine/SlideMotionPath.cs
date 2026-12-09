using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

/// <summary>A position relative to the target object's center, measured in fractions of the slide's width and height.</summary>
public readonly record struct SlideMotionPoint(double X, double Y)
{
    internal bool IsValid => X is >= -256 and <= 256 && Y is >= -256 and <= 256;
}

/// <summary>A line segment, or a cubic segment when both controls are present.</summary>
public readonly record struct SlideMotionSegment(SlideMotionPoint End, SlideMotionPoint? Control1 = null, SlideMotionPoint? Control2 = null)
{
    internal bool IsValid => End.IsValid && (Control1 is null && Control2 is null ||
        Control1 is { IsValid: true } && Control2 is { IsValid: true });
}

/// <summary>An editable, object-relative line or cubic Bézier path. A closed path returns to its start.</summary>
public sealed record SlideMotionPath(SlideMotionPoint Start, ImmutableArray<SlideMotionSegment> Segments, bool Closed = false)
{
    public const int MaximumSegments = 128;

    public static SlideMotionPath Line(double horizontal, double vertical) => new(default, [new(new(horizontal, vertical))]);

    internal bool IsValid => Start.IsValid && !Segments.IsDefaultOrEmpty && Segments.Length <= MaximumSegments &&
        Segments.All(segment => segment.IsValid);

    internal string ToOfficePath()
    {
        var text = new StringBuilder("M");
        Write(Start);
        foreach (var segment in Segments)
        {
            if (segment.Control1 is { } first && segment.Control2 is { } second)
            {
                text.Append(" C");
                Write(first);
                Write(second);
            }
            else text.Append(" L");
            Write(segment.End);
        }
        return text.Append(Closed ? " Z" : " E").ToString();

        void Write(SlideMotionPoint point)
        {
            text.Append(' ').Append(point.X.ToString("R", CultureInfo.InvariantCulture));
            text.Append(' ').Append(point.Y.ToString("R", CultureInfo.InvariantCulture));
        }
    }

    internal static bool TryOfficePath(string? value, out SlideMotionPath? path)
    {
        path = null;
        if (value is not { Length: > 0 and <= 24_000 }) return false;
        var reader = new PathReader(value);
        if (reader.Command() != 'M' || !reader.Point(out var start)) return false;

        var segments = ImmutableArray.CreateBuilder<SlideMotionSegment>();
        while (true)
        {
            char command = reader.Command();
            if (command is 'Z' or 'E')
            {
                if (command == 'Z' && reader.Peek() == 'E') reader.Command();
                if (reader.Peek() != '\0' || segments.Count == 0) return false;
                path = new(start, segments.ToImmutable(), command == 'Z');
                return true;
            }

            if (segments.Count == MaximumSegments) return false;
            if (command == 'L' && reader.Point(out var end))
                segments.Add(new(end));
            else if (command == 'C' && reader.Point(out var first) && reader.Point(out var second) && reader.Point(out var finish))
                segments.Add(new(finish, first, second));
            else return false;
        }
    }

    private struct PathReader(string source)
    {
        private int _index;

        internal char Peek()
        {
            while (_index < source.Length && (char.IsWhiteSpace(source[_index]) || source[_index] == ',')) _index++;
            return _index < source.Length ? source[_index] : '\0';
        }

        internal char Command()
        {
            char token = Peek();
            if (token != '\0') _index++;
            return token;
        }

        internal bool Point(out SlideMotionPoint point)
        {
            point = default;
            if (!Number(out double x) || !Number(out double y)) return false;
            point = new(x, y);
            return point.IsValid;
        }

        private bool Number(out double number)
        {
            Peek();
            int start = _index;
            if (_index < source.Length && source[_index] is '+' or '-') _index++;
            Digits();
            if (_index < source.Length && source[_index] == '.')
            {
                _index++;
                Digits();
            }
            if (_index + 1 < source.Length && source[_index] is 'e' or 'E')
            {
                int exponent = _index + 1;
                if (source[exponent] is '+' or '-') exponent++;
                if (exponent < source.Length && char.IsAsciiDigit(source[exponent]))
                {
                    _index = exponent;
                    Digits();
                }
            }
            return double.TryParse(source.AsSpan(start, _index - start), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        }

        private void Digits()
        {
            while (_index < source.Length && char.IsAsciiDigit(source[_index])) _index++;
        }
    }
}
