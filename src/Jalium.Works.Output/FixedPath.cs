using System.Globalization;
using System.Numerics;

namespace Jalium.Works.Output;

internal enum FixedPathVerb { Move, Line, Cubic, Close }

internal readonly record struct FixedPathSegment(FixedPathVerb Verb, Vector2 End, Vector2 Control1 = default, Vector2 Control2 = default);

internal static class FixedSvgPath
{
    internal static FixedPathSegment[]? Parse(string data)
    {
        try { return Read(data); }
        catch (FormatException) { return null; }
    }

    private static FixedPathSegment[] Read(string data)
    {
        var input = new PathInput(data);
        var segments = new List<FixedPathSegment>();
        Vector2 current = default, start = default, control = default;
        char command = '\0', previous = '\0';
        while (input.HasMore)
        {
            if (input.HasCommand) command = input.Command();
            if (command == '\0') throw new FormatException();
            char verb = char.ToUpperInvariant(command);
            if (segments.Count == 0 && verb != 'M') throw new FormatException();
            bool relative = char.IsAsciiLetterLower(command);
            Vector2 origin = relative ? current : default;
            if (previous == 'Z' && verb is not ('M' or 'Z'))
                segments.Add(new(FixedPathVerb.Move, current));
            switch (verb)
            {
                case 'M':
                    start = current = input.Point() + origin;
                    segments.Add(new(FixedPathVerb.Move, current));
                    command = relative ? 'l' : 'L';
                    break;
                case 'L':
                    Line(input.Point() + origin);
                    break;
                case 'H':
                    Line(new(input.Number() + origin.X, current.Y));
                    break;
                case 'V':
                    Line(new(current.X, input.Number() + origin.Y));
                    break;
                case 'C':
                {
                    var first = input.Point() + origin;
                    var second = input.Point() + origin;
                    Cubic(first, second, input.Point() + origin);
                    control = second;
                    break;
                }
                case 'S':
                {
                    var first = previous is 'C' or 'S' ? current * 2 - control : current;
                    var second = input.Point() + origin;
                    Cubic(first, second, input.Point() + origin);
                    control = second;
                    break;
                }
                case 'Q':
                case 'T':
                {
                    var middle = verb == 'Q' ? input.Point() + origin : previous is 'Q' or 'T' ? current * 2 - control : current;
                    var end = input.Point() + origin;
                    Cubic(Vector2.Lerp(current, middle, 2f / 3), Vector2.Lerp(end, middle, 2f / 3), end);
                    control = middle;
                    break;
                }
                case 'A':
                {
                    double rx = Math.Abs(input.Number()), ry = Math.Abs(input.Number()), angle = input.Number();
                    bool large = input.Flag(), clockwise = input.Flag();
                    var end = input.Point() + origin;
                    if (current != end)
                    {
                        if (rx == 0 || ry == 0) Line(end);
                        else AppendArc(segments, current, end, rx, ry, angle, large, clockwise);
                    }
                    current = end;
                    break;
                }
                case 'Z':
                    if (previous != 'Z') segments.Add(new(FixedPathVerb.Close, start));
                    current = start;
                    command = '\0';
                    break;
                default:
                    throw new FormatException();
            }
            previous = verb;
        }
        return segments.ToArray();

        void Line(Vector2 end)
        {
            segments.Add(new(FixedPathVerb.Line, end));
            current = end;
        }

        void Cubic(Vector2 first, Vector2 second, Vector2 end)
        {
            segments.Add(new(FixedPathVerb.Cubic, end, first, second));
            current = end;
        }
    }

    // Convert the SVG endpoint representation to a center and sweep, then use cubic segments of at most 90 degrees.
    private static void AppendArc(List<FixedPathSegment> path, Vector2 start, Vector2 end, double rx, double ry,
        double rotation, bool large, bool clockwise)
    {
        double angle = rotation * Math.PI / 180;
        double cos = Math.Cos(angle), sin = Math.Sin(angle);
        double dx = (start.X - end.X) / 2d, dy = (start.Y - end.Y) / 2d;
        double x = (cos * dx + sin * dy) / rx, y = (-sin * dx + cos * dy) / ry;
        double norm = x * x + y * y;
        if (norm > 1)
        {
            double correction = Math.Sqrt(norm);
            x /= correction;
            y /= correction;
            rx *= correction;
            ry *= correction;
            norm = 1;
        }
        double sign = large == clockwise ? -1 : 1;
        double f = sign * Math.Sqrt(Math.Max(0, (1 - norm) / norm));
        double cx = f * y, cy = -f * x;
        double first = Math.Atan2(y - cy, x - cx), last = Math.Atan2(-y - cy, -x - cx);
        double sweep = last - first;
        if (clockwise && sweep < 0) sweep += Math.Tau;
        if (!clockwise && sweep > 0) sweep -= Math.Tau;
        int count = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 2)));
        double step = sweep / count, tangent = 4d / 3 * Math.Tan(step / 4);
        double midpointX = (start.X + end.X) / 2d, midpointY = (start.Y + end.Y) / 2d;
        var center = Project(cx, cy, midpointX, midpointY);
        for (int i = 0; i < count; i++)
        {
            double a = first + i * step, b = a + step;
            var c1 = Project(Math.Cos(a) - tangent * Math.Sin(a), Math.Sin(a) + tangent * Math.Cos(a), center.X, center.Y);
            var c2 = Project(Math.Cos(b) + tangent * Math.Sin(b), Math.Sin(b) - tangent * Math.Cos(b), center.X, center.Y);
            var target = i == count - 1 ? end : Project(Math.Cos(b), Math.Sin(b), center.X, center.Y);
            if (!float.IsFinite(c1.X) || !float.IsFinite(c1.Y) || !float.IsFinite(c2.X) || !float.IsFinite(c2.Y) ||
                !float.IsFinite(target.X) || !float.IsFinite(target.Y)) throw new FormatException();
            path.Add(new(FixedPathVerb.Cubic, target, c1, c2));
        }

        Vector2 Project(double x, double y, double originX, double originY) =>
            new((float)(originX + cos * rx * x - sin * ry * y), (float)(originY + sin * rx * x + cos * ry * y));
    }

    private ref struct PathInput
    {
        private readonly ReadOnlySpan<char> data;
        private int _offset;

        internal PathInput(ReadOnlySpan<char> data) => this.data = data;

        internal bool HasMore { get { SkipSeparators(); return _offset < data.Length; } }
        internal bool HasCommand => char.IsAsciiLetter(data[_offset]);
        internal char Command() => data[_offset++];
        internal Vector2 Point() => new(Number(), Number());

        internal float Number()
        {
            SkipSeparators();
            int start = _offset;
            SkipSign();
            int digits = SkipDigits();
            if (_offset < data.Length && data[_offset] == '.')
            {
                _offset++;
                digits += SkipDigits();
            }
            if (digits == 0) throw new FormatException();
            if (_offset < data.Length && data[_offset] is 'e' or 'E')
            {
                _offset++;
                SkipSign();
                if (SkipDigits() == 0) throw new FormatException();
            }
            if (!float.TryParse(data[start.._offset], NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                !float.IsFinite(value) || MathF.Abs(value) > 1_000_000) throw new FormatException();
            return value;
        }

        internal bool Flag()
        {
            SkipSeparators();
            if (_offset >= data.Length || data[_offset] is not ('0' or '1')) throw new FormatException();
            return data[_offset++] == '1';
        }

        private int SkipDigits()
        {
            int start = _offset;
            while (_offset < data.Length && char.IsAsciiDigit(data[_offset])) _offset++;
            return _offset - start;
        }

        private void SkipSign()
        {
            if (_offset < data.Length && data[_offset] is '+' or '-') _offset++;
        }

        private void SkipSeparators()
        {
            while (_offset < data.Length && data[_offset] is ' ' or '\t' or '\n' or '\r' or ',') _offset++;
        }
    }
}
